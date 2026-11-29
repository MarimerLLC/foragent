using Foragent.Browser;

namespace Foragent.Capabilities.Takeover;

/// <summary>
/// Serves live views of agent pages to the human taking over (spec §5.7
/// item 2). The MCP host implements it with a web endpoint; the default
/// <see cref="NullTakeoverHost"/> has none, so takeover is unavailable.
/// </summary>
public interface ITakeoverHost
{
    /// <summary>
    /// Registers a takeover of <paramref name="page"/> for
    /// <paramref name="caller"/> and returns its session, whose
    /// <see cref="ITakeoverSession.Url"/> is valid for at most
    /// <paramref name="lifetime"/>. Returns null when takeover isn't configured
    /// (no public URL to serve it on).
    /// </summary>
    Task<ITakeoverSession?> OpenAsync(
        IBrowserAgentPage page,
        ICallerContext caller,
        string reason,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// One registered takeover. Disposing it ends the takeover: the live view
/// closes and the URL stops working.
/// </summary>
public interface ITakeoverSession : IAsyncDisposable
{
    /// <summary>The live-view link. A capability: never log it or return it in a result.</summary>
    Uri Url { get; }

    /// <summary>The elicitation id for this takeover.</summary>
    string ElicitationId { get; }

    /// <summary>Completes when the human presses "Done" or "I can't do this" in the view.</summary>
    Task<TakeoverEnd> Completion { get; }
}

/// <summary>The default host: no live-view endpoint, so every takeover is unavailable.</summary>
public sealed class NullTakeoverHost : ITakeoverHost
{
    public Task<ITakeoverSession?> OpenAsync(
        IBrowserAgentPage page,
        ICallerContext caller,
        string reason,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<ITakeoverSession?>(null);
}
