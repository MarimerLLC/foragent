using Foragent.Capabilities.Confirmation;

namespace Foragent.Capabilities;

/// <summary>
/// The capability's channel back to whoever invoked it, kept free of any
/// transport types so capabilities stay testable and transport-neutral
/// (spec §5.1). The MCP host adapts this to progress notifications and to
/// elicitation; step 12 adds takeover (spec §5.7).
/// </summary>
public interface ITaskInteraction
{
    /// <summary>
    /// Reports progress on a long-running capability. <paramref name="progress"/>
    /// and <paramref name="total"/> are optional counters (e.g. row 3 of 10).
    /// Implementations must not throw for a caller that isn't listening.
    /// </summary>
    Task ReportProgressAsync(
        string message,
        double? progress = null,
        double? total = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Asks the human to approve <paramref name="request"/> (spec §5.7 item 3).
    /// Returns <see cref="ConfirmationOutcome.Unavailable"/> when the caller has
    /// no way to ask; never throws for that. Cancellation (including the hold
    /// timeout, which <see cref="ConfirmationGate"/> applies) surfaces as
    /// <see cref="OperationCanceledException"/>. Call through
    /// <see cref="ConfirmationGate"/>, which holds the context and saves its
    /// state first.
    /// </summary>
    Task<ConfirmationOutcome> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// False when this interaction has no way to ask a human at all, so
    /// <see cref="ConfirmAsync"/> would only answer
    /// <see cref="ConfirmationOutcome.Unavailable"/>. The gate checks it first,
    /// so such a call takes no hold slot and saves no state.
    /// </summary>
    bool CanConfirm { get; }
}

/// <summary>
/// An <see cref="ITaskInteraction"/> that discards progress and cannot ask a
/// human (every confirmation is <see cref="ConfirmationOutcome.Unavailable"/>).
/// For tests and internal callers.
/// </summary>
public sealed class NullTaskInteraction : ITaskInteraction
{
    public static NullTaskInteraction Instance { get; } = new();

    public Task ReportProgressAsync(
        string message,
        double? progress = null,
        double? total = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task<ConfirmationOutcome> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(ConfirmationOutcome.Unavailable);

    public bool CanConfirm => false;
}
