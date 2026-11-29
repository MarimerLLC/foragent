using Foragent.Agent.Tests.BrowserTask;
using Foragent.Capabilities;
using Foragent.Capabilities.Takeover;
using Xunit;

namespace Foragent.Agent.Tests.Takeover;

/// <summary>
/// The takeover gate (spec §5.7 item 2): the same bounded hold as a
/// confirmation, plus the race between the human's answer to the offer and
/// the live view's own completion.
/// </summary>
public class TakeoverGateTests
{
    private static readonly FakeBrowserAgentPage Page = new() { CurrentUrl = new Uri("https://social.example/login") };

    private static FakeAgentBrowserSession Session(string state = """{"cookies":[]}""") =>
        new(new FakeBrowserAgentPage(), () => state);

    private static (TakeoverGate Gate, Capabilities.Confirmation.ContextHoldGate Holds,
        Capabilities.Confirmation.InMemorySessionStateStore Store) Create(
        FakeTakeoverHost host, TimeSpan? holdTimeout = null, int maxHeldContexts = 4)
    {
        var confirmation = TestConfirmation.Create(holdTimeout, maxHeldContexts);
        return (TestConfirmation.Takeover(confirmation, host, holdTimeout), confirmation.Holds, confirmation.Store);
    }

    private static Task<TakeoverDecision> RequestAsync(
        TakeoverGate gate, ITaskInteraction interaction, FakeAgentBrowserSession? session = null, CancellationToken ct = default) =>
        gate.RequestAsync("browser_task", "Solve the captcha", Page, session ?? Session(), TestCaller.Default, interaction, ct);

    [Fact]
    public async Task NoWayToShowALink_IsUnavailable_WithoutHoldingSavingOrOpening()
    {
        var host = new FakeTakeoverHost();
        var (gate, holds, store) = Create(host, maxHeldContexts: 0);
        var session = Session();

        var decision = await RequestAsync(gate, new ScriptedTaskInteraction { CanTakeover = false }, session);

        Assert.Equal(TakeoverOutcome.Unavailable, decision.Outcome);
        Assert.Null(decision.SessionRef);
        Assert.Equal(0, session.Exports);
        Assert.Equal(0, store.Count);
        Assert.Empty(host.Sessions);
        Assert.Equal(0, holds.Held);
    }

    [Fact]
    public async Task FullPod_IsHoldRefused_WithASessionRef_WithoutOffering()
    {
        var host = new FakeTakeoverHost();
        var (gate, _, store) = Create(host, maxHeldContexts: 0);
        var interaction = new ScriptedTaskInteraction();

        var decision = await RequestAsync(gate, interaction);

        Assert.Equal(TakeoverOutcome.HoldRefused, decision.Outcome);
        Assert.NotNull(store.Peek(TestCaller.Default.TenantId, decision.SessionRef!));
        Assert.Empty(interaction.TakeoverRequests);
        Assert.Empty(host.Sessions);
    }

    [Fact]
    public async Task AcceptThenDone_IsCompleted_AndTheSessionEnds()
    {
        var host = new FakeTakeoverHost { AutoComplete = null };
        var (gate, holds, store) = Create(host);
        var interaction = new ScriptedTaskInteraction { Offer = TakeoverOffer.Accepted };

        var pending = RequestAsync(gate, interaction);
        await WaitForSessionAsync(host);
        Assert.Equal(1, holds.Held);
        host.Sessions[0].Complete(TakeoverEnd.Done);
        var decision = await pending;

        Assert.Equal(TakeoverOutcome.Completed, decision.Outcome);
        Assert.Null(decision.SessionRef);
        Assert.True(host.Sessions[0].Disposed);
        Assert.Equal(0, holds.Held);
        Assert.Equal(0, store.Count);
        var request = Assert.Single(interaction.TakeoverRequests);
        Assert.Equal(host.Sessions[0].Url, request.ViewUrl);
        Assert.Equal("Solve the captcha", request.Reason);
        Assert.Equal("social.example", request.PageUrl!.Host);
        Assert.Equal([host.Sessions[0].ElicitationId], interaction.CompletedTakeovers);
        // The view URL is a capability: never in the request's ToString.
        Assert.DoesNotContain("token", request.ToString());
    }

