using Foragent.Agent.Tests.BrowserTask;
using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Capabilities.BrowserTask;
using Foragent.Capabilities.Confirmation;
using Microsoft.Extensions.Options;
using Xunit;

namespace Foragent.Agent.Tests.Confirmation;

/// <summary>
/// The bounded context hold (spec §3.5): timeout, the per-pod cap, state
/// saved before asking, and the slot always released.
/// </summary>
public class ConfirmationGateTests
{
    private static readonly ConfirmationRequest Request = new(
        "browser_task", "Click 'Post'", "Posts.", new Uri("https://social.example/compose"), []);

    private static FakeAgentBrowserSession Session(string state = """{"cookies":[]}""") =>
        new(new FakeBrowserAgentPage(), () => state);

    [Fact]
    public async Task Timeout_IsTimedOut_WithASessionRef_AndTheStateWasExported()
    {
        var (gate, holds, store) = TestConfirmation.Create(holdTimeout: TimeSpan.FromMilliseconds(50));
        var session = Session("""{"cookies":[{"name":"sid"}]}""");
        var interaction = new ScriptedTaskInteraction { Answer = ScriptedTaskInteraction.NeverAnswer };

        var decision = await gate.ConfirmAsync(ConfirmPolicy.Always, Request, session, TestCaller.Default, interaction, default);

        Assert.Equal(ConfirmationOutcome.TimedOut, decision.Outcome);
        Assert.Equal(1, session.Exports);
        Assert.Equal("""{"cookies":[{"name":"sid"}]}""", store.Peek(TestCaller.Default.TenantId, decision.SessionRef!));
        Assert.Equal(0, holds.Held);
    }

    [Fact]
    public async Task FullPod_RefusesTheHold_WithASessionRef_WithoutAsking()
    {
        var (gate, holds, store) = TestConfirmation.Create(maxHeldContexts: 1);
        var release = new TaskCompletionSource<ConfirmationOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ScriptedTaskInteraction { Answer = (_, _) => release.Task };
        var firstCall = gate.ConfirmAsync(ConfirmPolicy.Always, Request, Session(), TestCaller.Default, first, default);
        Assert.Equal(1, holds.Held);

        var second = new ScriptedTaskInteraction();
        var refused = await gate.ConfirmAsync(ConfirmPolicy.Always, Request, Session(), TestCaller.Default, second, default);

        Assert.Equal(ConfirmationOutcome.HoldRefused, refused.Outcome);
        Assert.NotNull(store.Peek(TestCaller.Default.TenantId, refused.SessionRef!));
        Assert.Empty(second.Requests);

        release.SetResult(ConfirmationOutcome.Approved);
        Assert.True((await firstCall).IsApproved);
        Assert.Equal(0, holds.Held);
    }

    [Fact]
    public async Task SlotIsReleased_WhenTheInteractionThrows()
    {
        var (gate, holds, _) = TestConfirmation.Create(maxHeldContexts: 1);
        var interaction = new ScriptedTaskInteraction { Answer = (_, _) => throw new InvalidOperationException("boom") };

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.ConfirmAsync(ConfirmPolicy.Always, Request, Session(), TestCaller.Default, interaction, default));

