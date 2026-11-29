using System.Text;
using System.Text.Json.Serialization;
using Foragent.Browser;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Takeover;
using Foragent.Credentials;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using RockBot.Host;

namespace Foragent.Capabilities.BrowserTask;

/// <summary>
/// The generalist <c>browser_task</c> capability (spec §5.2). Runs an
/// LLM-in-the-loop planner over a small ref-based tool surface against a
/// per-task <see cref="IBrowserAgentPage"/>. This is Foragent's primary
/// capability — specialists exist only where deterministic, programmatic
/// callers benefit from a typed shape.
///
/// <see cref="ISkillStore"/> + <see cref="ILongTermMemory"/> provide priming
/// on plan, and successful tasks write a learned skill back so subsequent
/// runs against the same site benefit from accumulated knowledge (spec §5.6).
/// With a <c>credentialId</c>, the planner can fill the credential's fields
/// by name (<c>fill_credential</c>), a saved session for that credential
/// seeds the browser, and a successful run saves the session again (§6.5).
/// </summary>
public sealed class BrowserTaskCapability(
    IBrowserSessionFactory browserFactory,
    IChatClient chatClient,
    ICredentialBroker credentialBroker,
    BrowserTaskPriming priming,
    ISkillStore skillStore,
    ConfirmationGate confirmationGate,
    TakeoverGate takeoverGate,
    ISessionStateStore sessionStates,
    IStorageStateStore savedSessions,
    ILogger<BrowserTaskCapability> logger)
{
    /// <summary>The error for a <c>sessionRef</c> that is unknown, expired or another tenant's (all read the same).</summary>
    public const string UnknownSessionRefError = "sessionRef is unknown or expired; start the task again.";

    private const string SystemPrompt = """
        You drive a real web browser to accomplish a task on behalf of another agent.

        You have these tools:
          - snapshot() — returns a ref-annotated aria tree of the current page. ALWAYS call this first, and again after any click/type/navigate, because refs expire when the page mutates.
          - navigate(url) — load a URL. The URL's host must be on the task's allowlist.
          - click(ref) — click an element by its [ref=eN] id from the latest snapshot.
          - type(ref, text) — fill an input by ref with the given text.
          - wait_for(ref, timeoutSeconds?) — wait for an element to be visible.
          - confirm(ref, action, summary) — ask the human to approve a click. Call it immediately before clicking anything that posts, sends, submits, deletes or publishes, after typing everything that click will send.
          - request_takeover(reason) — hand this browser to the human for a step you can't or shouldn't do: a login wall you have no credential for, a captcha, a 2FA prompt. They do it here; when it returns, call snapshot and continue.
        {{FILL_CREDENTIAL_TOOL}}
          - done(summary, result?) — call exactly once when the task is complete. After calling done, return a short final message and DO NOT emit further tool calls.
          - fail(reason) — call if the task cannot be completed. After calling fail, stop emitting tool calls.

        Rules:
          - Stay on the allowlisted hosts the caller provided. Off-list navigations are rejected.
          - If an element you want is not in the latest snapshot, re-snapshot rather than guessing a ref.
        {{SIGN_IN_RULE}}
          - If a captcha, a 2FA or verification-code prompt, a login wall with no credential, or anything else you can't or shouldn't do yourself blocks the task, call request_takeover(reason). Never ask anyone for a password or code.
          - Before clicking anything that posts, sends, submits, deletes or publishes, call confirm(ref, action, summary) for that exact ref, then click it. Typing or navigating after confirm cancels the approval; confirm again. A consequential click without a fresh approval is refused.
          - If confirm or request_takeover says the task ended, that is final: stop calling tools. Do not look for another way to do the same thing.
          - Never create accounts, buy, purchase, pay, check out, place orders, transfer money, or change permissions or security settings. If the task needs any of these, call fail and explain.
          - Be efficient: each tool call counts toward a step budget.
          - When the task is done, call done() with a concise summary. If the caller asked for a specific value (e.g. a page title), include it as the result argument.
        """;

    /// <summary>
    /// The system prompt. <c>fill_credential</c> is described only when the
    /// task has a credential that may be typed, because only then is the tool
    /// offered.
    /// </summary>
    internal static string BuildSystemPrompt(bool hasCredential)
    {
        var lines = SystemPrompt.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        // Placeholders stand alone on their lines; null drops the line.
        string? Line(string placeholder) => placeholder switch
        {
            "{{FILL_CREDENTIAL_TOOL}}" => hasCredential
                ? "  - fill_credential(ref, field) — type one of the task credential's fields (named in the prompt) into an input without you seeing the value."
                : null,
            "{{SIGN_IN_RULE}}" => hasCredential
                ? "  - To sign in, use fill_credential(ref, field) for the login fields. Never type a password, one-time code or other secret with type(), and never put one in a tool argument. A \"Log in\" / \"Sign in\" click right after fill_credential needs no confirm."
                : "  - This task has no credential: if it needs a login, call request_takeover so the human signs in. Never type a password, one-time code or other secret with type(), and never put one in a tool argument.",
            _ => placeholder,
        };
        return string.Join('\n', lines.Select(l => l.Trim().StartsWith("{{", StringComparison.Ordinal) ? Line(l.Trim()) : l)
            .Where(l => l is not null));
    }

    public async Task<CapabilityOutcome<BrowserTaskResult>> ExecuteAsync(
        BrowserTaskInput input,
        ICallerContext caller,
        ITaskInteraction interaction,
        CancellationToken ct)
    {
        string? storageState = null;
        if (input.SessionRef is not null)
        {
            storageState = sessionStates.TryTake(caller.TenantId, input.SessionRef);
            if (storageState is null)
                return CapabilityOutcome<BrowserTaskResult>.Fail(UnknownSessionRefError);
        }

        // Resolved once per task, inside Foragent (spec §6.2): the values stay
        // in this run's tool object and never reach the model, a result,
        // progress or a log. An unknown id fails before any browsing.
        CredentialReference? credential = null;
        if (input.CredentialId is not null)
        {
            try
            {
                credential = await credentialBroker.ResolveAsync(caller.TenantId, input.CredentialId, ct);
            }
            catch (CredentialNotFoundException ex)
            {
                return CapabilityOutcome<BrowserTaskResult>.Fail($"Credential '{ex.CredentialId}' is not configured.");
            }
        }

        // Typing a credential's values into a page is allowed only where the
        // operator said: hosts it is bound to, for tenants it is bound to.
        // The caller's own allowedHosts never decide where a secret goes, or
        // a caller (or a prompt-injected agent) could send it to its own page.
        CredentialReference? typable = null;
        string? notTypableReason = null;
        if (credential is not null)
        {
            if (credential.CanBeTypedFor(caller.TenantId, out notTypableReason))
                typable = credential;
            else
                logger.LogWarning("browser_task: fill_credential not offered: {Reason}", notTypableReason);
        }

        // A sessionRef is newer than the saved session, so it wins; otherwise
        // a session saved for this tenant and credential seeds the browser.
        var savedSessionLoaded = false;
        if (storageState is null && input.CredentialId is not null)
        {
            try
            {
                var saved = await savedSessions.LoadAsync(caller.TenantId, input.CredentialId, ct);
                storageState = saved?.Json;
                savedSessionLoaded = saved is not null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not load the saved session for credential {CredentialId}; starting signed out",
                    input.CredentialId);
            }
        }

        using var budgetCts = new CancellationTokenSource(TimeSpan.FromSeconds(input.MaxSeconds));
        // Started with the timer, so a pause computes the time really left.
        var budget = new BudgetClock(budgetCts, TimeSpan.FromSeconds(input.MaxSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, budgetCts.Token);

        var state = new BrowserTaskState();

        try
        {
            await using var session = await browserFactory.CreateSessionAsync(
                input.Allowlist.IsAllowed, storageState, linkedCts.Token);
            await using var page = await session.OpenAgentPageAsync(linkedCts.Token);

            if (input.Url is not null)
                await page.NavigateAsync(input.Url, linkedCts.Token);

            state.MaxSteps = input.MaxSteps;
            var context = new BrowserTaskContext(
                confirmationGate, takeoverGate, savedSessions, session, caller, input.Confirm, budget,
                input.CredentialId, ct);
            var tools = new BrowserTaskTools(
                page, state, input.Allowlist, interaction, context, typable, logger).BuildFunctions();

            var primingText = await priming.BuildAsync(input.Intent, input.Allowlist, linkedCts.Token);
            var messages = new List<ChatMessage>
            {
                new(ChatRole.System, BuildSystemPrompt(typable is not null)),
                new(ChatRole.User, BuildUserPrompt(input, typable, credential is not null, savedSessionLoaded, primingText))
            };

            var options = new ChatOptions
            {
                Tools = [.. tools],
                ToolMode = ChatToolMode.Auto
                // Step budget is enforced tool-side (BrowserTaskState) and
                // wall-clock via linkedCts. The function-invoking chat client
                // does not currently expose a per-request iteration cap that
                // works through ChatOptions — noted in framework-feedback.
            };

            // The IChatClient we inject is the RockBot-wrapped
            // FunctionInvokingChatClient (see Program.cs tiered registration).
            // It runs the full model ↔ tool loop internally and returns the
            // final assistant response when the model stops emitting tool
            // calls or the iteration cap trips.
            try
            {
                _ = await chatClient.GetResponseAsync(messages, options, linkedCts.Token);
            }
            catch (OperationCanceledException) when (budgetCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                logger.LogInformation(
                    "browser_task budget exhausted after {Seconds}s / {Steps} step(s)",
                    input.MaxSeconds, state.Steps);
            }

            if (state.IsDone && !state.IsEnded)
            {
                // Refresh the saved session after a successful run, so an
                // auto-login or a takeover isn't repeated next time. Never
                // after a failed or ended run: its state may be half signed in.
                await context.SaveSessionAsync(logger);
                await TryWriteLearnedSkillAsync(input, state, linkedCts.Token);
            }

            return BuildResult(input, state);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "browser_task failed after {Steps} step(s)", state.Steps);
            return CapabilityOutcome<BrowserTaskResult>.Fail($"Browser task failed: {ex.Message}");
        }
    }

    private static string BuildUserPrompt(
        BrowserTaskInput input, CredentialReference? credential, bool credentialGiven, bool savedSessionLoaded,
        string? primingText)
    {
        var sb = new StringBuilder();
        sb.Append("Intent: ").AppendLine(input.Intent);
        if (input.Url is not null)
            sb.Append("Starting URL: ").AppendLine(input.Url.ToString());
        sb.Append("Allowed hosts: ").AppendLine(string.Join(", ", input.Allowlist.Patterns));
        sb.Append("Step budget: ").Append(input.MaxSteps).Append(" steps / ").Append(input.MaxSeconds).AppendLine("s wall-clock.");
        if (credential is not null)
        {
            // Field names (keys) only — never values.
            sb.Append("A credential is available for signing in. Its fields: ")
              .Append(string.Join(", ", credential.Values.Keys.Order(StringComparer.Ordinal)))
              .AppendLine(". Use fill_credential(ref, field) to type them; you never see the values.");
        }
        else if (credentialGiven)
        {
            sb.AppendLine("A credential id was given, but it can't be typed for this task. If you need to sign in, call request_takeover so the human does it.");
        }
        if (savedSessionLoaded)
            sb.AppendLine("A saved session for this credential was loaded; check whether you are already signed in before logging in.");
        if (input.SessionRef is not null)
            sb.AppendLine("This run resumes an earlier, suspended attempt: the browser starts with that attempt's cookies and storage, but not its page. Work from the intent again.");
        if (!string.IsNullOrWhiteSpace(primingText))
        {
            sb.AppendLine();
            sb.Append(primingText);
        }
        return sb.ToString();
    }

    private async Task TryWriteLearnedSkillAsync(
        BrowserTaskInput input,
        BrowserTaskState state,
        CancellationToken ct)
    {
        // Only write when we have something substantive to remember. A task
        // that completed in one navigation carries no multi-step knowledge
        // worth priming future runs with.
        if (state.Navigations.Count < 2)
            return;

        var primaryHost = input.Allowlist.Patterns
            .Select(p => p.TrimStart('*', '.'))
            .FirstOrDefault(p => !string.IsNullOrEmpty(p) && p != "*");
        if (string.IsNullOrEmpty(primaryHost))
            return;

        var hostSegment = SkillNaming.SanitizeHost(primaryHost);
        var slug = Slugify(input.Intent);
        var name = $"sites/{hostSegment}/learned/{slug}";

        try
        {
            var existing = await skillStore.GetAsync(name);
            var synthesizerMessages = new List<ChatMessage>
            {
                new(ChatRole.System, LearnedSkillSystemPrompt),
                new(ChatRole.User, BuildLearnedSkillPrompt(input, state, existing))
            };
            // No tools on this turn — the model is just summarising.
            var response = await chatClient.GetResponseAsync(
                synthesizerMessages,
                new ChatOptions { Tools = [] },
                ct);
            var text = response.Text?.Trim();
            if (string.IsNullOrWhiteSpace(text))
                return;

            var (summary, content) = SplitSummaryAndContent(text);
            var skill = new Skill(
                Name: name,
                Summary: summary,
                Content: content,
                CreatedAt: existing?.CreatedAt ?? DateTimeOffset.UtcNow,
                UpdatedAt: existing is null ? null : DateTimeOffset.UtcNow,
                LastUsedAt: DateTimeOffset.UtcNow,
                SeeAlso: [$"sites/{hostSegment}/login"]);
            await skillStore.SaveAsync(skill);
            logger.LogInformation("Wrote learned skill '{Name}' ({Nav} navigations, {Steps} steps).",
                name, state.Navigations.Count, state.Steps);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Budget was exhausted during synthesis; the task itself already
            // succeeded, so swallow and move on.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write learned skill '{Name}'.", name);
        }
    }

    private const string LearnedSkillSystemPrompt = """
        You are writing a reusable skill for a browser-automation agent after a task just succeeded.

        Output format:
          - Line 1: a single-sentence summary of 15 words or less.
          - Line 2: blank.
          - Remainder: markdown explaining the flow so a future planner can repeat it efficiently. Cover: landing URL, key steps, selectors or labels that actually worked, known pitfalls.

        Rules:
          - Do NOT include credential values, secrets, or any specific text the user typed into fields.
          - Do NOT fabricate details the trace does not show.
          - Prefer the phrases a planner would search for later (site name, feature name).
          - Keep it under ~400 words.
        """;

    private static string BuildLearnedSkillPrompt(BrowserTaskInput input, BrowserTaskState state, Skill? existing)
    {
        var sb = new StringBuilder();
        sb.Append("Intent: ").AppendLine(input.Intent);
        sb.Append("Allowed hosts: ").AppendLine(string.Join(", ", input.Allowlist.Patterns));
        sb.Append("Navigations (in order): ").AppendLine(string.Join(" → ", state.Navigations.Select(u => u.ToString())));
        sb.Append("Tool calls: ").Append(state.Steps).AppendLine(".");
        if (!string.IsNullOrWhiteSpace(state.Summary))
            sb.Append("Final summary: ").AppendLine(state.Summary);
        if (!string.IsNullOrWhiteSpace(state.Result))
            sb.Append("Final result: ").AppendLine(state.Result);
        if (existing is not null)
        {
            sb.AppendLine();
            sb.AppendLine("A prior version of this skill exists — refine rather than rewrite when the content overlaps:");
            sb.AppendLine(existing.Content);
        }
        return sb.ToString();
    }

    private static (string Summary, string Content) SplitSummaryAndContent(string text)
    {
        var lines = text.Split('\n');
        var summary = lines[0].Trim();
        if (summary.Length > 200)
            summary = summary[..200];
        var content = lines.Length > 1
            ? string.Join('\n', lines.Skip(1)).TrimStart('\n', '\r', ' ')
            : text;
        return (summary, string.IsNullOrWhiteSpace(content) ? text : content);
    }

    private static string Slugify(string intent)
    {
        var sb = new StringBuilder(capacity: Math.Min(intent.Length, 64));
        var lastDash = true;
        foreach (var ch in intent.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length < 64)
            {
                sb.Append('-');
                lastDash = true;
            }
            if (sb.Length >= 64) break;
        }
        var slug = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? "task" : slug;
    }

    private static BrowserTaskResult BuildResult(BrowserTaskInput input, BrowserTaskState state)
    {
        var navigations = state.Navigations.Select(u => u.ToString()).ToList();
        if (state.EndedStatus is { } status)
            return new BrowserTaskResult(status, state.EndedSummary, null, state.Steps, navigations, state.SessionRef);

        return new BrowserTaskResult(
            Status: state.IsDone ? "done" : state.IsFailed ? "failed" : "incomplete",
            Summary: state.IsDone
                ? state.Summary
                : state.IsFailed
                    ? state.FailureReason
                    : $"Task did not terminate within {input.MaxSteps} steps / {input.MaxSeconds}s.",
            Result: state.Result,
            Steps: state.Steps,
            Navigations: navigations);
    }
}

/// <summary>
/// Outcome of a <c>browser_task</c> run. <see cref="Status"/> is
/// <c>done</c>, <c>failed</c> (the planner called <c>fail</c>),
/// <c>incomplete</c> (budget exhausted), <c>rejected</c> (a consequential step
/// was declined, or nobody could be asked) or <c>suspended</c> (nobody
/// answered in time, or the pod was full; resume with <see cref="SessionRef"/>).
/// <see cref="Summary"/> is the primary human-readable signal and
/// <see cref="Result"/> carries any value the intent asked for.
/// </summary>
public sealed record BrowserTaskResult(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("result")] string? Result,
    [property: JsonPropertyName("steps")] int Steps,
    [property: JsonPropertyName("navigations")] IReadOnlyList<string> Navigations,
    [property: JsonPropertyName("sessionRef")] string? SessionRef = null);
