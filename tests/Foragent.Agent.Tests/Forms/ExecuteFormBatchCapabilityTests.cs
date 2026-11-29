using System.Text.Json;
using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Capabilities.Forms;
using Foragent.Credentials;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using Xunit;

namespace Foragent.Agent.Tests.Forms;

public class ExecuteFormBatchCapabilityTests
{
    [Fact]
    public void Create_RejectsMissingSchemaAndSchemaRef()
    {
        var (_, error) = CreateFromJson("""{"rows":[{"email":"a"}],"allowedHosts":["example.com"]}""");
        Assert.Contains("schemaRef", error);
    }

    [Fact]
    public void Create_RejectsBothSchemaAndSchemaRef()
    {
        var inlineJson = JsonSerializer.Serialize(SampleSchema(), FormSchema.SerializerOptions);
        var (_, error) = CreateFromJson(
            $$"""{"schemaRef":"sites/x","schema":{{inlineJson}},"rows":[{"email":"a"}],"allowedHosts":["example.com"]}""");
        Assert.Contains("only one", error);
    }

    [Fact]
    public void Create_RejectsMissingRows()
    {
        var (_, error) = CreateFromJson("""{"schemaRef":"sites/example-com/forms/x","allowedHosts":["example.com"]}""");
        Assert.Contains("rows", error);
    }

    [Fact]
    public void Create_RejectsUnknownMode()
    {
        var (_, error) = CreateFromJson(
            """{"schemaRef":"sites/x","rows":[{"a":"b"}],"allowedHosts":["example.com"],"mode":"yolo"}""");
        Assert.Contains("Unknown 'mode'", error);
    }

    [Fact]
    public void Create_RejectsInlineSchemaOffAllowlist()
    {
        var inlineJson = JsonSerializer.Serialize(SampleSchema(), FormSchema.SerializerOptions);
        var (_, error) = CreateFromJson(
            $$"""{"schema":{{inlineJson}},"rows":[{"email":"a"}],"allowedHosts":["other.example"]}""");
        Assert.Contains("not in the allowlist", error);
    }