        Assert.Equal(0, holds.Held);
    }

    [Fact]
    public async Task CallerCancellation_Rethrows_AndReleases()
    {
        var (gate, holds, _) = TestConfirmation.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        var interaction = new ScriptedTaskInteraction { Answer = ScriptedTaskInteraction.NeverAnswer };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gate.ConfirmAsync(ConfirmPolicy.Always, Request, Session(), TestCaller.Default, interaction, cts.Token));

        Assert.Equal(0, holds.Held);
    }

    [Theory]
    [InlineData(ConfirmationOutcome.Approved)]
    [InlineData(ConfirmationOutcome.Rejected)]
    [InlineData(ConfirmationOutcome.Unavailable)]
    public async Task AnsweredOutcomes_CarryNoSessionRef(ConfirmationOutcome outcome)
    {
        var (gate, holds, _) = TestConfirmation.Create();

        var decision = await gate.ConfirmAsync(
            ConfirmPolicy.Always, Request, Session(), TestCaller.Default, new ScriptedTaskInteraction(outcome), default);

        Assert.Equal(outcome, decision.Outcome);
        Assert.Null(decision.SessionRef);
        Assert.Equal(0, holds.Held);
    }

    [Fact]
    public async Task NobodyToAsk_IsUnavailable_WithoutHoldingOrSaving()
    {
        // A full pod would otherwise answer HoldRefused: a "retry later" that can't succeed.
        var (gate, _, store) = TestConfirmation.Create(maxHeldContexts: 0);
        var session = Session();

        var decision = await gate.ConfirmAsync(
            ConfirmPolicy.Always, Request, session, TestCaller.Default, NullTaskInteraction.Instance, default);

        Assert.Equal(ConfirmationOutcome.Unavailable, decision.Outcome);
        Assert.Null(decision.SessionRef);
        Assert.Equal(0, session.Exports);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public void SessionStateStore_IsBounded_PerTenantAndPerPod_AndRefsAreSingleUse()
    {
        var clock = new ManualTimeProvider();
        var store = new InMemorySessionStateStore(Options.Create(new ContextHoldOptions
        {
            MaxSessionStatesPerTenant = 2,
            MaxSessionStates = 3,
        }), clock);

        string Save(string tenant)
        {
            clock.Now += TimeSpan.FromSeconds(1);
            return store.Save(tenant, "{}");
        }

        var a1 = Save("a");
        var a2 = Save("a");
        var a3 = Save("a");
        Assert.Null(store.Peek("a", a1)); // the tenant's oldest was evicted
        Assert.NotNull(store.Peek("a", a2));

        var b1 = Save("b");
        var c1 = Save("c");
        Assert.Equal(3, store.Count);
        Assert.Null(store.Peek("a", a2)); // the pod's oldest was evicted
        Assert.NotNull(store.Peek("a", a3));
        Assert.NotNull(store.Peek("b", b1));

        Assert.Equal("{}", store.TryTake("c", c1));
        Assert.Null(store.TryTake("c", c1));
    }

    [Fact]
    public async Task PolicyNever_IsApproved_WithoutAskingOrHolding()
    {
        var (gate, _, _) = TestConfirmation.Create(maxHeldContexts: 0);
        var session = Session();
        var interaction = new ScriptedTaskInteraction(ConfirmationOutcome.Rejected);

        var decision = await gate.ConfirmAsync(ConfirmPolicy.Never, Request, session, TestCaller.Default, interaction, default);

        Assert.True(decision.IsApproved);
        Assert.Empty(interaction.Requests);
        Assert.Equal(0, session.Exports);
    }

    [Fact]
    public void SessionStateStore_RefsAreTenantScoped_AndExpire()
    {
        var clock = new ManualTimeProvider();
        var store = new InMemorySessionStateStore(
            Options.Create(new ContextHoldOptions { SessionStateLifetime = TimeSpan.FromMinutes(10) }), clock);

        var sessionRef = store.Save("tenant-a", "{\"a\":1}");

        Assert.Matches("^[A-Za-z0-9_-]{22}$", sessionRef);
        Assert.Equal("{\"a\":1}", store.Peek("tenant-a", sessionRef));
        Assert.Null(store.Peek("tenant-b", sessionRef));
        store.Remove("tenant-b", sessionRef);
        Assert.NotNull(store.Peek("tenant-a", sessionRef));

        clock.Now += TimeSpan.FromMinutes(11);
        Assert.Null(store.Peek("tenant-a", sessionRef));
    }

    [Fact]
    public void ConsequentialClassifier_Backstop()
    {
        ElementDescription Button(string name, string? type = "button", string? method = null) =>
            new("button", "button", name, type, method);

        Assert.True(ConsequentialClassifier.IsConsequential(Button("Send message")));
        Assert.True(ConsequentialClassifier.IsConsequential(Button("Reply")));
        Assert.True(ConsequentialClassifier.IsConsequential(Button("Next", "submit", "post")));
        Assert.False(ConsequentialClassifier.IsConsequential(Button("Next", "submit", "get")));
        // A formmethod=post override arrives as FormMethod "post" from DescribeRefAsync.
        Assert.True(ConsequentialClassifier.IsConsequential(Button("Save", "submit", "post")));
        Assert.False(ConsequentialClassifier.IsConsequential(Button("Search")));
        Assert.False(ConsequentialClassifier.IsConsequential(Button("Repository")));
        Assert.True(ConsequentialClassifier.IsProhibited(Button("Proceed to checkout")));
        Assert.False(ConsequentialClassifier.IsProhibited(Button("Payment history")));
    }
}
