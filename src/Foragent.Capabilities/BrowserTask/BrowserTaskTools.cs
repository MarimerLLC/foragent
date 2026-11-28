using System.ComponentModel;
using Foragent.Browser;
using Foragent.Capabilities.Confirmation;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Foragent.Capabilities.BrowserTask;

/// <summary>
/// The tool surface exposed to the planner LLM for a single browser_task
/// run. Methods are wrapped into <see cref="AIFunction"/> instances via
/// <see cref="AIFunctionFactory.Create(Delegate, AIFunctionFactoryOptions)"/>.
/// The <see cref="FunctionInvokingChatClient"/> that wraps Foragent's
/// <see cref="IChatClient"/> (see <c>AddRockBotTieredChatClients</c>)
/// invokes these between model turns; no separate planner loop is needed.
/// Instances are per-task — they close over one <see cref="IBrowserAgentPage"/>
/// and one <see cref="BrowserTaskState"/>.
/// </summary>
/// <remarks>
/// <c>confirm</c> asks the human before a consequential click (spec §5.7
/// item 3). <c>click</c> enforces it as a backstop: a click the
/// <see cref="ConsequentialClassifier"/> flags needs a matching one-shot
/// approval, and a prohibited one (§7.3) is refused even when approved.
/// </remarks>
internal sealed class BrowserTaskTools
{
    public const string ToolName = "browser_task";

    private readonly IBrowserAgentPage _page;
    private readonly BrowserTaskState _state;
    private readonly HostAllowlist _allowlist;
    private readonly ITaskInteraction _interaction;
    private readonly BrowserTaskConfirmation _confirmation;
    private readonly ILogger _logger;

    public BrowserTaskTools(
        IBrowserAgentPage page,
        BrowserTaskState state,
        HostAllowlist allowlist,
        ITaskInteraction interaction,
        BrowserTaskConfirmation confirmation,
        ILogger logger)
    {
        _page = page;
        _state = state;
        _allowlist = allowlist;
        _interaction = interaction;
        _confirmation = confirmation;
        _logger = logger;
    }

    /// <summary>
    /// Reports one planner step to the caller. The message names the action
    /// and its target (URL host, element ref) but never typed text, which may
    /// be sensitive.
    /// </summary>
    private Task ReportStepAsync(string action) =>
        _interaction.ReportProgressAsync(
            $"Step {_state.Steps}: {action}",
            _state.Steps,
            _state.MaxSteps == int.MaxValue ? null : _state.MaxSteps);

    public AIFunction[] BuildFunctions() =>
    [
        AIFunctionFactory.Create(
            Snapshot,
            name: "snapshot",
            description: "Capture a ref-annotated accessibility snapshot of the current page. Returns a YAML-ish aria tree where each interactive element carries [ref=eN]; pass those refs to click/type/wait_for. Re-snapshot after every click/type/navigate — refs from a previous snapshot are invalid once the page mutates."),
        AIFunctionFactory.Create(
            Navigate,
            name: "navigate",
            description: "Navigate the current page to an absolute URL. The URL's host must be on the task's allowlist; off-list navigation is rejected before the request is issued."),
        AIFunctionFactory.Create(
            Click,
            name: "click",
            description: "Click an element by ref (e.g. 'e12'). Refs come from the most recent snapshot. A click that posts, sends, submits, deletes or publishes is refused unless confirm(ref, ...) approved it first."),
        AIFunctionFactory.Create(
            Type,
            name: "type",
            description: "Fill an input/textarea/contenteditable identified by ref. Pass the target value; prior contents are replaced."),
        AIFunctionFactory.Create(
            WaitFor,
            name: "wait_for",
            description: "Wait until the element identified by ref is visible. Use after an action that triggers navigation or async UI update."),
        AIFunctionFactory.Create(
            Confirm,
            name: "confirm",
            description: "Call before clicking anything that posts, sends, submits, deletes or publishes. Asks the human to approve the click on ref, showing them the action, your summary, the page and the values typed on it. On approval, click that ref next. A rejection is final: stop and return."),
        AIFunctionFactory.Create(
            Done,
            name: "done",
            description: "Mark the task complete. Pass a short summary of what was accomplished and optionally a structured result string. After calling done, stop emitting tool calls."),
        AIFunctionFactory.Create(
            Fail,
            name: "fail",
            description: "Mark the task failed with a reason explaining what went wrong. After calling fail, stop emitting tool calls.")
    ];

