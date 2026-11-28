using Foragent.Browser;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Foragent.Capabilities.Confirmation;

/// <summary>
/// Asks the human before a consequential step, holding the browser context
/// open while they answer, within <see cref="ContextHoldOptions.HoldTimeout"/>
/// and the pod's <see cref="ContextHoldOptions.MaxHeldContexts"/> (spec §3.5,
/// §5.7 item 3). The context's storage state is saved first, so a timeout or
/// a full pod suspends the task with a resumable <c>sessionRef</c> instead of
/// losing its progress. Shared by every consequential capability.
/// </summary>
public sealed class ConfirmationGate(
    ContextHoldGate holds,
    ISessionStateStore sessions,
    IOptions<ContextHoldOptions> options,
    ILogger<ConfirmationGate> logger)
{
    private readonly TimeSpan _holdTimeout = options.Value.HoldTimeout;

    public async Task<ConfirmationDecision> ConfirmAsync(
        ConfirmPolicy policy,
        ConfirmationRequest request,
        IBrowserSession session,
        ICallerContext caller,
        ITaskInteraction interaction,
        CancellationToken ct)
    {
        if (policy == ConfirmPolicy.Never)
        {
            Audit(request, caller, "skipped by policy");
            return ConfirmationDecision.Approved;
        }

        // Nobody can be asked: say so at once. Holding a slot or saving a
        // resumable state would only promise a retry that can't succeed.
        if (!interaction.CanConfirm)
        {
            Audit(request, caller, nameof(ConfirmationOutcome.Unavailable));
            return new ConfirmationDecision(ConfirmationOutcome.Unavailable);
        }

        using var lease = holds.TryAcquire();
        if (lease is null)
        {
            var refusedRef = await SaveStateAsync(session, caller, ct);
            Audit(request, caller, nameof(ConfirmationOutcome.HoldRefused));
            return new ConfirmationDecision(ConfirmationOutcome.HoldRefused, refusedRef);
        }

        // Saved before asking: if nobody answers, the task resumes from here.
        var sessionRef = await SaveStateAsync(session, caller, ct);

        using var timeout = new CancellationTokenSource(_holdTimeout);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        ConfirmationOutcome outcome;
        try
        {
            outcome = await interaction.ConfirmAsync(request, linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            outcome = ConfirmationOutcome.TimedOut;
        }
        catch
        {
            sessions.Remove(caller.TenantId, sessionRef);
            throw;
        }

        Audit(request, caller, outcome.ToString());
        if (outcome is ConfirmationOutcome.TimedOut or ConfirmationOutcome.HoldRefused)
            return new ConfirmationDecision(outcome, sessionRef);

        sessions.Remove(caller.TenantId, sessionRef);
        return new ConfirmationDecision(outcome);
    }

    private async Task<string> SaveStateAsync(IBrowserSession session, ICallerContext caller, CancellationToken ct) =>
        sessions.Save(caller.TenantId, await session.ExportStorageStateAsync(ct));

    // Tool, action, target host and outcome only — never the summary or the
    // field values, which carry caller data (spec §7.4).
    private void Audit(ConfirmationRequest request, ICallerContext caller, string outcome) =>
        logger.LogInformation(
            "Confirmation for {CallerId}: tool={Tool} action={Action} host={Host} outcome={Outcome}",
            caller.CallerId, request.Tool, request.Action, request.TargetUrl?.Host ?? "(none)", outcome);
}
