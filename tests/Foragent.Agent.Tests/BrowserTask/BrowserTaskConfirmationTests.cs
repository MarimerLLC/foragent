using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Capabilities.BrowserTask;
using Foragent.Capabilities.Confirmation;
using Microsoft.Extensions.AI;
using Xunit;

namespace Foragent.Agent.Tests.BrowserTask;

/// <summary>
/// browser_task's confirmation step (spec §5.7 item 3): the planner's
/// <c>confirm</c> tool, the click-side backstop, and how an unapproved step
/// ends the task. The key property: without an approval, the consequential
/// click is never issued.
/// </summary>
public class BrowserTaskConfirmationTests
{
    private const string PostRef = "e5";
    private const string TextRef = "e3";

    private static (BrowserTaskCapability Capability, FakeBrowserAgentPage Page, FakeAgentBrowserSessionFactory Factory,
        InMemorySessionStateStore Store) Build(
        (ConfirmationGate Gate, ContextHoldGate Holds, InMemorySessionStateStore Store)? confirmation,
        params ChatResponse[] script)
    {
        var gate = confirmation ?? TestConfirmation.Create();
        var (cap, page, factory, _, _, _) = BrowserTaskCapabilityTests.BuildFull(
            new FakeSkillStore(), new FakeLongTermMemory(), gate, script);
        page.CurrentUrl = new Uri("https://social.example/compose");
        page.Descriptions[PostRef] = FakeBrowserAgentPage.PostButton();
        page.Descriptions[TextRef] = FakeBrowserAgentPage.TextBox("Post text");
        return (cap, page, factory, gate.Store);
    }

    private static ChatResponse Call(string name, object? args = null) => ScriptedChatClient.ToolCall(name, args);

    private static Task<CapabilityOutcome<BrowserTaskResult>> RunAsync(
        BrowserTaskCapability capability, ITaskInteraction interaction, string? confirm = null,
        string? sessionRef = null, ICallerContext? caller = null) =>
        BrowserTaskCapabilityTests.RunAsync(
            capability, "post hello", ["social.example"], interaction: interaction,
            confirm: confirm, sessionRef: sessionRef, caller: caller);

    [Fact]
    public async Task Approved_ClickGoesThrough_AndTheHumanSawThePayloadBeforeIt()
    {
        var (cap, page, _, _) = Build(null,
            Call("type", new { @ref = TextRef, text = "hello world" }),
            Call("confirm", new { @ref = PostRef, action = "Publish post", summary = "Posts 'hello world' publicly." }),
            Call("click", new { @ref = PostRef }),
            Call("done", new { summary = "posted" }),
            ScriptedChatClient.Text("stop"));
        var interaction = new ScriptedTaskInteraction(ConfirmationOutcome.Approved) { ActionsProbe = () => page.Actions };

        var outcome = await RunAsync(cap, interaction);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Equal([PostRef], page.Clicks);
        var request = Assert.Single(interaction.Requests);
        Assert.Equal("browser_task", request.Tool);
        Assert.Equal("Click 'Post'", request.Action);
        Assert.Contains("Publish post", request.Summary);
        Assert.Equal("social.example", request.TargetUrl!.Host);
        var field = Assert.Single(request.Fields);
        Assert.Equal(("Post text", "hello world", false), (field.Label, field.Value, field.Masked));
        // The question came before the click.
        Assert.DoesNotContain($"click:{PostRef}", Assert.Single(interaction.ActionsWhenAsked));
    }

    [Fact]
    public async Task Rejected_NoClickIsIssued_AndTheTaskEndsRejected()
    {
        var (cap, page, _, store) = Build(null,
            Call("confirm", new { @ref = PostRef, action = "Publish post", summary = "Posts." }),
            // A planner that ignores the "task ended" answer still can't click.
            Call("click", new { @ref = PostRef }),
            Call("done", new { summary = "posted anyway?" }),
            ScriptedChatClient.Text("stop"));

        var outcome = await RunAsync(cap, new ScriptedTaskInteraction(ConfirmationOutcome.Rejected));

        Assert.False(outcome.IsError);
        Assert.Equal("rejected", outcome.Value!.Status);
        Assert.Contains("rejected", outcome.Value.Summary);
        Assert.Null(outcome.Value.SessionRef);
        Assert.Empty(page.Clicks);
    }