    private const string BudgetMessage = "Step budget exhausted — call done() with whatever was achieved, or fail() with a reason. Do not call other tools.";

    private const string EndedMessage = "Task ended — stop. Do not call any more tools.";

    [Description("Capture a ref-annotated aria snapshot of the current page.")]
    private async Task<string> Snapshot()
    {
        if (_state.IsEnded) return EndedMessage;
        if (_state.BudgetExhausted) return BudgetMessage;
        _state.IncrementStep();
        var url = _page.CurrentUrl;
        var title = await _page.GetTitleAsync();
        var snapshot = await _page.AriaSnapshotAsync();
        _state.RecordNavigation(url);
        _logger.LogInformation("browser_task step {Step}: snapshot {Url}", _state.Steps, LogSafe.Url(url));
        await ReportStepAsync($"snapshot {url.Host}");
        return $"Url: {url}\nTitle: {title ?? "(none)"}\n\n{snapshot}";
    }

    [Description("Navigate to an absolute URL within the allowlist.")]
    private async Task<string> Navigate(
        [Description("Absolute http(s) URL to load. Must match an allowlist pattern.")] string url)
    {
        if (_state.IsEnded) return EndedMessage;
        if (_state.BudgetExhausted) return BudgetMessage;
        _state.IncrementStep();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
            return $"Rejected: '{url}' is not an absolute http(s) URL.";
        if (!_allowlist.IsAllowed(target))
            return $"Rejected: host '{target.Host}' is not on the allowlist.";
        // A new page: pending approvals and typed values no longer describe it.
        _state.ClearApprovals();
        _state.ClearTyped();
        await _page.NavigateAsync(target);
        _state.RecordNavigation(target);
        _logger.LogInformation("browser_task step {Step}: navigate {Url}", _state.Steps, LogSafe.Url(target));
        await ReportStepAsync($"navigate {target.Host}");
        return $"Loaded {target}. Call snapshot to see the page.";
    }

    [Description("Click an element by ref.")]
    private async Task<string> Click(
        [Description("The element ref (e.g. 'e12') from the latest snapshot.")] string @ref)
    {
        if (_state.IsEnded) return EndedMessage;
        if (_state.BudgetExhausted) return BudgetMessage;
        _state.IncrementStep();

        // Fail closed: an element that can't be inspected can't be
        // classified, so it isn't clicked.
        var element = await TryDescribeAsync(@ref);
        if (element is null)
        {
            _state.ClearApprovals();
            return $"Could not inspect {@ref}, so it was not clicked. Call snapshot and use a current ref.";
        }

        if (ConsequentialClassifier.IsProhibited(element))
        {
            _state.ClearApprovals();
            _logger.LogWarning("browser_task step {Step}: refused prohibited click ref={Ref}", _state.Steps, @ref);
            return ProhibitedMessage(element);
        }

        // One-shot: any click consumes every approval, so a later
        // consequential click always asks again.
        var approved = _state.TryConsumeApproval(@ref, element, _page.CurrentUrl);
        var consequential = ConsequentialClassifier.IsConsequential(element);
        if (!approved && consequential)
        {
            _logger.LogInformation(
                "browser_task step {Step}: refused unconfirmed consequential click ref={Ref}", _state.Steps, @ref);
            return $"Refused: '{Label(element)}' ({@ref}) looks like it posts, sends, submits or deletes something. "
                + $"Call confirm(ref: \"{@ref}\", action, summary) first, then click it.";
        }

        await _page.ClickByRefAsync(@ref);
        // The approved payload has been sent: a later confirmation on this
        // page must not show those values again as about to be sent.
        if (approved)
            _state.ClearTyped();
        _logger.LogInformation("browser_task step {Step}: click ref={Ref}", _state.Steps, @ref);
        await ReportStepAsync($"click {@ref}");
        return $"Clicked {@ref}. Call snapshot to see the resulting page.";
    }

