using System.Text.Json;
using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Capabilities.BrowserTask;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Takeover;
using Foragent.Credentials;
using Microsoft.Extensions.AI;
using Xunit;

namespace Foragent.Agent.Tests.BrowserTask;

/// <summary>
/// browser_task's step-12 tools and session reuse: <c>request_takeover</c>
/// (spec §5.7 item 2), <c>fill_credential</c> (§6.6) and the saved session
/// per tenant and credential (§6.5).
/// </summary>
public class BrowserTaskTakeoverTests
{
    private const string CredentialId = "site-login";
    private const string Secret = "CANARY-pw-91ac-never-shown";
    private const string UserRef = "e1";
    private const string PasswordRef = "e2";
    private const string SignInRef = "e3";

    /// <summary>
    /// The test credential, bound by default to <c>social.example</c> and the
    /// test caller's tenant, which is what <c>fill_credential</c> needs.
    /// </summary>
    private static CredentialReference Credential(params string[] hosts) =>
        Credential(hosts.Length == 0 ? ["social.example"] : hosts, [TestCaller.Default.TenantId]);

    private static CredentialReference Credential(string[] hosts, string[] tenants) => CredentialReference.FromText(
        CredentialId, "username-password",
        new Dictionary<string, string> { ["identifier"] = "rocky", ["password"] = Secret },
        hosts, tenants);

    private static ChatResponse Call(string name, object? args = null) => ScriptedChatClient.ToolCall(name, args);

    private static (BrowserTaskCapability Capability, FakeBrowserAgentPage Page, FakeAgentBrowserSessionFactory Factory,
        ScriptedChatClient Scripted) Build(BrowserTaskDeps deps, params ChatResponse[] script)
    {
        var (cap, page, factory, scripted, _, _) = BrowserTaskCapabilityTests.BuildFull(
            new FakeSkillStore(), new FakeLongTermMemory(), deps, script);
        page.CurrentUrl = new Uri("https://social.example/login");
        page.Descriptions[UserRef] = FakeBrowserAgentPage.TextBox("Username", path: "#user");
        page.Descriptions[PasswordRef] = FakeBrowserAgentPage.TextBox("Password", type: "password", path: "#pw");
        page.Descriptions[SignInRef] = FakeBrowserAgentPage.PostButton("Sign in", path: "#signin");
        return (cap, page, factory, scripted);
    }

    private static Task<CapabilityOutcome<BrowserTaskResult>> RunAsync(
        BrowserTaskCapability capability, ITaskInteraction interaction, string? credentialId = CredentialId,
        string[]? allowedHosts = null, ICallerContext? caller = null, string? sessionRef = null) =>
        BrowserTaskCapabilityTests.RunAsync(
            capability, "sign in and read the feed", allowedHosts ?? ["social.example"],
            credentialId: credentialId, interaction: interaction, caller: caller, sessionRef: sessionRef);

    /// <summary>The text of every tool result the planner received.</summary>
    private static List<string> ToolResults(ScriptedChatClient scripted) =>
        [.. scripted.LastMessages.SelectMany(m => m.Contents).OfType<FunctionResultContent>().Select(r => r.Result?.ToString() ?? "")];

    // ── request_takeover ─────────────────────────────────────────────────

    [Fact]
    public async Task Takeover_Completed_ContinuesThePlanner_AndSavesTheSessionUnderTheCredential()
    {
        var saved = TestStores.SavedSessions();
        var host = new FakeTakeoverHost { AutoComplete = TakeoverEnd.Done };
        var (cap, _, factory, scripted) = Build(
            new BrowserTaskDeps(Host: host, Credentials: new TestCredentialBroker(Credential()), Saved: saved),
            Call("request_takeover", new { reason = "Enter the 2FA code" }),
            Call("snapshot"),
            Call("done", new { summary = "signed in" }),
            ScriptedChatClient.Text("stop"));
        factory.ExportedState = """{"cookies":[{"name":"after-takeover"}]}""";
        var interaction = new ScriptedTaskInteraction();

        var outcome = await RunAsync(cap, interaction);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Contains("The human finished. Call snapshot and continue.", ToolResults(scripted));
        Assert.Equal("Enter the 2FA code", Assert.Single(interaction.TakeoverRequests).Reason);
        var stored = await saved.LoadAsync(TestCaller.Default.TenantId, CredentialId);
        Assert.Equal(factory.ExportedState, stored?.Json);
    }

