using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Capabilities.Forms;
using Foragent.Credentials;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using Xunit;

namespace Foragent.Agent.Tests.Forms;

public class LearnFormSchemaCapabilityTests
{
    [Fact]
    public void Create_RejectsMissingUrl()
    {
        var (input, error) = LearnFormSchemaInput.Create(null, ["example.com"]);
        Assert.Null(input);
        Assert.Contains("url", error);
    }

    [Fact]
    public void Create_RejectsMissingAllowlist()
    {
        var (input, error) = LearnFormSchemaInput.Create("https://example.com/form", null);
        Assert.Null(input);
        Assert.Contains("allowedHosts", error);
    }

    [Fact]
    public void Create_RejectsUrlOffAllowlist()
    {
        var (input, error) = LearnFormSchemaInput.Create("https://evil.example/", ["example.com"]);
        Assert.Null(input);
        Assert.Contains("not in the allowlist", error);
    }

    [Fact]
    public async Task ReturnsSchema_AndPersistsSkillWithResource()
    {
        var (cap, factory, skills) = Build();
        var page = new StubBrowserPage { FormScan = SampleScan() };
        factory.PageResponder = (_, _) => Task.FromResult<IBrowserPage>(page);
        var progress = new ProgressCapture();

        var outcome = await RunAsync(cap, "https://example.com/contact", ["example.com"], interaction: progress);

        Assert.False(outcome.IsError);
        var result = outcome.Value!;
        Assert.Equal("done", result.Status);
        Assert.StartsWith("sites/example-com/forms/", result.SkillName);
        Assert.Equal(2, result.Schema.Fields.Count);

        var saved = skills.Saved[result.SkillName];
        Assert.NotNull(saved.Manifest);
        Assert.Contains(saved.Manifest!, r => r.Filename == "schema.json" && r.Type == SkillResourceType.JsonSchema);

        // Resource content round-trips as a FormSchema.
        var resourceJson = skills.Resources[result.SkillName]["schema.json"];
        var roundtrip = FormSchema.Deserialize(resourceJson);
        Assert.Equal(2, roundtrip.Fields.Count);
        Assert.Contains(roundtrip.Fields, f => f.Name == "email" && f.Type == FormFieldType.Email && f.Required);
        Assert.Contains(roundtrip.Fields, f => f.Name == "message" && f.Type == FormFieldType.TextArea);

        Assert.Contains("Scanning form", progress.Messages);
    }

    [Fact]
    public async Task ReturnsError_WhenScanFindsNoForm()
    {
        var (cap, factory, _) = Build();
        var page = new StubBrowserPage { FormScan = null };
        factory.PageResponder = (_, _) => Task.FromResult<IBrowserPage>(page);

        var outcome = await RunAsync(cap, "https://example.com/noform", ["example.com"]);

        Assert.True(outcome.IsError);
        Assert.Contains("No form", outcome.Error);
    }

    [Fact]
    public async Task MissingCredential_IsReported()
    {
        var (cap, _, _) = Build();

        var outcome = await RunAsync(cap, "https://example.com/", ["example.com"], credentialId: "not-there");

        Assert.True(outcome.IsError);
        Assert.Contains("not-there", outcome.Error);
        Assert.Contains("not configured", outcome.Error);
    }

    private static Task<CapabilityOutcome<LearnFormSchemaResult>> RunAsync(
        LearnFormSchemaCapability cap,
        string url,
        string[] allowedHosts,
        string? credentialId = null,
        ITaskInteraction? interaction = null,
        ICallerContext? caller = null)
    {
        var (input, error) = LearnFormSchemaInput.Create(url, allowedHosts, credentialId: credentialId);
        Assert.Null(error);
        return cap.ExecuteAsync(input!, caller ?? TestCaller.Default, interaction ?? NullTaskInteraction.Instance, CancellationToken.None);
    }

    internal static FormScan SampleScan() => new(
        Url: new Uri("https://example.com/contact"),
        FormSelector: "#contact-form",
        SubmitSelector: "#submit",
        Fields:
        [
            new FormScanField(
                Tag: "input", InputType: "email", Name: "email", Id: "email-input",
                Label: "Email", Required: true, Pattern: null, Min: null, Max: null,
                MaxLength: 120, Options: null, Selector: "input[name=\"email\"]"),
            new FormScanField(
                Tag: "textarea", InputType: null, Name: "message", Id: "msg",
                Label: "Message:", Required: false, Pattern: null, Min: null, Max: null,
                MaxLength: 1000, Options: null, Selector: "textarea[name=\"message\"]")
        ]);

    internal static (LearnFormSchemaCapability Capability, StubBrowserSessionFactory Factory, FakeSkillStore Skills) Build(
        IStorageStateStore? savedSessions = null, ICredentialBroker? credentials = null)
    {
        var factory = new StubBrowserSessionFactory();
        var skills = new FakeSkillStore();
        // Enricher doesn't run for forms without Select/Radio fields, so an
        // always-empty chat client is safe; it would only be reached for
        // sample forms that include a select.
        var chat = new StubChatClient((_, _) => Task.FromResult(new ChatResponse([])));
        var enricher = new FormSchemaEnricher(chat, NullLogger<FormSchemaEnricher>.Instance);
        var cap = new LearnFormSchemaCapability(
            factory,
            credentials ?? new ThrowingCredentialBroker(),
            enricher,
            skills,
            savedSessions ?? TestStores.SavedSessions(),
            NullLogger<LearnFormSchemaCapability>.Instance);
        return (cap, factory, skills);
    }

    private sealed class ThrowingCredentialBroker : ICredentialBroker
    {
        public Task<CredentialReference> ResolveAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default) =>
            throw new CredentialNotFoundException(credentialId);
    }
}
