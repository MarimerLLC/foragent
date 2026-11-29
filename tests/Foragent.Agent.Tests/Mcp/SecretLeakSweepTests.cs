using System.Text.Json;
using Foragent.Agent.Mcp;
using Foragent.Agent.Tests.BrowserTask;
using Foragent.Agent.Tests.Forms;
using Foragent.Capabilities.Forms;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Foragent.Agent.Tests.Mcp;

/// <summary>
/// The secret-leak sweep (#16 acceptance: credentials and form secret values
/// never appear in tool arguments, results, logs or traces). Each scenario
/// runs a tool end to end over real streamable HTTP with every log level
/// captured, every <see cref="System.Diagnostics.ActivitySource"/> recorded and
/// every HTTP body kept, then searches all of it for canaries:
/// <list type="bullet">
///   <item>the credential value (<see cref="ForagentServerHarness.CanarySecret"/>), typed by <c>fill_credential</c>;</item>
///   <item>text the planner types into a password input;</item>
///   <item>a password-field value in a form batch row;</item>
///   <item>a cookie in the saved browser session.</item>
/// </list>
/// Each test also checks the canary really was used, so a sweep that sees
/// nothing because nothing happened can't pass.
/// </summary>
/// <remarks>
/// The harness's function invoker is Microsoft.Extensions.AI's own; the real
/// host's RockBot invoker and Program.cs's log filter are swept by
/// <c>Foragent.Browser.Tests/SecretLeakHostTests</c>.
/// </remarks>
public sealed class SecretLeakSweepTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private const string Credential = ForagentServerHarness.CanarySecret;
    private const string TypedSecret = "TYPED-SECRET-2b8a-do-not-leak";
    private const string FormSecret = "FORM-SECRET-4d1c-do-not-leak";
    private const string CookieSecret = "COOKIE-SECRET-91fe-do-not-leak";

    private readonly CapturingLoggerProvider _logs = new();
    private readonly ActivityCapture _activities = new();

    public void Dispose() => _activities.Dispose();

    // ── browser_task ─────────────────────────────────────────────────────

    /// <summary>Sign in with the credential, type a secret, confirm and post.</summary>
    private static ScriptedChatClient SigningInAndPostingModel() => new(
        ScriptedChatClient.ToolCall("snapshot"),
        ScriptedChatClient.ToolCall("fill_credential", new { @ref = "e1", field = "identifier" }),
        ScriptedChatClient.ToolCall("fill_credential", new { @ref = "e2", field = "password" }),
        ScriptedChatClient.ToolCall("click", new { @ref = "e3" }),
        ScriptedChatClient.ToolCall("type", new { @ref = "e4", text = TypedSecret }),
        ScriptedChatClient.ToolCall("confirm", new { @ref = "e5", action = "Publish post", summary = "Posts publicly." }),
        ScriptedChatClient.ToolCall("click", new { @ref = "e5" }),
        ScriptedChatClient.ToolCall("done", new { summary = "posted" }),
        ScriptedChatClient.Text("stopping"));

    private async Task<ForagentServerHarness> StartAsync(IChatClient model)
    {
        var server = await ForagentServerHarness.StartAsync(model, logs: _logs);
        server.Browser.ExportedState = $$"""{"cookies":[{"name":"sid","value":"{{CookieSecret}}"}],"origins":[]}""";
        var page = server.Browser.AgentPage;
        page.CurrentUrl = new Uri("https://social.example/login");
        page.Descriptions["e1"] = FakeBrowserAgentPage.TextBox("Username", path: "#user");
        page.Descriptions["e2"] = FakeBrowserAgentPage.TextBox("Password", type: "password", path: "#pw");
        page.Descriptions["e3"] = FakeBrowserAgentPage.PostButton("Sign in", path: "#login");
        page.Descriptions["e4"] = FakeBrowserAgentPage.TextBox("Secret note", type: "password", path: "#note");
        page.Descriptions["e5"] = FakeBrowserAgentPage.PostButton("Post", path: "#post");
        return server;
    }

    private static Dictionary<string, object?> BrowserTaskArgs() => new()
    {
        ["intent"] = "sign in and post",
        ["allowedHosts"] = new[] { "social.example" },
        ["credentialId"] = ForagentServerHarness.CanaryCredentialId,
    };

    [Fact]
    public async Task BrowserTask_AsATask_LeaksNoSecret()
    {
        var model = SigningInAndPostingModel();
        await using var server = await StartAsync(model);
        var seen = new List<ElicitRequestParams?>();
        var recorder = new RecordingHandler();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve", seen), recorder: recorder);

        var result = await client.CallToolWithPollingAsync(
            ForagentServerHarness.Call(ForagentTools.BrowserTaskName, BrowserTaskArgs()), 20).AsTask().WaitAsync(Timeout);

        AssertBrowserTaskRan(server, result, seen);
        AssertNoLeak(recorder, seen, model, Credential, TypedSecret, CookieSecret);
    }

    [Fact]
    public async Task BrowserTask_AsAPlainMrtrCall_LeaksNoSecret()
    {
        var model = SigningInAndPostingModel();
        await using var server = await StartAsync(model);
        var seen = new List<ElicitRequestParams?>();
        var recorder = new RecordingHandler();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve", seen), recorder: recorder);

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, BrowserTaskArgs()).AsTask().WaitAsync(Timeout);

        AssertBrowserTaskRan(server, result, seen);
        AssertNoLeak(recorder, seen, model, Credential, TypedSecret, CookieSecret);
    }

    private static void AssertBrowserTaskRan(ForagentServerHarness server, CallToolResult result, List<ElicitRequestParams?> seen)
    {
        Assert.NotEqual(true, result.IsError);
        Assert.Equal("done", Assert.IsType<JsonElement>(result.StructuredContent).GetProperty("status").GetString());
        var page = server.Browser.AgentPage;
        // The positive control: both secrets really went into the page.
        Assert.Contains($"type:e2:{Credential.Length}", page.Actions);
        Assert.Contains($"type:e4:{TypedSecret.Length}", page.Actions);
        Assert.Equal(["e3", "e5"], page.Clicks);
        // The confirmation showed the typed fields, masked.
        var question = Assert.Single(seen)!;
        Assert.Contains("Secret note", question.Message);
        Assert.Contains(Capabilities.Confirmation.ConfirmationField.MaskedValue, question.Message);
    }

    // ── execute_form_batch ───────────────────────────────────────────────

    [Fact]
    public async Task FormBatch_WithAPasswordField_LeaksNoSecret()
    {
        await using var server = await StartAsync(new ScriptedChatClient());
        await server.SavedSessions.SaveAsync(
            ForagentServerHarness.CallerId, ForagentServerHarness.CanaryCredentialId, server.Browser.ExportedState);
        var pages = new List<StubBrowserPage>();
        server.Browser.PageResponder = _ =>
        {
            var page = ExecuteFormBatchCapabilityTests.SubmittingPage();
            lock (pages)
                pages.Add(page);
            return page;
        };
        var seen = new List<ElicitRequestParams?>();
        var recorder = new RecordingHandler();
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve", seen), recorder: recorder);
        var schema = ExecuteFormBatchCapabilityTests.SampleSchema() with
        {
            Fields = [.. ExecuteFormBatchCapabilityTests.SampleSchema().Fields,
                new FormField("pin", FormFieldType.Password, "input[name=\"pin\"]", Label: "PIN")],
        };

        var result = await client.CallToolAsync(ForagentTools.ExecuteFormBatchName, new Dictionary<string, object?>
        {
            ["schema"] = JsonSerializer.SerializeToElement(schema, FormSchema.SerializerOptions),
            ["allowedHosts"] = new[] { "example.com" },
            ["credentialId"] = ForagentServerHarness.CanaryCredentialId,
            ["rows"] = new object[]
            {
                new Dictionary<string, object> { ["email"] = "a@example.com", ["message"] = "hi", ["pin"] = FormSecret },
                new Dictionary<string, object> { ["email"] = "b@example.com", ["message"] = "yo", ["pin"] = FormSecret + "-2" },
            },
        }).AsTask().WaitAsync(Timeout);

        Assert.NotEqual(true, result.IsError);
        Assert.Equal(2, Assert.IsType<JsonElement>(result.StructuredContent).GetProperty("successCount").GetInt32());
        // The positive control: the pin was filled, and the saved session seeded the browser.
        Assert.All(pages, p => Assert.Contains("fill:input[name=\"pin\"]", p.Actions));
        Assert.Contains(server.Browser.StorageStates, s => s?.Contains(CookieSecret) == true);
        Assert.Contains("a@example.com", Assert.Single(seen)!.Message);
        // The caller sent the form secret itself, so it is in the request
        // bodies by design; everything Foragent produced must be clean.
        AssertNoLeak(recorder, seen, model: null, [Credential, FormSecret, CookieSecret], requestsMayContain: [FormSecret]);
    }

    // ── learn_form_schema ────────────────────────────────────────────────

    [Fact]
    public async Task LearnFormSchema_WithASavedSession_LeaksNoSecret()
    {
        await using var server = await StartAsync(new ScriptedChatClient(ScriptedChatClient.Text("{}")));
        await server.SavedSessions.SaveAsync(
            ForagentServerHarness.CallerId, ForagentServerHarness.CanaryCredentialId, server.Browser.ExportedState);
        server.Browser.PageResponder = url => new StubBrowserPage { CurrentUrl = url, FormScan = LearnFormSchemaCapabilityTests.SampleScan() };
        var recorder = new RecordingHandler();
        var client = await server.ConnectAsync(recorder: recorder);

        var result = await client.CallToolAsync(ForagentTools.LearnFormSchemaName, new Dictionary<string, object?>
        {
            ["url"] = "https://example.com/contact",
            ["allowedHosts"] = new[] { "example.com" },
            ["credentialId"] = ForagentServerHarness.CanaryCredentialId,
        }).AsTask().WaitAsync(Timeout);

        Assert.NotEqual(true, result.IsError);
        Assert.Contains(server.Browser.StorageStates, s => s?.Contains(CookieSecret) == true);
        AssertNoLeak(recorder, [], model: null, Credential, CookieSecret);
    }

    // ── credential catalog ───────────────────────────────────────────────

    [Fact]
    public async Task CredentialCatalog_ListsIdsOnly_AndOnlyTheCallersOwn()
    {
        await using var server = await StartAsync(new ScriptedChatClient());
        var recorder = new RecordingHandler();
        var mine = await server.ConnectAsync(recorder: recorder);
        var otherRecorder = new RecordingHandler();
        var theirs = await server.ConnectAsync(ForagentServerHarness.OtherApiKey, recorder: otherRecorder);

        var own = await mine.ReadResourceAsync(ForagentResources.CredentialsUri).AsTask().WaitAsync(Timeout);
        var other = await theirs.ReadResourceAsync(ForagentResources.CredentialsUri).AsTask().WaitAsync(Timeout);

        Assert.Contains(ForagentServerHarness.CanaryCredentialId, Text(own));
        Assert.DoesNotContain(ForagentServerHarness.CanaryCredentialId, Text(other));
        AssertNoLeak(recorder, [], model: null, Credential);
        AssertNoLeak(otherRecorder, [], model: null, Credential);
    }

    private static string Text(ReadResourceResult result) =>
        Assert.IsType<TextResourceContents>(Assert.Single(result.Contents)).Text;

    // ── The sweep ────────────────────────────────────────────────────────

    private void AssertNoLeak(
        RecordingHandler recorder,
        IReadOnlyList<ElicitRequestParams?> elicitations,
        ScriptedChatClient? model,
        params string[] canaries) =>
        AssertNoLeak(recorder, elicitations, model, canaries, requestsMayContain: []);

    private void AssertNoLeak(
        RecordingHandler recorder,
        IReadOnlyList<ElicitRequestParams?> elicitations,
        ScriptedChatClient? model,
        string[] canaries,
        string[] requestsMayContain)
    {
        // The sweep has something to search.
        Assert.NotEmpty(_logs.Records);
        Assert.True(_activities.Count > 0, "no activities were recorded");
        Assert.NotEmpty(recorder.Responses);

        var logs = _logs.AllText();
        var traces = _activities.AllText();
        var responses = string.Join("\n", recorder.Responses);
        var requests = string.Join("\n", recorder.Bodies.Except(recorder.Responses));
        var asked = JsonSerializer.Serialize(elicitations);
        foreach (var canary in canaries)
        {
            Absent(canary, "logs", logs);
            Absent(canary, "traces", traces);
            Absent(canary, "MCP responses (results, progress, elicitations)", responses);
            Absent(canary, "elicitation requests", asked);
            if (!requestsMayContain.Contains(canary))
                Absent(canary, "MCP requests", requests);
        }
        // The planner never sees a credential value or a session cookie (the
        // text it typed itself is its own).
        if (model?.LastMessages is { } messages)
        {
            var conversation = JsonSerializer.Serialize(messages, AIJsonUtilities.DefaultOptions);
            Absent(Credential, "the planner's conversation", conversation);
            Absent(CookieSecret, "the planner's conversation", conversation);
        }
    }

    private static void Absent(string canary, string where, string text) =>
        Assert.False(text.Contains(canary, StringComparison.Ordinal), $"'{canary}' leaked into {where}");
}
