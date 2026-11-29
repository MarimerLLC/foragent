namespace Foragent.Browser;

/// <summary>
/// A live view of one agent page (spec §5.7 item 2, §6.6): a stream of JPEG
/// frames out, mouse and keyboard input in. Opened by
/// <see cref="IBrowserAgentPage.OpenLiveViewAsync"/> when a human takes over
/// the task's own browser for a login wall, captcha or 2FA step. Disposing it
/// stops the frames.
/// </summary>
/// <remarks>
/// Input drives the same page the planner uses, so navigation the human
/// starts still goes through the context's allowlist route handler: an
/// off-list link is aborted exactly as a planner navigation would be.
/// Implementations never log input content (typed text, keys or positions
/// can spell a password).
/// </remarks>
public interface ILiveView : IAsyncDisposable
{
    /// <summary>A mouse event at a position in the frame's CSS pixels.</summary>
    Task MouseAsync(LiveMouseEvent mouse, CancellationToken cancellationToken = default);

    /// <summary>Scrolls by <paramref name="deltaX"/>/<paramref name="deltaY"/> CSS pixels.</summary>
    Task WheelAsync(double deltaX, double deltaY, CancellationToken cancellationToken = default);

    /// <summary>A key event with a Playwright key name (<c>Enter</c>, <c>Backspace</c>, <c>a</c>…).</summary>
    Task KeyAsync(LiveKeyEvent key, CancellationToken cancellationToken = default);

    /// <summary>Inserts text into the focused element, as a paste would.</summary>
    Task InsertTextAsync(string text, CancellationToken cancellationToken = default);
}

/// <summary>One screencast frame.</summary>
/// <param name="Jpeg">The JPEG image bytes.</param>
/// <param name="Width">The page's viewport width in CSS pixels; input coordinates use this space.</param>
/// <param name="Height">The page's viewport height in CSS pixels.</param>
public sealed record LiveViewFrame(ReadOnlyMemory<byte> Jpeg, int Width, int Height)
{
    // A record's generated ToString would print the bytes' type, harmlessly,
    // but keep it explicit: frames show page content.
    public override string ToString() => $"LiveViewFrame({Width}x{Height}, {Jpeg.Length} bytes)";
}

/// <summary>What a <see cref="LiveMouseEvent"/> does.</summary>
public enum LiveMouseAction
{
    Move,
    Down,
    Up,
    Click,
}

/// <summary>
/// A mouse event for <see cref="ILiveView.MouseAsync"/>. <paramref name="X"/>
/// and <paramref name="Y"/> are in the frame's CSS pixels;
/// <paramref name="Button"/> is <c>left</c>, <c>right</c> or <c>middle</c>.
/// </summary>
public sealed record LiveMouseEvent(LiveMouseAction Action, double X, double Y, string Button = "left", int ClickCount = 1);

/// <summary>What a <see cref="LiveKeyEvent"/> does.</summary>
public enum LiveKeyAction
{
    Down,
    Up,
    Press,
}

/// <summary>A key event for <see cref="ILiveView.KeyAsync"/>; <paramref name="Key"/> is a Playwright key name.</summary>
public sealed record LiveKeyEvent(LiveKeyAction Action, string Key)
{
    // Keys can spell a password: never print them.
    public override string ToString() => $"LiveKeyEvent({Action})";
}