    [Theory]
    [InlineData("""[{"email":"a@x"}, null]""", "Row 1 is not an object (got null)")]
    [InlineData("""["a"]""", "Row 0 is not an object (got a string)")]
    [InlineData("""[{"email":"a@x"}, 42]""", "Row 1 is not an object (got a number)")]
    public void Create_RejectsNonObjectRows_WithTheRowIndex(string rowsJson, string expected)
    {
        var (input, error) = CreateFromJson(
            $$"""{"schemaRef":"sites/x","rows":{{rowsJson}},"allowedHosts":["example.com"]}""");
        Assert.Null(input);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void Create_NormalisesRowValuesToStrings()
    {
        var (input, error) = CreateFromJson(
            """{"schemaRef":"sites/x","rows":[{"n":42,"b":true,"s":"x","z":null}],"allowedHosts":["example.com"]}""");
        Assert.Null(error);
        var row = input!.Rows[0];
        Assert.Equal("42", row["n"]);
        Assert.Equal("true", row["b"]);
        Assert.Equal("x", row["s"]);
        Assert.Equal(string.Empty, row["z"]);
    }

    [Fact]
    public async Task ResolvesSchemaFromRef_AndSubmitsRows()
    {
        var (cap, factory, skills) = Build();
        await SeedSchemaAsync(skills, "sites/example-com/forms/contact", SampleSchema());
        var page = SubmittingPage();
        factory.PageResponder = (_, _) =>
        {
            // Each row opens a fresh page — reset the URL so the URL-change
            // heuristic fires per row rather than only on the first.
            page.CurrentUrl = new Uri("https://example.com/form");
            return Task.FromResult<IBrowserPage>(page);
        };
        var progress = new ProgressCapture();

        var outcome = await RunAsync(cap, """
            {
              "schemaRef": "sites/example-com/forms/contact",
              "allowedHosts": ["example.com"],
              "rows": [
                {"email":"a@example.com","message":"hi"},
                {"email":"b@example.com","message":"hello"}
              ]
            }
            """, progress);

        var result = outcome.Value!;
        Assert.Equal("done", result.Status);
        Assert.Equal(2, result.SuccessCount);
        Assert.Equal(0, result.FailureCount);
        // Before and after each row; the "after" reports carry the row outcome.
        Assert.Equal(
            ["Submitting row 1 of 2", "Row 1 of 2: success", "Submitting row 2 of 2", "Row 2 of 2: success"],
            progress.Messages);
        Assert.Equal([0.5, 1, 1.5, 2], progress.Reports.Select(r => r.Progress!.Value));
        Assert.All(progress.Reports, r => Assert.Equal(2, r.Total));
    }

    [Fact]
    public async Task AbortOnFirst_StopsAtFailedRow()
    {
        var (cap, factory, _) = Build();
        var page = new StubBrowserPage
        {
            CurrentUrl = new Uri("https://example.com/form")
            // no OnClick → URL never changes → rows fail (URL-change fallback)
        };
        factory.PageResponder = (_, _) => Task.FromResult<IBrowserPage>(page);
        var inlineJson = JsonSerializer.Serialize(SampleSchema(), FormSchema.SerializerOptions);

        var outcome = await RunAsync(cap, $$"""
            {
              "schema": {{inlineJson}},
              "allowedHosts": ["example.com"],
              "rows": [
                {"email":"a@example.com","message":"1"},
                {"email":"b@example.com","message":"2"},
                {"email":"c@example.com","message":"3"}
              ]
            }
            """);

        var result = outcome.Value!;
        Assert.Equal("failed", result.Status);
        Assert.Single(result.Rows);
        Assert.Equal(2, result.Pending);
    }

    [Fact]
    public async Task ContinueMode_RunsAllRowsEvenWhenSomeFail()
    {
        var (cap, factory, _) = Build();
        // First row fails (URL unchanged); then OnClick changes the URL so
        // subsequent rows succeed via URL change.
        var attempts = 0;
        var page = new StubBrowserPage { CurrentUrl = new Uri("https://example.com/form") };
        page.OnClick = _ =>
        {
            attempts++;
            if (attempts >= 2)
                page.CurrentUrl = new Uri($"https://example.com/thanks/{attempts}");
        };
        factory.PageResponder = (_, _) =>
        {
            // Fresh session page per row — reset URL.
            page.CurrentUrl = new Uri("https://example.com/form");
            return Task.FromResult<IBrowserPage>(page);
        };
        var inlineJson = JsonSerializer.Serialize(SampleSchema(), FormSchema.SerializerOptions);

        var outcome = await RunAsync(cap, $$"""
            {
              "schema": {{inlineJson}},
              "allowedHosts": ["example.com"],
              "mode": "continue",
              "rows": [
                {"email":"a@example.com","message":"1"},
                {"email":"b@example.com","message":"2"},
                {"email":"c@example.com","message":"3"}
              ]
            }
            """);

        var result = outcome.Value!;
        Assert.Equal("partial", result.Status);
        Assert.Equal(3, result.Rows.Count);
        Assert.Equal(0, result.Pending);
        Assert.Equal(1, result.FailureCount);
    }

    [Fact]
    public async Task ValidationFails_WhenRequiredFieldMissing()
    {
        var (cap, factory, _) = Build();
        var page = SubmittingPage();
        factory.PageResponder = (_, _) => Task.FromResult<IBrowserPage>(page);
        var inlineJson = JsonSerializer.Serialize(SampleSchema(), FormSchema.SerializerOptions);

        var outcome = await RunAsync(cap, $$"""
            {
              "schema": {{inlineJson}},
              "allowedHosts": ["example.com"],
              "rows": [ {"message":"missing email"} ]
            }
            """);

        var firstRow = outcome.Value!.Rows[0];
        Assert.Equal("validation-error", firstRow.Status);
        Assert.Contains("email", firstRow.Error!);
        // Validation should have short-circuited before any navigation.
        Assert.DoesNotContain(page.Actions, a => a.StartsWith("navigate:"));
    }

    [Fact]
    public async Task UsesSuccessIndicator_WhenProvided()
    {
        var (cap, factory, _) = Build();
        var page = new StubBrowserPage { CurrentUrl = new Uri("https://example.com/form") };
        page.OnClick = _ => { /* don't change URL; rely on successIndicator */ };
        factory.PageResponder = (_, _) => Task.FromResult<IBrowserPage>(page);
        var inlineJson = JsonSerializer.Serialize(SampleSchema(), FormSchema.SerializerOptions);

        var outcome = await RunAsync(cap, $$"""
            {
              "schema": {{inlineJson}},
              "allowedHosts": ["example.com"],
              "successIndicator": ".thanks",
              "rows": [ {"email":"a@example.com","message":"hi"} ]
            }
            """);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Contains("wait:.thanks", page.Actions);
    }

    [Fact]
    public async Task BrowserFailureMidBatch_KeepsTheRowsAlreadySubmitted()
    {
        var (cap, factory, _) = Build();
        var opened = 0;
        factory.PageResponder = (_, _) =>
        {
            if (++opened == 3)
                throw new InvalidOperationException("browser crashed");
            return Task.FromResult<IBrowserPage>(SubmittingPage());
        };
        var inlineJson = JsonSerializer.Serialize(SampleSchema(), FormSchema.SerializerOptions);

        var outcome = await RunAsync(cap, $$"""
            {
              "schema": {{inlineJson}},
              "allowedHosts": ["example.com"],
              "rows": [
                {"email":"a@example.com"}, {"email":"b@example.com"},
                {"email":"c@example.com"}, {"email":"d@example.com"}
              ]
            }
            """);

        // Not an error result: the caller must learn which rows went through,
        // or a retry would submit them twice.
        Assert.False(outcome.IsError);
        var result = outcome.Value!;
        Assert.Equal("partial", result.Status);
        Assert.Equal(2, result.SuccessCount);
        Assert.Equal([0, 1], result.Rows.Select(r => r.Index));
        Assert.Equal(2, result.Pending);
        Assert.Contains("browser crashed", result.Error);
        Assert.Contains("after 2 of 4", result.Error);
    }

    [Fact]
    public async Task MissingSchemaResource_ReportsError()
    {
        var (cap, _, _) = Build();

        var outcome = await RunAsync(cap, """
            {
              "schemaRef": "sites/example-com/forms/absent",
              "allowedHosts": ["example.com"],
              "rows": [ {"email":"a@example.com"} ]
            }
            """);

        Assert.True(outcome.IsError);
        Assert.Contains("No schema.json resource", outcome.Error);
    }

    /// <summary>
    /// Builds the input from a JSON argument object, the way MCP arguments
    /// arrive: each top-level property maps to one tool parameter.
    /// </summary>
    internal static (ExecuteFormBatchInput? Input, string? Error) CreateFromJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement.Clone();
        string? Str(string name) => root.TryGetProperty(name, out var v) ? v.GetString() : null;

        IReadOnlyList<JsonElement>? rows = null;
        if (root.TryGetProperty("rows", out var r))
            rows = [.. r.EnumerateArray()];

        string[]? hosts = root.TryGetProperty("allowedHosts", out var h)
            ? [.. h.EnumerateArray().Select(e => e.GetString()!)]
            : null;

        JsonElement? schema = root.TryGetProperty("schema", out var s) ? s : null;

        return ExecuteFormBatchInput.Create(
            Str("schemaRef"), schema, rows, hosts, Str("credentialId"), Str("mode"), Str("successIndicator"),
            Str("confirm"), Str("sessionRef"));
    }

