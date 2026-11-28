namespace Foragent.Capabilities.Confirmation;

/// <summary>
/// What Foragent asks the human to approve before a consequential step
/// (spec §5.7 item 3): the concrete payload, not a paraphrase. Built by the
/// capability; masked values are already replaced with
/// <see cref="ConfirmationField.MaskedValue"/>, so a secret never reaches the
/// interaction.
/// </summary>
/// <param name="Tool">The tool asking (<c>browser_task</c>, <c>execute_form_batch</c>).</param>
/// <param name="Action">Short label of the step, e.g. "Click 'Post'" or "Submit form".</param>
/// <param name="Summary">One-sentence description of what will happen.</param>
/// <param name="TargetUrl">The page the step acts on.</param>
/// <param name="Fields">The values that will be sent, in page order.</param>
/// <param name="RowCount">For a batch, the number of rows that will be submitted.</param>
public sealed record ConfirmationRequest(
    string Tool,
    string Action,
    string Summary,
    Uri? TargetUrl,
    IReadOnlyList<ConfirmationField> Fields,
    int? RowCount = null);

/// <summary>One value in a <see cref="ConfirmationRequest"/>.</summary>
public sealed record ConfirmationField(string Label, string Value, bool Masked)
{
    /// <summary>What a masked value shows as.</summary>
    public const string MaskedValue = "••••";

    /// <summary>A field whose value is shown; when <paramref name="mask"/> is true the value is replaced.</summary>
    public static ConfirmationField Create(string label, string value, bool mask) =>
        mask ? new(label, MaskedValue, true) : new(label, value, false);
}

/// <summary>How a confirmation ended.</summary>
public enum ConfirmationOutcome
{
    /// <summary>The human approved; the step may run.</summary>
    Approved,

    /// <summary>The human declined or cancelled.</summary>
    Rejected,

    /// <summary>The caller has no way to ask a human (no elicitation, not a task).</summary>
    Unavailable,

    /// <summary>Nobody answered within the hold timeout.</summary>
    TimedOut,

    /// <summary>The pod already holds its maximum of waiting contexts.</summary>
    HoldRefused,
}

/// <summary>
/// The outcome of <see cref="ConfirmationGate.ConfirmAsync"/>, with the
/// <c>sessionRef</c> to resume from when the step was suspended.
/// </summary>
public sealed record ConfirmationDecision(ConfirmationOutcome Outcome, string? SessionRef = null)
{
    public bool IsApproved => Outcome == ConfirmationOutcome.Approved;

    public static ConfirmationDecision Approved { get; } = new(ConfirmationOutcome.Approved);
}

/// <summary>
/// The caller's confirmation policy (<c>confirm</c> argument). Only callers
/// whose key allows it may skip confirmation; the transport downgrades
/// <see cref="Never"/> to <see cref="Always"/> otherwise.
/// </summary>
public enum ConfirmPolicy
{
    Always,
    Never,
}

public static class ConfirmPolicyParser
{
    /// <summary>
    /// Parses the <c>confirm</c> argument: <c>"always"</c>, <c>"never"</c> or
    /// null/empty (meaning <see cref="ConfirmPolicy.Always"/>). Anything else is
    /// an input error.
    /// </summary>
    public static (ConfirmPolicy? Policy, string? Error) Parse(string? value) =>
        (value?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "always" => (ConfirmPolicy.Always, null),
            "never" => (ConfirmPolicy.Never, null),
            _ => (null, $"Unknown 'confirm' '{value}'. Valid values: 'always' (default), 'never'."),
        };
}
