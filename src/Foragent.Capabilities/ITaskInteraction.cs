using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Takeover;

namespace Foragent.Capabilities;

/// <summary>
/// The capability's channel back to whoever invoked it, kept free of any
/// transport types so capabilities stay testable and transport-neutral
/// (spec §5.1). The MCP host adapts this to progress notifications, to
/// form-mode elicitation for confirmation and to URL-mode elicitation for a
/// browser takeover (spec §5.7).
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

    /// <summary>
    /// True when this interaction can show the human a link to take over the
    /// browser (spec §5.7 item 2): the call can ask, and the client supports
    /// URL-mode elicitation. <see cref="TakeoverGate"/> checks it first.
    /// </summary>
    bool CanTakeover => false;

    /// <summary>
    /// Offers the human the takeover link in <paramref name="request"/>. The
    /// answer is consent to open it, not the end of the takeover, which the
    /// live view reports. Returns <see cref="TakeoverOffer.Unavailable"/> when
    /// the link can't be shown; never throws for that. Call through
    /// <see cref="TakeoverGate"/>.
    /// </summary>
    Task<TakeoverOffer> OfferTakeoverAsync(TakeoverRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(TakeoverOffer.Unavailable);

    /// <summary>
    /// Tells the client that the takeover <paramref name="elicitationId"/>
    /// finished out of band, where the transport has a way to (MCP's
    /// <c>notifications/elicitation/complete</c>). Best effort; never throws.
    /// The gate doesn't wait for it.
    /// </summary>
    Task TakeoverCompletedAsync(string elicitationId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>
    /// Sends something on the caller's open request while a human takes a
    /// long time (a takeover), so an HTTP client or proxy timeout doesn't
    /// end it. Called periodically by <see cref="TakeoverGate"/>. A no-op
    /// where nothing is waiting on a request (task mode polls). Best effort;
    /// never throws.
    /// </summary>
    Task KeepAliveAsync(string message, CancellationToken cancellationToken = default) => Task.CompletedTask;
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