    [Description("Fill a field by ref.")]
    private async Task<string> Type(
        [Description("The element ref (e.g. 'e12') from the latest snapshot.")] string @ref,
        [Description("Text to enter into the field, replacing any prior contents.")] string text)
    {
        if (_state.IsEnded) return EndedMessage;
        if (_state.BudgetExhausted) return BudgetMessage;
        _state.IncrementStep();

        // Describe the field so a later confirmation can show what will be
        // sent under its label, masked for passwords and one-time codes. An
        // element that can't be described is masked.
        var element = await TryDescribeAsync(@ref);

        // The payload changed, so any pending approval no longer describes it.
        _state.ClearApprovals();
        await _page.TypeByRefAsync(@ref, text);
        _state.RecordTyped(
            element?.Path ?? $"ref:{@ref}",
            element is { Name.Length: > 0 } ? element.Name : @ref,
            text,
            ConsequentialClassifier.IsSecretField(element),
            _page.CurrentUrl);
        // Never log the value — may be a password or other sensitive content.
        _logger.LogInformation("browser_task step {Step}: type ref={Ref} ({Length} chars)",
            _state.Steps, @ref, text.Length);
        await ReportStepAsync($"type into {@ref}");
        return $"Typed into {@ref}.";
    }

    [Description("Wait for an element to become visible.")]
    private async Task<string> WaitFor(
        [Description("The element ref to wait for.")] string @ref,
        [Description("Timeout in seconds; default 10.")] int? timeoutSeconds = null)
    {
        if (_state.IsEnded) return EndedMessage;
        if (_state.BudgetExhausted) return BudgetMessage;
        _state.IncrementStep();
        var timeout = TimeSpan.FromSeconds(timeoutSeconds ?? 10);
        try
        {
            await _page.WaitForRefAsync(@ref, timeout);
            return $"{@ref} visible.";
        }
        catch (TimeoutException)
        {
            return $"Timeout: {@ref} did not become visible within {timeout.TotalSeconds:0}s.";
        }
    }

    [Description("Ask the human to approve a consequential click.")]
    private async Task<string> Confirm(
        [Description("The ref of the element you are about to click (e.g. 'e12').")] string @ref,
        [Description("Short label of the action, e.g. 'Publish post' or 'Send message'.")] string action,
        [Description("One sentence for the human: what will happen when this is clicked.")] string summary)
    {
        if (_state.IsEnded) return EndedMessage;
        if (_state.BudgetExhausted) return BudgetMessage;
        _state.IncrementStep();

        var element = await TryDescribeAsync(@ref);
        if (element is null)
            return $"Could not inspect {@ref}. Call snapshot and confirm with a current ref.";
        if (ConsequentialClassifier.IsProhibited(element))
            return ProhibitedMessage(element);

        var url = _page.CurrentUrl;
        var label = Label(element);
        var request = new ConfirmationRequest(
            Tool: ToolName,
            Action: $"Click '{label}'",
            Summary: string.IsNullOrWhiteSpace(action) ? summary.Trim() : $"{action.Trim()}: {summary.Trim()}",
            TargetUrl: url,
            Fields: _state.TypedFieldsOn(url));
        await ReportStepAsync($"confirm {@ref}");

        ConfirmationDecision decision;
        // Time spent waiting for the human doesn't count against maxSeconds.
        using (_confirmation.Budget.Pause())
        {
            decision = await _confirmation.Gate.ConfirmAsync(
                _confirmation.Policy, request, _confirmation.Session, _confirmation.Caller,
                _interaction, _confirmation.CallerToken);
        }

        if (decision.IsApproved)
        {
            _state.Approve(@ref, element, url);
            return $"Approved. Click {@ref} now.";
        }

        _state.Ended(decision.Outcome, request.Action, decision.SessionRef);
        _logger.LogInformation("browser_task step {Step}: confirmation {Outcome}; ending the task",
            _state.Steps, decision.Outcome);
        return EndedMessage;
    }

