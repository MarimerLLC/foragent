using Foragent.Browser;
using Foragent.Capabilities.Confirmation;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Foragent.Capabilities.Takeover;

/// <summary>
/// Hands the task's browser to a human for a step the planner can't or
/// shouldn't do — a login wall, captcha or 2FA (spec §5.7 item 2) — and waits
/// for them to finish it, within <see cref="ContextHoldOptions.HoldTimeout"/>
/// and the pod's <see cref="ContextHoldOptions.MaxHeldContexts"/>. The twin of
/// <see cref="ConfirmationGate"/>: the context's state is saved first, so a
/// timeout or a full pod suspends the task with a resumable <c>sessionRef</c>.
/// </summary>
/// <remarks>
/// The offer (a URL-mode elicitation pointing at the live view) and the live
/// view's own completion race: a human in task mode may open the link before
/// their client reports the answer, so whichever finishes first decides.
/// </remarks>
public sealed class TakeoverGate(
    ContextHoldGate holds,
    ISessionStateStore sessions,
    ITakeoverHost host,
    IOptions<ContextHoldOptions> options,
    ILogger<TakeoverGate> logger)
{
    private readonly TimeSpan _holdTimeout = options.Value.HoldTimeout;
    private readonly TimeSpan _keepAlive = options.Value.KeepAliveInterval > TimeSpan.Zero
        ? options.Value.KeepAliveInterval
        : TimeSpan.FromSeconds(15);

    public async Task<TakeoverDecision> RequestAsync(
        string tool,
        string reason,
        IBrowserAgentPage page,
        IBrowserSession session,
        ICallerContext caller,
        ITaskInteraction interaction,
        CancellationToken ct)
    {
        var pageUrl = page.CurrentUrl;

        // Nobody can be shown a link: say so at once, without a slot or a
        // saved state that would promise a retry that can't succeed.
        if (!interaction.CanTakeover)
        {
            Audit(tool, pageUrl, caller, TakeoverOutcome.Unavailable);
            return new TakeoverDecision(TakeoverOutcome.Unavailable);
        }

        using var lease = holds.TryAcquire();
        if (lease is null)
        {
            var refusedRef = await SaveStateAsync(session, caller, ct);
            Audit(tool, pageUrl, caller, TakeoverOutcome.HoldRefused);
            return new TakeoverDecision(TakeoverOutcome.HoldRefused, refusedRef);
        }

        // Saved before handing over: if nobody finishes, the task resumes from here.
        var sessionRef = await SaveStateAsync(session, caller, ct);
        var keepRef = false;
        try
        {
            await using var takeover = await host.OpenAsync(page, caller, reason, _holdTimeout, ct);
            if (takeover is null)
            {
                logger.LogWarning(
                    "Takeover requested but no live-view endpoint is configured; set Takeover:PublicBaseUrl to enable it");
                Audit(tool, pageUrl, caller, TakeoverOutcome.NotConfigured);
                return new TakeoverDecision(TakeoverOutcome.NotConfigured);
            }

            var outcome = await WaitAsync(
                new TakeoverRequest(tool, reason, pageUrl, takeover.Url, takeover.ElicitationId),
                takeover, interaction, ct);

            // Best effort, and never awaited: on a stateless server the
            // notification may have nowhere to go, and the planner shouldn't
            // wait on it.
            if (outcome == TakeoverOutcome.Completed)
                Observe(interaction.TakeoverCompletedAsync(takeover.ElicitationId, CancellationToken.None));

            Audit(tool, pageUrl, caller, outcome);
            keepRef = outcome == TakeoverOutcome.TimedOut;
            return new TakeoverDecision(outcome, keepRef ? sessionRef : null);
        }
        finally
        {
            if (!keepRef)
                sessions.Remove(caller.TenantId, sessionRef);
        }
    }

    private async Task<TakeoverOutcome> WaitAsync(
        TakeoverRequest request, ITakeoverSession takeover, ITaskInteraction interaction, CancellationToken ct)
    {
        using var timeout = new CancellationTokenSource(_holdTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        using var offerCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);

        var offer = interaction.OfferTakeoverAsync(request, offerCts.Token);
        var completion = takeover.Completion.WaitAsync(linked.Token);
        // The human may take minutes; keep the caller's open request (an MRTR
        // retry waiting for the result) from idling out meanwhile.
        using var keepAliveCts = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        var keepAlive = KeepAliveAsync(interaction, keepAliveCts.Token);
        try
        {
            var first = await Task.WhenAny(offer, completion);
            if (first == completion)
            {
                // The human finished before their client answered the offer.
                await offerCts.CancelAsync();
                Observe(offer);
                return Map(await completion);
            }

            return await offer switch
            {
                TakeoverOffer.Accepted => Map(await completion),
                TakeoverOffer.Declined => TakeoverOutcome.Declined,
                _ => TakeoverOutcome.Unavailable,
            };
        }
        // The hold timeout, or the host ending a takeover whose lifetime ran
        // out a moment before ours: either way nobody finished in time.
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Observe(offer);
            Observe(completion);
            return TakeoverOutcome.TimedOut;
        }
        finally
        {
            await keepAliveCts.CancelAsync();
            await keepAlive;
        }
    }

    private async Task KeepAliveAsync(ITaskInteraction interaction, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(_keepAlive);
            while (await timer.WaitForNextTickAsync(ct))
            {
                try
                {
                    await interaction.KeepAliveAsync("Waiting for the human to finish in the browser", ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Best effort.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static TakeoverOutcome Map(TakeoverEnd end) =>
        end == TakeoverEnd.Done ? TakeoverOutcome.Completed : TakeoverOutcome.Cancelled;

    // A task we stopped waiting for must not surface as an unobserved exception.
    private static void Observe(Task task) =>
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);

    private async Task<string> SaveStateAsync(IBrowserSession session, ICallerContext caller, CancellationToken ct) =>
        sessions.Save(caller.TenantId, await session.ExportStorageStateAsync(ct));

    // Tool, page host and outcome only — never the reason text, which the
    // planner wrote from page content, and never the view URL.
    private void Audit(string tool, Uri? pageUrl, ICallerContext caller, TakeoverOutcome outcome) =>
        logger.LogInformation(
            "Takeover for {CallerId}: tool={Tool} host={Host} outcome={Outcome}",
            caller.CallerId, tool, pageUrl?.Host is { Length: > 0 } h ? h : "(none)", outcome);
}