    /// <summary>Runs a batch; by default the confirmation is approved (<see cref="ProgressCapture"/>).</summary>
    private static Task<CapabilityOutcome<FormBatchResult>> RunAsync(
        ExecuteFormBatchCapability cap, string json, ITaskInteraction? interaction = null, ICallerContext? caller = null)
    {
        var (input, error) = CreateFromJson(json);
        Assert.Null(error);
        return cap.ExecuteAsync(input!, caller ?? TestCaller.Default, interaction ?? new ProgressCapture(), CancellationToken.None);
    }

    internal static async Task SeedSchemaAsync(FakeSkillStore store, string name, FormSchema schema)
    {
        var skill = new Skill(
            Name: name,
            Summary: "test",
            Content: "seeded",
            CreatedAt: DateTimeOffset.UtcNow);
        var resource = new SkillResourceInput(
            Filename: "schema.json",
            Type: SkillResourceType.JsonSchema,
            Description: "test",
            Content: schema.Serialize());
        await store.SaveAsync(skill, [resource]);
    }

    internal static FormSchema SampleSchema() => new(
        Version: FormSchema.CurrentVersion,
        Url: "https://example.com/form",
        FormSelector: "#contact",
        SubmitSelector: "#submit",
        SuccessIndicator: null,
        Fields:
        [
            new FormField(
                Name: "email",
                Type: FormFieldType.Email,
                Selector: "input[name=\"email\"]",
                Label: "Email",
                Required: true),
            new FormField(
                Name: "message",
                Type: FormFieldType.TextArea,
                Selector: "textarea[name=\"message\"]",
                Label: "Message",
                Required: false)
        ],
        Notes: null);

    internal static StubBrowserPage SubmittingPage()
    {
        var page = new StubBrowserPage { CurrentUrl = new Uri("https://example.com/form") };
        page.OnClick = sel =>
        {
            if (sel == "#submit")
                page.CurrentUrl = new Uri("https://example.com/thanks");
        };
        return page;
    }

    private static (ExecuteFormBatchCapability Capability, StubBrowserSessionFactory Factory, FakeSkillStore Skills) Build()
    {
        var (cap, factory, skills, _) = BuildWithConfirmation(TestConfirmation.Create());
        return (cap, factory, skills);
    }

    internal static (ExecuteFormBatchCapability Capability, StubBrowserSessionFactory Factory, FakeSkillStore Skills,
        Capabilities.Confirmation.InMemorySessionStateStore Store) BuildWithConfirmation(
        (Capabilities.Confirmation.ConfirmationGate Gate, Capabilities.Confirmation.ContextHoldGate Holds,
            Capabilities.Confirmation.InMemorySessionStateStore Store) confirmation,
        IStorageStateStore? savedSessions = null,
        ICredentialBroker? broker = null)
    {
        var factory = new StubBrowserSessionFactory();
        var skills = new FakeSkillStore();
        var cap = new ExecuteFormBatchCapability(
            factory,
            broker ?? new ThrowingCredentialBroker(),
            skills,
            confirmation.Gate,
            confirmation.Store,
            savedSessions ?? TestStores.SavedSessions(),
            NullLogger<ExecuteFormBatchCapability>.Instance);
        return (cap, factory, skills, confirmation.Store);
    }

    private sealed class ThrowingCredentialBroker : ICredentialBroker
    {
        public Task<CredentialReference> ResolveAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default) =>
            throw new CredentialNotFoundException(credentialId);
    }
}