    [Description("Mark the task complete.")]
    private string Done(
        [Description("One-sentence summary of what was accomplished.")] string summary,
        [Description("Optional structured result text (JSON, extracted value, etc.). Omit if no result is expected.")] string? result = null)
    {
        if (_state.IsEnded) return EndedMessage;
        _state.Completed(summary, result);
        _logger.LogInformation("browser_task done after {Steps} step(s): {Summary}", _state.Steps, summary);
        return "Task marked complete. Stop emitting tool calls.";
    }

    [Description("Mark the task failed.")]
    private string Fail(
        [Description("Reason the task could not complete.")] string reason)
    {
        if (_state.IsEnded) return EndedMessage;
        _state.Failed(reason);
        _logger.LogWarning("browser_task failed after {Steps} step(s): {Reason}", _state.Steps, reason);
        return "Task marked failed. Stop emitting tool calls.";
    }

    /// <summary>The element's description, or null when it can't be inspected (detached, stale ref).</summary>
    private async Task<ElementDescription?> TryDescribeAsync(string elementRef)
    {
        try
        {
            return await _page.DescribeRefAsync(elementRef);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "browser_task: could not describe ref={Ref}", elementRef);
            return null;
        }
    }

    private static string Label(ElementDescription element) =>
        string.IsNullOrWhiteSpace(element.Name) ? element.Tag : element.Name;

    private static string ProhibitedMessage(ElementDescription element) =>
        $"Refused: '{Label(element)}' is a prohibited action (account creation, purchases, payments or transfers). "
        + "Foragent never does these. Call fail() and explain.";
}

/// <summary>What the <c>confirm</c> tool needs beyond the page: the gate, the session to save, the caller and the policy.</summary>
internal sealed record BrowserTaskConfirmation(
    ConfirmationGate Gate,
    IBrowserSession Session,
    ICallerContext Caller,
    ConfirmPolicy Policy,
    BudgetClock Budget,
    CancellationToken CallerToken);

/// <summary>
/// The wall-clock budget, pausable while a human answers a confirmation.
/// </summary>
internal sealed class BudgetClock
{
    private readonly CancellationTokenSource _budget;
    private readonly TimeProvider _time;
    private DateTimeOffset _deadline;

    public BudgetClock(CancellationTokenSource budget, TimeSpan total, TimeProvider? time = null)
    {
        _budget = budget;
        _time = time ?? TimeProvider.System;
        _deadline = _time.GetUtcNow() + total;
    }

    /// <summary>Stops the clock until the returned handle is disposed.</summary>
    public IDisposable Pause()
    {
        var remaining = _deadline - _time.GetUtcNow();
        if (remaining <= TimeSpan.Zero || _budget.IsCancellationRequested)
            return NoOp.Instance;
        _budget.CancelAfter(Timeout.InfiniteTimeSpan);
        return new Resume(this, remaining);
    }

    private sealed class Resume(BudgetClock clock, TimeSpan remaining) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0)
                return;
            clock._deadline = clock._time.GetUtcNow() + remaining;
            try
            {
                clock._budget.CancelAfter(remaining);
            }
            catch (ObjectDisposedException)
            {
                // The run already ended.
            }
        }
    }

    private sealed class NoOp : IDisposable
    {
        public static NoOp Instance { get; } = new();

        public void Dispose() { }
    }
}

/// <summary>
/// Shared state between the tool surface and the capability wrapper. Not
/// thread-safe — a browser_task runs one tool at a time inside the
/// function-invoking chat client.
/// </summary>
internal sealed class BrowserTaskState
{
    private readonly List<TypedField> _typed = [];
    private Approval? _approval;

