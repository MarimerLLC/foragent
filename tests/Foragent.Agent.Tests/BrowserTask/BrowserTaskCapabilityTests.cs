using Foragent.Capabilities;
using Foragent.Capabilities.BrowserTask;
using Foragent.Credentials;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using RockBot.Host;
using Xunit;

namespace Foragent.Agent.Tests.BrowserTask;

public class BrowserTaskCapabilityTests
{
    // ── Input validation (BrowserTaskInput.Create) ──────────────────────────

    [Fact]
    public void Create_RejectsMissingAllowlist()
    {
        var (input, error) = BrowserTaskInput.Create("do stuff", allowedHosts: null);
        Assert.Null(input);
        Assert.Contains("allowedHosts", error);
    }

    [Fact]
    public void Create_RejectsEmptyAllowlist()
    {
        var (input, error) = BrowserTaskInput.Create("do stuff", allowedHosts: []);
        Assert.Null(input);
        Assert.Contains("allowedHosts", error);
    }

    [Fact]
    public void Create_RejectsMissingIntent()
    {
        var (input, error) = BrowserTaskInput.Create("  ", ["*"]);
        Assert.Null(input);
        Assert.Contains("intent", error);
    }

    [Fact]
    public void Create_RejectsOffAllowlistStartingUrl()
    {
        var (input, error) = BrowserTaskInput.Create("go", ["bsky.app"], url: "https://other.example/");
        Assert.Null(input);
        Assert.Contains("not in the allowlist", error);
    }

    [Fact]
    public void Create_RejectsNonHttpStartingUrl()
    {
        var (input, error) = BrowserTaskInput.Create("go", ["*"], url: "file:///etc/passwd");
        Assert.Null(input);
        Assert.Contains("absolute http(s) URL", error);
    }

    [Theory]
    [InlineData(null, null, BrowserTaskInput.DefaultMaxSteps, BrowserTaskInput.DefaultMaxSeconds)]
    [InlineData(0, 0, 1, 1)]
    [InlineData(10_000, 10_000, BrowserTaskInput.CeilingMaxSteps, BrowserTaskInput.CeilingMaxSeconds)]
    [InlineData(5, 30, 5, 30)]
    public void Create_ClampsBudgets(int? steps, int? seconds, int expectedSteps, int expectedSeconds)
    {
        var (input, error) = BrowserTaskInput.Create("go", ["*"], maxSteps: steps, maxSeconds: seconds);
        Assert.Null(error);
        Assert.Equal(expectedSteps, input!.MaxSteps);
        Assert.Equal(expectedSeconds, input.MaxSeconds);
    }

    // ── Planner runs ────────────────────────────────────────────────────────

    [Fact]
    public async Task DonePayload_ReturnsStructuredResult()
    {
        var (capability, page, _) = Build(
            ScriptedChatClient.ToolCall("snapshot"),
            ScriptedChatClient.ToolCall("done", new { summary = "found the title", result = "Example Domain" }),
            ScriptedChatClient.Text("stopping"));

        var outcome = await RunAsync(capability, "read the page title", ["example.com"], url: "https://example.com/");

        Assert.False(outcome.IsError);
        var result = outcome.Value!;
        Assert.Equal("done", result.Status);
        Assert.Equal("found the title", result.Summary);
        Assert.Equal("Example Domain", result.Result);
        Assert.Equal(1, result.Steps);
        Assert.Contains("snapshot", page.Actions);
    }

    [Fact]
    public async Task Fail_ReturnsFailedStatus()
    {
        var (capability, _, _) = Build(
            ScriptedChatClient.ToolCall("fail", new { reason = "unreachable" }),
            ScriptedChatClient.Text("stopping"));

        var outcome = await RunAsync(capability, "try something", ["*"]);

        Assert.Equal("failed", outcome.Value!.Status);
        Assert.Equal("unreachable", outcome.Value.Summary);
    }

    [Fact]
    public async Task BudgetExhausted_ReturnsIncompleteStatus()
    {
        // Script drives the planner to snapshot repeatedly past the budget.
        // maxSteps=2 — after 2 snapshot calls the tool returns a budget
        // message; the model keeps calling snapshot but each call is a
        // budget-exhausted no-op. The script runs out and returns a final
        // text, ending the loop naturally.
        var responses = new List<ChatResponse>();
        for (var i = 0; i < 10; i++)
            responses.Add(ScriptedChatClient.ToolCall("snapshot"));
        responses.Add(ScriptedChatClient.Text("giving up"));

        var (capability, _, _) = Build([.. responses]);

        var outcome = await RunAsync(capability, "spin forever", ["*"], maxSteps: 2);

        Assert.Equal("incomplete", outcome.Value!.Status);
    }

    [Fact]
    public async Task NavigateTool_RejectsOffAllowlistHosts()
    {
        var (capability, page, _) = Build(
            ScriptedChatClient.ToolCall("navigate", new { url = "https://evil.example/phish" }),
            ScriptedChatClient.ToolCall("done", new { summary = "model gave up" }),
            ScriptedChatClient.Text("stopping"));

        var outcome = await RunAsync(capability, "try", ["bsky.app"]);

        Assert.Equal("done", outcome.Value!.Status);
        // Fake page.NavigateAsync never ran because the tool rejected first.
        Assert.DoesNotContain(page.Actions, a => a.StartsWith("navigate:"));
    }