    [Fact]
    public async Task Takeover_WithoutACredential_StillWorks_AndSavesNothing()
    {
        var saved = TestStores.SavedSessions();
        var (cap, _, _, _) = Build(
            new BrowserTaskDeps(Host: new FakeTakeoverHost(), Saved: saved),
            Call("request_takeover", new { reason = "Solve the captcha" }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));

        var outcome = await RunAsync(cap, new ScriptedTaskInteraction(), credentialId: null);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Equal(0, saved.Count);
    }

    public static TheoryData<TakeoverOffer, TakeoverEnd?, bool, bool, string, string> NotCompletedCases => new()
    {
        // offer, view outcome, interaction can take over, host configured, status, summary contains
        { TakeoverOffer.Declined, null, true, true, "rejected", "declined" },
        { TakeoverOffer.Accepted, TakeoverEnd.Cancelled, true, true, "rejected", "couldn't finish" },
        { TakeoverOffer.Accepted, TakeoverEnd.Done, false, true, "rejected", "URL-mode elicitation" },
        { TakeoverOffer.Accepted, TakeoverEnd.Done, true, false, "rejected", "Takeover:PublicBaseUrl" },
    };

    [Theory]
    [MemberData(nameof(NotCompletedCases))]
    public async Task Takeover_NotCompleted_EndsTheTask(
        TakeoverOffer offer, TakeoverEnd? end, bool canTakeover, bool configured, string status, string summary)
    {
        var (cap, page, _, scripted) = Build(
            new BrowserTaskDeps(Host: new FakeTakeoverHost { AutoComplete = end, Configured = configured }),
            Call("request_takeover", new { reason = "Solve the captcha" }),
            // A planner that ignores "task ended" can't act.
            Call("click", new { @ref = "e9" }),
            Call("done", new { summary = "done anyway?" }),
            ScriptedChatClient.Text("stop"));

        var outcome = await RunAsync(cap, new ScriptedTaskInteraction { Offer = offer, CanTakeover = canTakeover }, credentialId: null);

        Assert.Equal(status, outcome.Value!.Status);
        Assert.Contains(summary, outcome.Value.Summary);
        Assert.Null(outcome.Value.SessionRef);
        Assert.Empty(page.Clicks);
        Assert.All(ToolResults(scripted).Skip(1), r => Assert.Equal("Task ended — stop. Do not call any more tools.", r));
    }

    [Fact]
    public async Task Takeover_Timeout_IsSuspended_WithAResumableSessionRef()
    {
        var confirmation = TestConfirmation.Create(holdTimeout: TimeSpan.FromMilliseconds(100));
        var (cap, _, _, _) = Build(
            new BrowserTaskDeps(Confirmation: confirmation, Host: new FakeTakeoverHost { AutoComplete = null },
                HoldTimeout: TimeSpan.FromMilliseconds(100)),
            Call("request_takeover", new { reason = "Solve the captcha" }),
            ScriptedChatClient.Text("stop"));

        var outcome = await RunAsync(cap, new ScriptedTaskInteraction(), credentialId: null);

        Assert.Equal("suspended", outcome.Value!.Status);
        Assert.NotNull(confirmation.Store.Peek(TestCaller.Default.TenantId, outcome.Value.SessionRef!));
    }

    // ── fill_credential ──────────────────────────────────────────────────