    public int Steps { get; private set; }
    public int MaxSteps { get; set; } = int.MaxValue;
    public bool IsTerminal => IsDone || IsFailed || IsEnded;
    public bool IsDone { get; private set; }
    public bool IsFailed { get; private set; }
    public string? Summary { get; private set; }
    public string? Result { get; private set; }
    public string? FailureReason { get; private set; }
    public List<Uri> Navigations { get; } = [];

    /// <summary>True once a confirmation that wasn't approved ended the task.</summary>
    public bool IsEnded => EndedBy is not null;

    /// <summary>The outcome that ended the task, when <see cref="IsEnded"/>.</summary>
    public ConfirmationOutcome? EndedBy { get; private set; }

    /// <summary>The action that was not confirmed.</summary>
    public string? EndedAction { get; private set; }

    /// <summary>The saved state to resume from, for a suspended task.</summary>
    public string? SessionRef { get; private set; }

    public bool BudgetExhausted => Steps >= MaxSteps;

    public void IncrementStep() => Steps++;

    public void RecordNavigation(Uri url)
    {
        if (Navigations.Count == 0 || Navigations[^1] != url)
            Navigations.Add(url);
    }

    public void Completed(string summary, string? result)
    {
        IsDone = true;
        Summary = summary;
        Result = result;
    }

    public void Failed(string reason)
    {
        IsFailed = true;
        FailureReason = reason;
    }

    public void Ended(ConfirmationOutcome outcome, string action, string? sessionRef)
    {
        EndedBy = outcome;
        EndedAction = action;
        SessionRef = sessionRef;
    }

    /// <summary>
    /// Records a typed value (held in memory for the confirmation payload;
    /// never logged). <paramref name="elementKey"/> identifies the element
    /// across snapshots (its DOM path), so retyping a field replaces its
    /// value even if its ref changed, and a renumbered ref never drops
    /// another field's value.
    /// </summary>
    public void RecordTyped(string elementKey, string label, string value, bool secret, Uri url)
    {
        var page = PageKey(url);
        _typed.RemoveAll(f => f.Key == elementKey && f.Page == page);
        _typed.Add(new TypedField(elementKey, label, value, secret, page));
    }

    /// <summary>Forgets typed values: after a navigation, or once an approved click has sent them.</summary>
    public void ClearTyped() => _typed.Clear();

    /// <summary>The fields typed on the page at <paramref name="url"/>, masked where secret.</summary>
    public IReadOnlyList<ConfirmationField> TypedFieldsOn(Uri url)
    {
        var key = PageKey(url);
        return [.. _typed.Where(f => f.Page == key).Select(f => ConfirmationField.Create(f.Label, f.Value, f.Secret))];
    }

    /// <summary>
    /// Records a one-shot approval for <paramref name="element"/>, bound to its
    /// DOM identity (not the ref, which may name another element after a
    /// re-snapshot), its accessible name and the page.
    /// </summary>
    public void Approve(string elementRef, ElementDescription element, Uri url) =>
        _approval = new Approval(Identity(elementRef, element), element.Name, PageKey(url));

    /// <summary>
    /// Consumes the pending approval and returns true when it was for this
    /// element (same DOM identity and name) on this page. Any click consumes
    /// it, matched or not.
    /// </summary>
    public bool TryConsumeApproval(string elementRef, ElementDescription element, Uri url)
    {
        var approval = _approval;
        _approval = null;
        return approval is not null
            && approval.Element == Identity(elementRef, element)
            && approval.Name == element.Name
            && approval.Page == PageKey(url);
    }

    // The DOM path when known; the ref only as a fallback.
    private static string Identity(string elementRef, ElementDescription element) =>
        element.Path ?? $"ref:{elementRef}";

    public void ClearApprovals() => _approval = null;

    // A page is its URL without the fragment.
    private static string PageKey(Uri url) =>
        url.IsAbsoluteUri ? url.GetLeftPart(UriPartial.Query) : url.ToString();

    private sealed record TypedField(string Key, string Label, string Value, bool Secret, string Page);

    private sealed record Approval(string Element, string Name, string Page);
}