    [Fact]
    public async Task CompletionBeforeTheOfferIsAnswered_IsCompleted_AndTheOfferIsCancelled()
    {
        var host = new FakeTakeoverHost { AutoComplete = TakeoverEnd.Done };
        var (gate, holds, _) = Create(host);
        var offerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interaction = new ScriptedTaskInteraction
        {
            OfferAnswer = async (_, ct) =>
            {
                try
                {
                    await Task.Delay(System.Threading.Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    offerCancelled.TrySetResult();
                    throw;
                }
                return TakeoverOffer.Accepted;
            },
        };

        var decision = await RequestAsync(gate, interaction);

        Assert.Equal(TakeoverOutcome.Completed, decision.Outcome);
        await offerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, holds.Held);
    }

    [Theory]
    [InlineData(TakeoverOffer.Declined, TakeoverOutcome.Declined)]
    [InlineData(TakeoverOffer.Unavailable, TakeoverOutcome.Unavailable)]
    public async Task OfferNotAccepted_EndsWithoutWaiting_AndTheSessionIsDisposed(TakeoverOffer offer, TakeoverOutcome expected)
    {
        var host = new FakeTakeoverHost { AutoComplete = null };
        var (gate, holds, store) = Create(host);

        var decision = await RequestAsync(gate, new ScriptedTaskInteraction { Offer = offer });

        Assert.Equal(expected, decision.Outcome);
        Assert.Null(decision.SessionRef);
        Assert.True(Assert.Single(host.Sessions).Disposed);
        Assert.Equal(0, holds.Held);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task HumanCancelsInTheView_IsCancelled()
    {
        var host = new FakeTakeoverHost { AutoComplete = TakeoverEnd.Cancelled };
        var (gate, _, _) = Create(host);
        var interaction = new ScriptedTaskInteraction();

        var decision = await RequestAsync(gate, interaction);

        Assert.Equal(TakeoverOutcome.Cancelled, decision.Outcome);
        Assert.Empty(interaction.CompletedTakeovers);
    }

    [Fact]
    public async Task Timeout_IsTimedOut_WithASessionRef_AndTheSlotIsReleased()
    {
        var host = new FakeTakeoverHost { AutoComplete = null };
        var (gate, holds, store) = Create(host, holdTimeout: TimeSpan.FromMilliseconds(100));
        var session = Session("""{"cookies":[{"name":"sid"}]}""");

        var decision = await RequestAsync(gate, new ScriptedTaskInteraction { Offer = TakeoverOffer.Accepted }, session);

        Assert.Equal(TakeoverOutcome.TimedOut, decision.Outcome);
        Assert.Equal("""{"cookies":[{"name":"sid"}]}""", store.Peek(TestCaller.Default.TenantId, decision.SessionRef!));
        Assert.True(Assert.Single(host.Sessions).Disposed);
        Assert.Equal(0, holds.Held);
    }

    [Fact]
    public async Task HostNotConfigured_IsNotConfigured_AndTheSlotIsReleased()
    {
        var host = new FakeTakeoverHost { Configured = false };
        var (gate, holds, store) = Create(host);
        var interaction = new ScriptedTaskInteraction();

        var decision = await RequestAsync(gate, interaction);

        Assert.Equal(TakeoverOutcome.NotConfigured, decision.Outcome);
        Assert.Empty(interaction.TakeoverRequests);
        Assert.Equal(0, holds.Held);
        Assert.Equal(0, store.Count);
    }

    [Fact]
    public async Task CallerCancellation_Rethrows_ReleasesTheSlot_AndDropsTheSavedState()
    {
        var host = new FakeTakeoverHost { AutoComplete = null };
        var (gate, holds, store) = Create(host);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            RequestAsync(gate, new ScriptedTaskInteraction { Offer = TakeoverOffer.Accepted }, ct: cts.Token));

        Assert.Equal(0, holds.Held);
        Assert.Equal(0, store.Count);
        Assert.True(Assert.Single(host.Sessions).Disposed);
    }

    private static async Task WaitForSessionAsync(FakeTakeoverHost host)
    {
        for (var i = 0; i < 200 && host.Sessions.Count == 0; i++)
            await Task.Delay(10);
        Assert.NotEmpty(host.Sessions);
    }
}