    [Fact]
    public async Task FillCredential_TypesTheValue_ButItNeverReachesTheModelProgressOrResult()
    {
        var (cap, page, _, scripted) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential())),
            Call("snapshot"),
            Call("fill_credential", new { @ref = UserRef, field = "identifier" }),
            Call("fill_credential", new { @ref = PasswordRef, field = "password" }),
            Call("click", new { @ref = SignInRef }),
            Call("done", new { summary = "signed in" }),
            ScriptedChatClient.Text("stop"));
        var progress = new ProgressCapture();

        var outcome = await RunAsync(cap, progress);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Contains($"type:{PasswordRef}:{Secret.Length}", page.Actions);
        Assert.Contains($"type:{UserRef}:{"rocky".Length}", page.Actions);
        // A "Sign in" click right after fill_credential needs no confirmation.
        Assert.Equal([SignInRef], page.Clicks);
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(scripted.LastMessages, AIJsonUtilities.DefaultOptions));
        Assert.DoesNotContain(Secret, JsonSerializer.Serialize(outcome.Value));
        Assert.DoesNotContain(progress.Messages, m => m.Contains(Secret, StringComparison.Ordinal));
        Assert.Contains("Step 3: fill credential into e2", progress.Messages);
        // The prompt names the fields, never the values.
        var prompt = scripted.FirstMessages.Single(m => m.Role == ChatRole.User).Text;
        Assert.Contains("identifier, password", prompt);
        Assert.DoesNotContain("rocky", prompt);
    }

    [Fact]
    public async Task FillCredential_IsMaskedInALaterConfirmation()
    {
        var (cap, page, _, _) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential())),
            Call("fill_credential", new { @ref = PasswordRef, field = "password" }),
            Call("type", new { @ref = UserRef, text = "visible text" }),
            Call("confirm", new { @ref = "e7", action = "Post", summary = "Posts." }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions["e7"] = FakeBrowserAgentPage.PostButton("Post", path: "#post");
        var interaction = new ScriptedTaskInteraction(ConfirmationOutcome.Rejected);

        await RunAsync(cap, interaction);

        var fields = Assert.Single(interaction.Requests).Fields;
        var password = fields.Single(f => f.Label == "Password");
        Assert.True(password.Masked);
        Assert.Equal(ConfirmationField.MaskedValue, password.Value);
        Assert.Contains(fields, f => f is { Label: "Username", Value: "visible text", Masked: false });
        Assert.DoesNotContain(fields, f => f.Value.Contains(Secret));
    }

    public static TheoryData<string, string, string[], string[], string> RefusalCases => new()
    {
        // ref, field, credential hosts, task allowlist, refusal contains
        { PasswordRef, "password", ["other.example"], ["social.example"], "may not be typed on" },
        // The caller's allowlist never widens the credential's own hosts.
        { PasswordRef, "password", ["other.example"], ["social.example", "other.example"], "may not be typed on" },
        { UserRef, "password", ["social.example"], ["social.example"], "goes only into a password input" },
        { PasswordRef, "pin", ["social.example"], ["social.example"], "Valid fields: identifier, password" },
    };

    [Theory]
    [MemberData(nameof(RefusalCases))]
    public async Task FillCredential_Refuses_AndTypesNothing(
        string elementRef, string field, string[] credentialHosts, string[] allowlist, string refusal)
    {
        var (cap, page, _, scripted) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential(credentialHosts))),
            Call("fill_credential", new { @ref = elementRef, field }),
            Call("done", new { summary = "gave up" }),
            ScriptedChatClient.Text("stop"));

        await RunAsync(cap, new ScriptedTaskInteraction(), allowedHosts: allowlist);

        Assert.DoesNotContain(page.Actions, a => a.StartsWith("type:"));
        Assert.Contains(ToolResults(scripted), r => r.Contains(refusal));
    }

    [Theory]
    [InlineData("https://widgets.example/frame")]
    [InlineData("about:srcdoc")]
    public async Task FillCredential_RefusesAFieldInAFrameFromAnotherHost(string frameUrl)
    {
        // The page is on an allowed host, but the password field is in a
        // frame from one the credential isn't allowed on.
        var (cap, page, _, scripted) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential("social.example"))),
            Call("fill_credential", new { @ref = "f1e2", field = "password" }),
            Call("done", new { summary = "gave up" }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions["f1e2"] = FakeBrowserAgentPage.TextBox("Password", type: "password", path: "#pw") with
        {
            DocumentUrl = frameUrl,
        };

        await RunAsync(cap, new ScriptedTaskInteraction(), allowedHosts: ["social.example", "widgets.example"]);

        Assert.DoesNotContain(page.Actions, a => a.StartsWith("type:"));
        Assert.Contains(ToolResults(scripted), r => r.Contains("in a frame from"));
    }

    [Fact]
    public void SystemPrompt_DescribesFillCredential_OnlyWithACredential()
    {
        var without = BrowserTaskCapability.BuildSystemPrompt(hasCredential: false);
        var with = BrowserTaskCapability.BuildSystemPrompt(hasCredential: true);

        Assert.DoesNotContain("fill_credential", without);
        Assert.Contains("request_takeover so the human signs in", without);
        Assert.Contains("fill_credential(ref, field)", with);
        Assert.DoesNotContain("{{", with + without);
        Assert.DoesNotContain("\n\n\n", without.Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task FillCredential_HonoursTheCredentialsOwnHosts_EvenUnderAWildcardAllowlist()
    {
        var (cap, page, _, _) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential("*.example", "social.example"))),
            Call("fill_credential", new { @ref = PasswordRef, field = "password" }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));

        await RunAsync(cap, new ScriptedTaskInteraction(), allowedHosts: ["*"]);

        Assert.Contains($"type:{PasswordRef}:{Secret.Length}", page.Actions);
    }

    public static TheoryData<string[], string[], string, string> NotTypableCases => new()
    {
        // credential hosts, tenants, the caller's url/allowlist host, why
        // No hosts: the caller's own allowlist must not stand in, or it could
        // send the secret to a page it controls.
        { [], ["test-tenant"], "evil.example", "no hosts" },
        // "*" binds nothing.
        { ["*"], ["test-tenant"], "evil.example", "any host" },
        // Bound to another tenant (or none): not this caller's to type.
        { ["social.example"], ["other-tenant"], "social.example", "other tenant" },
        { ["social.example"], [], "social.example", "no tenants" },
    };

    [Theory]
    [MemberData(nameof(NotTypableCases))]
    public async Task FillCredential_IsNotOffered_UnlessTheOperatorBoundTheCredentialToHostsAndThisTenant(
        string[] hosts, string[] tenants, string host, string why)
    {
        _ = why;
        var (cap, page, _, scripted) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential(hosts, tenants))),
            Call("fill_credential", new { @ref = PasswordRef, field = "password" }),
            Call("done", new { summary = "gave up" }),
            ScriptedChatClient.Text("stop"));
        page.CurrentUrl = new Uri($"https://{host}/login");

        var outcome = await BrowserTaskCapabilityTests.RunAsync(
            cap, "sign in at the start url", [host], url: $"https://{host}/login",
            credentialId: CredentialId, interaction: new ScriptedTaskInteraction());

        Assert.False(outcome.IsError);
        Assert.DoesNotContain("fill_credential", ToolNames(scripted));
        Assert.DoesNotContain(page.Actions, a => a.StartsWith("type:"));
        var prompt = scripted.FirstMessages.Single(m => m.Role == ChatRole.User).Text;
        Assert.Contains("can't be typed for this task", prompt);
        Assert.DoesNotContain("fill_credential", BrowserTaskCapability.BuildSystemPrompt(hasCredential: false));
    }

    [Fact]
    public async Task FillCredential_IsOfferedOnlyWithACredential()
    {
        var (without, _, _, plain) = Build(new BrowserTaskDeps(), Call("done", new { summary = "ok" }), ScriptedChatClient.Text("stop"));
        await RunAsync(without, new ScriptedTaskInteraction(), credentialId: null);
        Assert.DoesNotContain("fill_credential", ToolNames(plain));
        Assert.Contains("request_takeover", ToolNames(plain));
        Assert.DoesNotContain("credential is available", plain.FirstMessages.Single(m => m.Role == ChatRole.User).Text);

        var (with, _, _, credentialed) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential())),
            Call("done", new { summary = "ok" }), ScriptedChatClient.Text("stop"));
        await RunAsync(with, new ScriptedTaskInteraction());
        Assert.Contains("fill_credential", ToolNames(credentialed));
    }

    [Fact]
    public async Task ALoginClick_WithoutAFilledCredential_StillNeedsAConfirmation()
    {
        var (cap, page, _, _) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential())),
            Call("type", new { @ref = UserRef, text = "someone" }),
            Call("click", new { @ref = SignInRef }),
            Call("done", new { summary = "?" }),
            ScriptedChatClient.Text("stop"));

        await RunAsync(cap, new ScriptedTaskInteraction());

        Assert.Empty(page.Clicks);
    }

    // ── Session reuse ────────────────────────────────────────────────────

    [Fact]
    public async Task SavedSession_SeedsTheContext_AndThePlannerIsTold()
    {
        var saved = TestStores.SavedSessions();
        await saved.SaveAsync(TestCaller.Default.TenantId, CredentialId, """{"cookies":[{"name":"saved"}]}""");
        var (cap, _, factory, scripted) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential()), Saved: saved),
            Call("done", new { summary = "already signed in" }),
            ScriptedChatClient.Text("stop"));

        await RunAsync(cap, new ScriptedTaskInteraction());

        Assert.Equal("""{"cookies":[{"name":"saved"}]}""", Assert.Single(factory.StorageStates));
        Assert.Contains("saved session for this credential was loaded",
            scripted.FirstMessages.Single(m => m.Role == ChatRole.User).Text);
    }

    [Fact]
    public async Task SessionRef_WinsOverTheSavedSession()
    {
        var confirmation = TestConfirmation.Create();
        var saved = TestStores.SavedSessions();
        await saved.SaveAsync(TestCaller.Default.TenantId, CredentialId, """{"cookies":[{"name":"saved"}]}""");
        var sessionRef = confirmation.Store.Save(TestCaller.Default.TenantId, """{"cookies":[{"name":"suspended"}]}""");
        var (cap, _, factory, _) = Build(
            new BrowserTaskDeps(Confirmation: confirmation, Credentials: new TestCredentialBroker(Credential()), Saved: saved),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));

        await RunAsync(cap, new ScriptedTaskInteraction(), sessionRef: sessionRef);

        Assert.Equal("""{"cookies":[{"name":"suspended"}]}""", Assert.Single(factory.StorageStates));
    }

    [Fact]
    public async Task AnotherTenantsSavedSession_IsNotLoaded()
    {
        var saved = TestStores.SavedSessions();
        await saved.SaveAsync("other-tenant", CredentialId, """{"cookies":[{"name":"theirs"}]}""");
        var (cap, _, factory, _) = Build(
            new BrowserTaskDeps(Credentials: new TestCredentialBroker(Credential()), Saved: saved),
            Call("fail", new { reason = "x" }),
            ScriptedChatClient.Text("stop"));

        await RunAsync(cap, new ScriptedTaskInteraction());

        Assert.Null(Assert.Single(factory.StorageStates));
    }

    [Fact]
    public async Task Done_RefreshesTheSavedSession_ButFailedDoesNot()
    {
        var saved = TestStores.SavedSessions();
        var credentials = new TestCredentialBroker(Credential());
        var (failing, _, _, _) = Build(
            new BrowserTaskDeps(Credentials: credentials, Saved: saved),
            Call("fail", new { reason = "no" }),
            ScriptedChatClient.Text("stop"));
        await RunAsync(failing, new ScriptedTaskInteraction());
        Assert.Null(await saved.LoadAsync(TestCaller.Default.TenantId, CredentialId));

        var (succeeding, _, factory, _) = Build(
            new BrowserTaskDeps(Credentials: credentials, Saved: saved),
            Call("done", new { summary = "yes" }),
            ScriptedChatClient.Text("stop"));
        factory.ExportedState = """{"cookies":[{"name":"fresh"}]}""";
        await RunAsync(succeeding, new ScriptedTaskInteraction());
        Assert.Equal(factory.ExportedState, (await saved.LoadAsync(TestCaller.Default.TenantId, CredentialId))?.Json);
    }

    /// <summary>The tool names the planner was offered on its first turn.</summary>
    private static List<string> ToolNames(ScriptedChatClient scripted) =>
        [.. scripted.FirstOptions?.Tools?.Select(t => t.Name) ?? []];
}
