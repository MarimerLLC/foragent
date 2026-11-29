namespace Foragent.Capabilities.Takeover;

/// <summary>
/// What Foragent asks the human when it needs them to take over its browser
/// (spec §5.7 item 2): a login wall, captcha or 2FA step the planner can't or
/// shouldn't do. The human opens <see cref="ViewUrl"/>, a live view of the
/// task's own browser, and finishes the step there, so a password or code
/// never passes through the caller, a model or a tool argument.
/// </summary>
/// <param name="Tool">The tool asking (<c>browser_task</c>).</param>
/// <param name="Reason">The planner's one-line reason, shown to the human.</param>
/// <param name="PageUrl">The page the takeover starts on.</param>
/// <param name="ViewUrl">
/// The live-view link. A capability: whoever opens it first controls the
/// browser. It goes only into a URL-mode elicitation's <c>url</c>, never into
/// a message, a tool result or a log.
/// </param>
/// <param name="ElicitationId">Identifies the takeover in the elicitation and its completion notification.</param>
public sealed record TakeoverRequest(string Tool, string Reason, Uri? PageUrl, Uri ViewUrl, string ElicitationId)
{
    // The view URL is a capability: never print it.
    public override string ToString() => $"TakeoverRequest(Tool={Tool}, Host={PageUrl?.Host ?? "(none)"})";
}

/// <summary>The human's answer to the takeover offer: consent to open the link, or not.</summary>
public enum TakeoverOffer
{
    /// <summary>The human agreed to open the live view.</summary>
    Accepted,

    /// <summary>The human declined or cancelled the offer.</summary>
    Declined,

    /// <summary>The caller has no way to show the human a link (no URL-mode elicitation).</summary>
    Unavailable,
}

/// <summary>How the live view itself ended.</summary>
public enum TakeoverEnd
{
    /// <summary>The human pressed "Done": the step is finished.</summary>
    Done,

    /// <summary>The human pressed "I can't do this".</summary>
    Cancelled,
}

/// <summary>How a takeover ended, as the capability sees it.</summary>
public enum TakeoverOutcome
{
    /// <summary>The human finished the step; the planner continues.</summary>
    Completed,

    /// <summary>The human opened the view but said they can't do it.</summary>
    Cancelled,

    /// <summary>The human declined the offer.</summary>
    Declined,

    /// <summary>Takeover isn't possible: the call has no way to show the human a link.</summary>
    Unavailable,

    /// <summary>Takeover isn't possible: this server has no public URL for the live view.</summary>
    NotConfigured,

    /// <summary>Nobody finished within the hold timeout.</summary>
    TimedOut,

    /// <summary>The pod already holds its maximum of waiting contexts.</summary>
    HoldRefused,
}

/// <summary>
/// The outcome of <see cref="TakeoverGate.RequestAsync"/>, with the
/// <c>sessionRef</c> to resume from when the task was suspended.
/// </summary>
public sealed record TakeoverDecision(TakeoverOutcome Outcome, string? SessionRef = null)
{
    public bool IsCompleted => Outcome == TakeoverOutcome.Completed;
}