    [Fact]
    public async Task UnknownCredential_IsAnError_BeforeAnyBrowsing()
    {
        var (capability, page, factory) = Build(ScriptedChatClient.Text("unused"));

        var outcome = await RunAsync(capability, "log in", ["bsky.app"], credentialId: "nope");

        Assert.True(outcome.IsError);
        Assert.Contains("'nope' is not configured", outcome.Error);
        Assert.Empty(page.Actions);
        Assert.Equal(0, factory.SessionsCreated);
    }

    [Fact]
    public async Task Progress_IsReportedPerStep_WithoutTypedText()
    {
        const string secret = "hunter2-super-secret";
        var (capability, _, _) = Build(
            ScriptedChatClient.ToolCall("snapshot"),
            ScriptedChatClient.ToolCall("type", new { @ref = "e1", text = secret }),
            ScriptedChatClient.ToolCall("click", new { @ref = "e2" }),
            ScriptedChatClient.ToolCall("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stopping"));
        var progress = new ProgressCapture();

        await RunAsync(capability, "fill the box", ["example.com"], url: "https://example.com/", interaction: progress);

        Assert.Equal(["Step 1: snapshot example.com", "Step 2: type into e1", "Step 3: click e2"], progress.Messages);
        Assert.Equal([1d, 2d, 3d], progress.Reports.Select(r => r.Progress!.Value));
        Assert.All(progress.Reports, r => Assert.Equal(BrowserTaskInput.DefaultMaxSteps, r.Total));
        Assert.DoesNotContain(progress.Messages, m => m.Contains(secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var (capability, _, _) = Build(ScriptedChatClient.ToolCall("snapshot"), ScriptedChatClient.Text("stopping"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunAsync(capability, "anything", ["*"], ct: cts.Token));
    }

    // ── Learning substrate ──────────────────────────────────────────────────

    [Fact]
    public async Task Priming_InjectsRetrievedSkillIntoUserPrompt()
    {
        var skills = new FakeSkillStore();
        await skills.SaveAsync(new Skill(
            Name: "sites/example-com/login",
            Summary: "Use the app password, not the account password.",
            Content: "Click 'Sign in', enter handle, then password.",
            CreatedAt: DateTimeOffset.UtcNow,
            UpdatedAt: null,
            LastUsedAt: null,
            SeeAlso: []));

        var (capability, _, _, scripted, _, _) = BuildFull(
            skills,
            new FakeLongTermMemory(),
            ScriptedChatClient.ToolCall("done", new { summary = "primed" }),
            ScriptedChatClient.Text("stopping"));

        await RunAsync(capability, "sign in somewhere", ["example.com"]);

        var userMessage = scripted.FirstMessages.Single(m => m.Role == ChatRole.User).Text ?? string.Empty;
        Assert.Contains("Known site knowledge", userMessage);
        Assert.Contains("sites/example-com/login", userMessage);
        Assert.Contains("app password", userMessage);
    }

    [Fact]
    public async Task LearnedSkill_IsWrittenOnSuccess_WhenMultipleNavigations()
    {
        var skills = new FakeSkillStore();

        // Two turns of tool calls drive two navigations, then done() triggers
        // the learned-skill synthesis turn. That synthesis call is the 5th
        // scripted response (summary on line 1, content after a blank line).
        var (capability, _, _, _, _, _) = BuildFull(
            skills,
            new FakeLongTermMemory(),
            ScriptedChatClient.ToolCall("navigate", new { url = "https://example.com/page1" }),
            ScriptedChatClient.ToolCall("navigate", new { url = "https://example.com/page2" }),
            ScriptedChatClient.ToolCall("done", new { summary = "clicked through two pages" }),
            ScriptedChatClient.Text("stopping"),
            // Synthesis turn — separate GetResponseAsync invocation, no tools.
            ScriptedChatClient.Text("Navigate home then click the details link.\n\n## Flow\n1. open /page1\n2. click through to /page2"));

        var outcome = await RunAsync(capability, "follow the page chain", ["example.com"]);

        Assert.Equal("done", outcome.Value!.Status);
        var learned = skills.Saved.Keys.SingleOrDefault(k => k.StartsWith("sites/example-com/learned/"));
        Assert.NotNull(learned);
        var skill = skills.Saved[learned!];
        Assert.Equal("Navigate home then click the details link.", skill.Summary);
        Assert.Contains("Flow", skill.Content);
        Assert.Contains("page1", skill.Content);
    }

    [Fact]
    public async Task LearnedSkill_IsNotWritten_OnSingleNavigationTask()
    {
        var skills = new FakeSkillStore();

        var (capability, _, _, _, _, _) = BuildFull(
            skills,
            new FakeLongTermMemory(),
            ScriptedChatClient.ToolCall("done", new { summary = "read it", result = "ok" }),
            ScriptedChatClient.Text("stopping"));

        await RunAsync(capability, "read one page", ["example.com"], url: "https://example.com/");

        Assert.DoesNotContain(skills.Saved.Keys, k => k.StartsWith("sites/example-com/learned/"));
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    internal static Task<CapabilityOutcome<BrowserTaskResult>> RunAsync(
        BrowserTaskCapability capability,
        string intent,
        string[] allowedHosts,
        string? url = null,
        string? credentialId = null,
        int? maxSteps = null,
        ITaskInteraction? interaction = null,
        CancellationToken ct = default,
        string? confirm = null,
        string? sessionRef = null,
        ICallerContext? caller = null)
    {
        var (input, error) = BrowserTaskInput.Create(
            intent, allowedHosts, url, credentialId, maxSteps, confirm: confirm, sessionRef: sessionRef);
        Assert.Null(error);
        return capability.ExecuteAsync(input!, caller ?? TestCaller.Default, interaction ?? NullTaskInteraction.Instance, ct);
    }

    private static (BrowserTaskCapability Capability, FakeBrowserAgentPage Page, FakeAgentBrowserSessionFactory Factory) Build(
        params ChatResponse[] script)
    {
        var (cap, page, factory, _, _, _) = BuildFull(new FakeSkillStore(), new FakeLongTermMemory(), script);
        return (cap, page, factory);
    }

    internal static (
        BrowserTaskCapability Capability,
        FakeBrowserAgentPage Page,
        FakeAgentBrowserSessionFactory Factory,
        ScriptedChatClient Scripted,
        FakeSkillStore Skills,
        FakeLongTermMemory Memory) BuildFull(
            FakeSkillStore skillStore,
            FakeLongTermMemory memory,
            params ChatResponse[] script) =>
        BuildFull(skillStore, memory, TestConfirmation.Create(), script);

    internal static (
        BrowserTaskCapability Capability,
        FakeBrowserAgentPage Page,
        FakeAgentBrowserSessionFactory Factory,
        ScriptedChatClient Scripted,
        FakeSkillStore Skills,
        FakeLongTermMemory Memory) BuildFull(
            FakeSkillStore skillStore,
            FakeLongTermMemory memory,
            (Capabilities.Confirmation.ConfirmationGate Gate, Capabilities.Confirmation.ContextHoldGate Holds,
                Capabilities.Confirmation.InMemorySessionStateStore Store) confirmation,
            params ChatResponse[] script) =>
        BuildFull(skillStore, memory, new BrowserTaskDeps(Confirmation: confirmation), script);

    /// <summary>
    /// The capability over fakes. <paramref name="deps"/> overrides the
    /// gates, takeover host, credentials and saved-session store.
    /// </summary>
    internal static (
        BrowserTaskCapability Capability,
        FakeBrowserAgentPage Page,
        FakeAgentBrowserSessionFactory Factory,
        ScriptedChatClient Scripted,
        FakeSkillStore Skills,
        FakeLongTermMemory Memory) BuildFull(
            FakeSkillStore skillStore,
            FakeLongTermMemory memory,
            BrowserTaskDeps deps,
            params ChatResponse[] script)
    {
        var page = new FakeBrowserAgentPage();
        var factory = new FakeAgentBrowserSessionFactory(page);

        var scripted = new ScriptedChatClient(script);
        var wrapped = new ChatClientBuilder(scripted)
            .UseFunctionInvocation()
            .Build();

        var confirmation = deps.Confirmation ?? TestConfirmation.Create(deps.HoldTimeout);
        var priming = new BrowserTaskPriming(
            skillStore,
            memory,
            NullLogger<BrowserTaskPriming>.Instance);

        var capability = new BrowserTaskCapability(
            factory,
            wrapped,
            deps.Credentials ?? new StubCredentialBroker(),
            priming,
            skillStore,
            confirmation.Gate,
            TestConfirmation.Takeover(confirmation, deps.Host ?? new FakeTakeoverHost(), deps.HoldTimeout),
            confirmation.Store,
            deps.Saved ?? TestStores.SavedSessions(),
            NullLogger<BrowserTaskCapability>.Instance);

        return (capability, page, factory, scripted, skillStore, memory);
    }

    internal sealed class StubCredentialBroker : ICredentialBroker
    {
        public Task<CredentialReference> ResolveAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default) =>
            throw new CredentialNotFoundException(credentialId);
    }
}

/// <summary>What <see cref="BrowserTaskCapabilityTests.BuildFull(FakeSkillStore, FakeLongTermMemory, BrowserTaskDeps, ChatResponse[])"/> wires in; null means the default fake.</summary>
internal sealed record BrowserTaskDeps(
    (Capabilities.Confirmation.ConfirmationGate Gate, Capabilities.Confirmation.ContextHoldGate Holds,
        Capabilities.Confirmation.InMemorySessionStateStore Store)? Confirmation = null,
    Capabilities.Takeover.ITakeoverHost? Host = null,
    ICredentialBroker? Credentials = null,
    IStorageStateStore? Saved = null,
    TimeSpan? HoldTimeout = null);