    [Fact]
    public async Task ConsequentialClick_WithoutConfirm_IsRefused()
    {
        var (cap, page, _, _) = Build(null,
            Call("click", new { @ref = PostRef }),
            Call("done", new { summary = "gave up" }),
            ScriptedChatClient.Text("stop"));
        var interaction = new ScriptedTaskInteraction();

        await RunAsync(cap, interaction);

        Assert.Empty(page.Clicks);
        Assert.Empty(interaction.Requests);
    }

    [Fact]
    public async Task SubmitInPostForm_IsConsequential_EvenWithABlandName()
    {
        var (cap, page, _, _) = Build(null,
            Call("click", new { @ref = "e9" }),
            Call("done", new { summary = "gave up" }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions["e9"] = new ElementDescription("button", "button", "Go", "submit", "post");

        await RunAsync(cap, new ScriptedTaskInteraction());

        Assert.Empty(page.Clicks);
    }

    [Fact]
    public async Task NonConsequentialClick_NeedsNoConfirmation()
    {
        var (cap, page, _, _) = Build(null,
            Call("click", new { @ref = "e1" }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        var interaction = new ScriptedTaskInteraction();

        await RunAsync(cap, interaction);

        Assert.Equal(["e1"], page.Clicks);
        Assert.Empty(interaction.Requests);
    }

    [Fact]
    public async Task Approval_IsOneShot()
    {
        var (cap, page, _, _) = Build(null,
            Call("confirm", new { @ref = PostRef, action = "Publish", summary = "Posts." }),
            Call("click", new { @ref = PostRef }),
            Call("click", new { @ref = PostRef }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));

        await RunAsync(cap, new ScriptedTaskInteraction());

        Assert.Equal([PostRef], page.Clicks);
    }

    [Fact]
    public async Task TypingAfterConfirm_InvalidatesTheApproval()
    {
        var (cap, page, _, _) = Build(null,
            Call("type", new { @ref = TextRef, text = "what they approved" }),
            Call("confirm", new { @ref = PostRef, action = "Publish", summary = "Posts." }),
            Call("type", new { @ref = TextRef, text = "something else" }),
            Call("click", new { @ref = PostRef }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));

        await RunAsync(cap, new ScriptedTaskInteraction());

        Assert.Empty(page.Clicks);
    }

    [Fact]
    public async Task ApprovalForAnotherElement_DoesNotCover_TheClick()
    {
        var (cap, page, _, _) = Build(null,
            Call("confirm", new { @ref = PostRef, action = "Publish", summary = "Posts." }),
            Call("click", new { @ref = "e6" }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions["e6"] = FakeBrowserAgentPage.PostButton("Delete account data");

        await RunAsync(cap, new ScriptedTaskInteraction());

        Assert.Empty(page.Clicks);
    }

    [Fact]
    public async Task PasswordsAndOneTimeCodes_AreMaskedInTheRequest()
    {
        const string password = "hunter2-secret";
        const string code = "493021";
        var (cap, page, _, _) = Build(null,
            Call("type", new { @ref = "e7", text = password }),
            Call("type", new { @ref = "e8", text = code }),
            Call("type", new { @ref = TextRef, text = "visible" }),
            Call("confirm", new { @ref = PostRef, action = "Sign in and post", summary = "Posts." }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions["e7"] = FakeBrowserAgentPage.TextBox("Password", type: "password");
        page.Descriptions["e8"] = FakeBrowserAgentPage.TextBox("Code", autocomplete: "one-time-code");
        var interaction = new ScriptedTaskInteraction();

        await RunAsync(cap, interaction);

        var fields = Assert.Single(interaction.Requests).Fields.ToDictionary(f => f.Label);
        Assert.Equal(ConfirmationField.MaskedValue, fields["Password"].Value);
        Assert.True(fields["Password"].Masked);
        Assert.Equal(ConfirmationField.MaskedValue, fields["Code"].Value);
        Assert.Equal("visible", fields["Post text"].Value);
        var all = string.Join("|", interaction.Requests.SelectMany(r => r.Fields.Select(f => f.Value)).Append(interaction.Requests[0].Summary));
        Assert.DoesNotContain(password, all);
        Assert.DoesNotContain(code, all);
    }

    [Fact]
    public async Task FieldsTypedOnAnEarlierPage_AreNotInThePayload()
    {
        var (cap, page, _, _) = Build(null,
            Call("type", new { @ref = TextRef, text = "search terms" }),
            Call("navigate", new { url = "https://social.example/compose" }),
            Call("confirm", new { @ref = PostRef, action = "Publish", summary = "Posts." }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        page.CurrentUrl = new Uri("https://social.example/search");
        var interaction = new ScriptedTaskInteraction();

        await RunAsync(cap, interaction);

        Assert.Empty(Assert.Single(interaction.Requests).Fields);
    }

    [Fact]
    public async Task PolicyNever_NeverAsks_AndTheClickGoesThrough()
    {
        var (cap, page, factory, _) = Build(null,
            Call("confirm", new { @ref = PostRef, action = "Publish", summary = "Posts." }),
            Call("click", new { @ref = PostRef }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        var interaction = new ScriptedTaskInteraction(ConfirmationOutcome.Rejected);

        var outcome = await RunAsync(cap, interaction, confirm: "never");

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Empty(interaction.Requests);
        Assert.Equal([PostRef], page.Clicks);
        Assert.Equal(0, factory.Sessions.Single().Exports);
    }

    [Theory]
    [InlineData("Place order")]
    [InlineData("Buy now")]
    [InlineData("Create account")]
    [InlineData("Sign up")]
    [InlineData("Pay $20")]
    public async Task ProhibitedAction_IsRefused_EvenWhenConfirmationWouldApprove(string name)
    {
        var (cap, page, _, _) = Build(null,
            Call("confirm", new { @ref = "e9", action = "Do it", summary = "x" }),
            Call("click", new { @ref = "e9" }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions["e9"] = FakeBrowserAgentPage.PostButton(name);
        var interaction = new ScriptedTaskInteraction(ConfirmationOutcome.Approved);

        // Policy never approves every confirmation: the prohibited list still wins.
        await RunAsync(cap, interaction, confirm: "never");

        Assert.Empty(page.Clicks);
        Assert.Empty(interaction.Requests);
    }

    [Fact]
    public async Task Unavailable_IsRejected_WithGuidance()
    {
        var (cap, page, _, _) = Build(null,
            Call("confirm", new { @ref = PostRef, action = "Publish", summary = "Posts." }),
            Call("click", new { @ref = PostRef }),
            ScriptedChatClient.Text("stop"));

        var outcome = await RunAsync(cap, NullTaskInteraction.Instance);

        Assert.Equal("rejected", outcome.Value!.Status);
        Assert.Contains("MCP task", outcome.Value.Summary);
        Assert.Contains("elicitation", outcome.Value.Summary);
        Assert.Empty(page.Clicks);
    }

    [Fact]
    public async Task TimedOut_IsSuspended_WithAResumableSessionRef()
    {
        var (cap, page, factory, store) = Build(TestConfirmation.Create(holdTimeout: TimeSpan.FromMilliseconds(100)),
            Call("confirm", new { @ref = PostRef, action = "Publish", summary = "Posts." }),
            Call("click", new { @ref = PostRef }),
            ScriptedChatClient.Text("stop"));
        var interaction = new ScriptedTaskInteraction { Answer = ScriptedTaskInteraction.NeverAnswer };

        var outcome = await RunAsync(cap, interaction);

        Assert.Equal("suspended", outcome.Value!.Status);
        Assert.Contains("sessionRef", outcome.Value.Summary);
        var sessionRef = Assert.IsType<string>(outcome.Value.SessionRef);
        Assert.Equal(factory.ExportedState, store.Peek(TestCaller.Default.TenantId, sessionRef));
        Assert.Empty(page.Clicks);
    }

    [Fact]
    public async Task SessionRef_LoadsTheSavedStateIntoTheNewContext()
    {
        var confirmation = TestConfirmation.Create();
        var sessionRef = confirmation.Store.Save(TestCaller.Default.TenantId, """{"cookies":[{"name":"resumed"}]}""");
        var (cap, _, factory, _) = Build(confirmation,
            Call("done", new { summary = "resumed" }),
            ScriptedChatClient.Text("stop"));

        var outcome = await RunAsync(cap, new ScriptedTaskInteraction(), sessionRef: sessionRef);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Equal("""{"cookies":[{"name":"resumed"}]}""", Assert.Single(factory.StorageStates));

        // A ref is single-use: replaying it is an error.
        var replay = await RunAsync(cap, new ScriptedTaskInteraction(), sessionRef: sessionRef);
        Assert.Equal(BrowserTaskCapability.UnknownSessionRefError, replay.Error);
    }

    [Fact]
    public async Task SessionRef_Unknown_Expired_OrOtherTenant_AllReadTheSame()
    {
        var clock = new ManualTimeProvider();
        var confirmation = TestConfirmation.Create(sessionLifetime: TimeSpan.FromMinutes(5), time: clock);
        var other = new TestCaller("other", "other-tenant");
        var othersRef = confirmation.Store.Save(other.TenantId, "{}");
        var expiredRef = confirmation.Store.Save(TestCaller.Default.TenantId, "{}");
        clock.Now += TimeSpan.FromMinutes(6);
        var (cap, _, factory, _) = Build(confirmation, ScriptedChatClient.Text("unused"));

        foreach (var sessionRef in new[] { "no-such-ref", othersRef, expiredRef })
        {
            var outcome = await RunAsync(cap, new ScriptedTaskInteraction(), sessionRef: sessionRef);
            Assert.True(outcome.IsError);
            Assert.Equal(BrowserTaskCapability.UnknownSessionRefError, outcome.Error);
        }
        Assert.Equal(0, factory.SessionsCreated);
    }

    [Fact]
    public async Task ValuesAlreadySent_AreNotShownInTheNextConfirmation()
    {
        var (cap, page, _, _) = Build(null,
            Call("type", new { @ref = TextRef, text = "Reply A" }),
            Call("confirm", new { @ref = PostRef, action = "Reply", summary = "First reply." }),
            Call("click", new { @ref = PostRef }),
            Call("type", new { @ref = "e12", text = "Reply B" }),
            Call("confirm", new { @ref = PostRef, action = "Reply", summary = "Second reply." }),
            Call("click", new { @ref = PostRef }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions["e12"] = FakeBrowserAgentPage.TextBox("Second reply box");
        var interaction = new ScriptedTaskInteraction();

        await RunAsync(cap, interaction);

        Assert.Equal(2, interaction.Requests.Count);
        Assert.Equal(["Reply B"], interaction.Requests[1].Fields.Select(f => f.Value));
        Assert.Equal([PostRef, PostRef], page.Clicks);
    }

    [Fact]
    public async Task Approval_FollowsTheElement_NotTheRef()
    {
        var (cap, page, _, _) = Build(null,
            Call("confirm", new { @ref = PostRef, action = "Reply", summary = "Replies." }),
            // After a re-snapshot the same button is e9, and e5 is another "Post".
            Call("click", new { @ref = "e6" }),
            Call("confirm", new { @ref = PostRef, action = "Reply", summary = "Replies." }),
            Call("click", new { @ref = "e9" }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions[PostRef] = FakeBrowserAgentPage.PostButton(path: "main/form:1/button:1");
        page.Descriptions["e9"] = FakeBrowserAgentPage.PostButton(path: "main/form:1/button:1");
        page.Descriptions["e6"] = FakeBrowserAgentPage.PostButton(path: "main/form:2/button:1");

        await RunAsync(cap, new ScriptedTaskInteraction());

        // The same-named button elsewhere was refused; the approved one went through under its new ref.
        Assert.Equal(["e9"], page.Clicks);
    }

    [Fact]
    public async Task RetypingAFieldUnderANewRef_ReplacesItsValue()
    {
        var (cap, page, _, _) = Build(null,
            Call("type", new { @ref = TextRef, text = "draft" }),
            Call("type", new { @ref = "e4", text = "final" }),
            Call("confirm", new { @ref = PostRef, action = "Post", summary = "Posts." }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        page.Descriptions[TextRef] = FakeBrowserAgentPage.TextBox("Post text", path: "#compose");
        page.Descriptions["e4"] = FakeBrowserAgentPage.TextBox("Post text", path: "#compose");
        var interaction = new ScriptedTaskInteraction();

        await RunAsync(cap, interaction);

        Assert.Equal(["final"], Assert.Single(interaction.Requests).Fields.Select(f => f.Value));
    }

    [Fact]
    public async Task UndescribableElement_IsNotClicked()
    {
        var (cap, page, _, _) = Build(null,
            Call("click", new { @ref = "e1" }),
            Call("done", new { summary = "ok" }),
            ScriptedChatClient.Text("stop"));
        page.UndescribableRefs.Add("e1");

        var outcome = await RunAsync(cap, new ScriptedTaskInteraction());

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Empty(page.Clicks);
    }

    [Fact]
    public void InvalidConfirm_IsAnInputError()
    {
        var (input, error) = BrowserTaskInput.Create("go", ["*"], confirm: "sometimes");
        Assert.Null(input);
        Assert.Contains("confirm", error);

        Assert.Equal(ConfirmPolicy.Always, BrowserTaskInput.Create("go", ["*"]).Input!.Confirm);
        Assert.Equal(ConfirmPolicy.Never, BrowserTaskInput.Create("go", ["*"], confirm: "NEVER").Input!.Confirm);
    }
}
