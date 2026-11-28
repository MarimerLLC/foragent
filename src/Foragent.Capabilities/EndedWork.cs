using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Takeover;

namespace Foragent.Capabilities;

/// <summary>
/// The status and caller-facing summary for work a human step stopped:
/// <c>rejected</c> (declined, or nobody could be asked) or <c>suspended</c>
/// (nobody answered in time, or the pod was full; resumable with the
/// sessionRef). Shared by the confirmation and takeover gates' callers.
/// </summary>
internal static class EndedWork
{
    /// <summary>A confirmation of <paramref name="action"/> that wasn't approved.</summary>
    public static (string Status, string Summary) Confirmation(ConfirmationOutcome outcome, string action) => outcome switch
    {
        ConfirmationOutcome.Rejected => ("rejected",
            $"The human rejected \"{action}\", so it was not done. Don't retry it without asking them."),
        ConfirmationOutcome.Unavailable => ("rejected",
            $"\"{action}\" needs a human to confirm it, and this call has no way to ask, so it was not done. "
            + "Run the tool as an MCP task, or call it from a client that supports elicitation."),
        ConfirmationOutcome.TimedOut => ("suspended",
            $"Nobody confirmed \"{action}\" in time, so it was not done. " + ResumeHint),
        ConfirmationOutcome.HoldRefused => ("suspended",
            $"\"{action}\" needs confirmation, but Foragent is already holding its maximum of waiting browser sessions, "
            + "so it was not done. " + RetryLaterHint),
        _ => ("failed", $"\"{action}\" was not done."),
    };

    /// <summary>A takeover that didn't complete.</summary>
    public static (string Status, string Summary) Takeover(TakeoverOutcome outcome) => outcome switch
    {
        TakeoverOutcome.Declined => ("rejected",
            "The task needed a human to take over the browser (a login, captcha or 2FA step), and they declined, "
            + "so it stopped there."),
        TakeoverOutcome.Cancelled => ("rejected",
            "A human took over the browser but couldn't finish the step (a login, captcha or 2FA), "
            + "so the task stopped there."),
        TakeoverOutcome.Unavailable => ("rejected",
            "The task needs a human to take over the browser for a login, captcha or 2FA step, and this call has no "
            + "way to show them a link, so it stopped there. Call the tool from a client that supports URL-mode "
            + "elicitation (as an MCP task, or a plain call with MRTR)."),
        TakeoverOutcome.NotConfigured => ("rejected",
            "The task needs a human to take over the browser for a login, captcha or 2FA step, but this Foragent "
            + "server has no public URL for its live view (Takeover:PublicBaseUrl is not set), so it stopped there. "
            + "Ask the operator to configure it."),
        TakeoverOutcome.TimedOut => ("suspended",
            "Nobody finished the takeover (a login, captcha or 2FA step) in time. " + ResumeHint),
        TakeoverOutcome.HoldRefused => ("suspended",
            "The task needs a human to take over the browser, but Foragent is already holding its maximum of waiting "
            + "browser sessions. " + RetryLaterHint),
        _ => ("failed", "The takeover did not finish."),
    };

    private const string ResumeHint =
        "The browser state was saved: call the tool again with the same arguments plus this sessionRef to resume.";

    private const string RetryLaterHint =
        "The browser state was saved: retry later with this sessionRef to resume.";
}
