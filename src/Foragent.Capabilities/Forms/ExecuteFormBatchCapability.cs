using System.Text.Json;
using System.Text.Json.Serialization;
using Foragent.Browser;
using Foragent.Capabilities.Confirmation;
using Foragent.Credentials;
using Microsoft.Extensions.Logging;
using RockBot.Host;

namespace Foragent.Capabilities.Forms;

/// <summary>
/// Phase-3 of the learn → review → execute flow (spec §5.5). Submits a batch
/// of rows against a previously-learned <see cref="FormSchema"/>, either
/// inline or fetched from <see cref="ISkillStore"/> by name. Reports per-row
/// progress (with each row's outcome) through <see cref="ITaskInteraction"/>.
///
/// Default mode is <c>abort-on-first</c> (spec open-question #8 resolution):
/// a row failure halts the batch, since continuing past a failure on a
/// mutating form typically generates bad data rather than surfacing the
/// real problem. Callers opt into <c>continue</c> when row-level data
/// quality is known-messy and partial success is desired.
/// </summary>
public sealed class ExecuteFormBatchCapability(
    IBrowserSessionFactory browserFactory,
    ICredentialBroker credentialBroker,
    ISkillStore skillStore,
    ConfirmationGate confirmationGate,
    ISessionStateStore sessionStates,
    IStorageStateStore savedSessions,
    ILogger<ExecuteFormBatchCapability> logger)
{
    public const string ToolName = "execute_form_batch";

    public async Task<CapabilityOutcome<FormBatchResult>> ExecuteAsync(
        ExecuteFormBatchInput input,
        ICallerContext caller,
        ITaskInteraction interaction,
        CancellationToken ct)
    {
        string? storageState = null;
        if (input.SessionRef is not null)
        {
            storageState = sessionStates.TryTake(caller.TenantId, input.SessionRef);
            if (storageState is null)
                return Fail(BrowserTask.BrowserTaskCapability.UnknownSessionRefError);
        }

        if (input.CredentialId is not null)
        {
            try
            {
                _ = await credentialBroker.ResolveAsync(caller.TenantId, input.CredentialId, ct);
            }
            catch (CredentialNotFoundException ex)
            {
                return Fail($"Credential '{ex.CredentialId}' is not configured.");
            }
        }

        // Reuse the session an earlier browser_task signed in with (spec §6.5):
        // read-only — this tool never logs in or hands over the browser.
        // A sessionRef is newer, so it wins.
        if (storageState is null && input.CredentialId is not null)
            storageState = await SavedSessionLoader.TryLoadAsync(savedSessions, caller, input.CredentialId, logger, ct);

        FormSchema schema;
        try
        {
            schema = await ResolveSchemaAsync(input);
        }
        catch (Exception ex)
        {
            return Fail(ex.Message);
        }

        if (!Uri.TryCreate(schema.Url, UriKind.Absolute, out var formUrl))
            return Fail($"Schema URL '{schema.Url}' is not a valid absolute URL.");
        if (!input.Allowlist.IsAllowed(formUrl))
            return Fail($"Schema URL host '{formUrl.Host}' is not in the allowlist.");
        if (string.IsNullOrWhiteSpace(schema.SubmitSelector))
            return Fail("Schema does not specify a submit selector — cannot submit without it.");

        var results = new List<RowResult>(input.Rows.Count);
        string? batchError = null;

        try
        {
            await using var session = await browserFactory.CreateSessionAsync(input.Allowlist.IsAllowed, storageState, ct);

            // One confirmation per batch, before anything is submitted: the
            // first row's values stand for the rest (spec §5.7 item 3).
            var decision = await confirmationGate.ConfirmAsync(
                input.Confirm, BuildConfirmation(schema, formUrl, input), session, caller, interaction, ct);
            if (!decision.IsApproved)
                return BuildNotConfirmed(input, decision);

            for (var i = 0; i < input.Rows.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var row = input.Rows[i];

                await interaction.ReportProgressAsync(
                    $"Submitting row {i + 1} of {input.Rows.Count}", i + 0.5, input.Rows.Count, ct);

                var rowResult = await SubmitRowAsync(session, schema, row, input.SuccessIndicator, i, ct);
                results.Add(rowResult);

                // Partial results ride on the progress stream: a caller that
                // loses the final result still knows which rows went through.
                await interaction.ReportProgressAsync(
                    $"Row {i + 1} of {input.Rows.Count}: {StatusText(rowResult.Status)}", i + 1, input.Rows.Count, ct);

                if (rowResult.Status != RowStatus.Success && input.Mode == ExecuteFormBatchMode.AbortOnFirst)
                {
                    logger.LogInformation(
                        "Aborting batch after row {Index} failure: {Reason}", i, rowResult.Error);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A cancelled caller won't receive a result, but submissions can't
            // be undone: leave the operator a record of which rows went
            // through, so a retry doesn't submit them twice.
            logger.LogWarning(
                "execute_form_batch cancelled after {Attempted} of {Total} row(s); submitted rows: [{Submitted}]",
                results.Count, input.Rows.Count,
                string.Join(",", results.Where(r => r.Status == RowStatus.Success).Select(r => r.Index)));
            throw;
        }
        catch (Exception ex)
        {
            // Keep the rows already attempted in the result: a caller that
            // retries everything would otherwise submit them twice.
            logger.LogWarning(ex, "execute_form_batch failed outside the row loop after {Count} row(s)", results.Count);
            batchError = $"Batch stopped after {results.Count} of {input.Rows.Count} row(s): {ex.Message}";
        }

        return BuildResult(input, results, batchError);
    }

    private static FormBatchResult BuildResult(
        ExecuteFormBatchInput input, IReadOnlyList<RowResult> results, string? batchError)
    {
        var successCount = results.Count(r => r.Status == RowStatus.Success);
        var failureCount = results.Count(r => r.Status != RowStatus.Success);
        var pending = input.Rows.Count - results.Count;

        string status;
        if (failureCount == 0 && pending == 0 && batchError is null)
            status = "done";
        else if (successCount > 0)
            status = "partial";
        else
            status = "failed";

        return new FormBatchResult(
            Status: status,
            Mode: input.Mode == ExecuteFormBatchMode.Continue ? "continue" : "abort-on-first",
            SuccessCount: successCount,
            FailureCount: failureCount,
            Pending: pending,
            Rows: [.. results.Select(r => new FormBatchRowResult(r.Index, StatusText(r.Status), r.Error))],
            Error: batchError);
    }

    /// <summary>
    /// The batch's confirmation: the form URL, the submit control, the first
    /// row's values under their labels (passwords masked) and the row count.
    /// </summary>
    internal static ConfirmationRequest BuildConfirmation(FormSchema schema, Uri formUrl, ExecuteFormBatchInput input)
    {
        var first = input.Rows[0];
        var fields = new List<ConfirmationField>();
        foreach (var field in schema.Fields)
        {
            if (field.Type == FormFieldType.Hidden || !first.TryGetValue(field.Name, out var value))
                continue;
            fields.Add(ConfirmationField.Create(
                string.IsNullOrWhiteSpace(field.Label) ? field.Name : field.Label!,
                value,
                mask: field.Type == FormFieldType.Password));
        }

        var rows = input.Rows.Count;
        return new ConfirmationRequest(
            Tool: ToolName,
            Action: "Submit form",
            Summary: rows == 1
                ? $"Submit 1 row to the form at {formUrl.Host}{formUrl.AbsolutePath} (submit control '{schema.SubmitSelector}')."
                : $"Submit {rows} rows to the form at {formUrl.Host}{formUrl.AbsolutePath} (submit control '{schema.SubmitSelector}'). The values shown are the first row's.",
            TargetUrl: formUrl,
            Fields: fields,
            RowCount: rows);
    }

    private static FormBatchResult BuildNotConfirmed(ExecuteFormBatchInput input, ConfirmationDecision decision)
    {
        var (status, summary) = EndedWork.Confirmation(decision.Outcome, "Submit form");
        return new FormBatchResult(
            Status: status,
            Mode: input.Mode == ExecuteFormBatchMode.Continue ? "continue" : "abort-on-first",
            SuccessCount: 0,
            FailureCount: 0,
            Pending: input.Rows.Count,
            Rows: [],
            Error: summary,
            SessionRef: decision.SessionRef);
    }

    private static string StatusText(RowStatus status) => status switch
    {
        RowStatus.Success => "success",
        RowStatus.ValidationError => "validation-error",
        _ => "failed"
    };

    private static CapabilityOutcome<FormBatchResult> Fail(string error) =>
        CapabilityOutcome<FormBatchResult>.Fail(error);

    private async Task<FormSchema> ResolveSchemaAsync(ExecuteFormBatchInput input)
    {
        if (input.InlineSchema is not null)
            return input.InlineSchema;

        var content = await skillStore.GetResourceAsync(input.SchemaRef!, "schema.json");
        if (content is null)
            throw new InvalidOperationException(
                $"No schema.json resource found for skill '{input.SchemaRef}'. Run learn_form_schema first.");

        try
        {
            return FormSchema.Deserialize(content);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"Skill '{input.SchemaRef}' has a schema.json resource that isn't a valid FormSchema: {ex.Message}");
        }
    }

    private async Task<RowResult> SubmitRowAsync(
        IBrowserSession session,
        FormSchema schema,
        IReadOnlyDictionary<string, string> row,
        string? externalSuccessIndicator,
        int index,
        CancellationToken ct)
    {
        // Pre-validate required fields so we fail before spending a network
        // round-trip on a row that could never succeed.
        var missing = schema.Fields
            .Where(f => f.Required && f.Type != FormFieldType.Hidden)
            .Where(f => !row.TryGetValue(f.Name, out var v) || string.IsNullOrEmpty(v))
            .Select(f => f.Name)
            .ToList();
        if (missing.Count > 0)
        {
            return new RowResult(index, RowStatus.ValidationError,
                $"Missing required field(s): {string.Join(", ", missing)}.");
        }

        var formUri = new Uri(schema.Url);
        IBrowserPage? page = null;
        try
        {
            page = await session.OpenPageAsync(formUri, ct);
            var formSelector = string.IsNullOrWhiteSpace(schema.FormSelector) ? "form" : schema.FormSelector!;
            try
            {
                await page.WaitForSelectorAsync(formSelector, TimeSpan.FromSeconds(15), ct);
            }
            catch (TimeoutException)
            {
                return new RowResult(index, RowStatus.Failed, $"Form '{formSelector}' did not appear within 15s.");
            }

            foreach (var field in schema.Fields)
            {
                if (field.Type == FormFieldType.Hidden)
                    continue;
                if (!row.TryGetValue(field.Name, out var value))
                    continue;

                try
                {
                    await SetFieldAsync(page, field, value, ct);
                }
                catch (Exception ex)
                {
                    return new RowResult(index, RowStatus.Failed,
                        $"Failed to fill '{field.Name}': {ex.Message}");
                }
            }

            var urlBefore = await page.GetUrlAsync(ct);
            try
            {
                await page.ClickAsync(schema.SubmitSelector!, ct);
            }
            catch (Exception ex)
            {
                return new RowResult(index, RowStatus.Failed,
                    $"Failed to click submit '{schema.SubmitSelector}': {ex.Message}");
            }

            var indicator = externalSuccessIndicator ?? schema.SuccessIndicator;
            if (!string.IsNullOrWhiteSpace(indicator))
            {
                try
                {
                    await page.WaitForSelectorAsync(indicator, TimeSpan.FromSeconds(15), ct);
                    return new RowResult(index, RowStatus.Success, null);
                }
                catch (TimeoutException)
                {
                    return new RowResult(index, RowStatus.Failed,
                        $"Success indicator '{indicator}' did not appear within 15s.");
                }
            }

            // No explicit success signal — fall back to URL change as a weak
            // heuristic. Forms that submit in place without navigation will
            // need a successIndicator; the error mentions it.
            await Task.Delay(500, ct);
            var urlAfter = await page.GetUrlAsync(ct);
            if (urlAfter != urlBefore)
                return new RowResult(index, RowStatus.Success, null);

            return new RowResult(index, RowStatus.Failed,
                "URL did not change after submit and no successIndicator was provided; cannot confirm success.");
        }
        finally
        {
            if (page is not null)
                await page.DisposeAsync();
        }
    }

    private static async Task SetFieldAsync(
        IBrowserPage page,
        FormField field,
        string value,
        CancellationToken ct)
    {
        switch (field.Type)
        {
            case FormFieldType.Select:
                await page.SelectOptionAsync(field.Selector, value, ct);
                break;
            case FormFieldType.Checkbox:
                await page.SetCheckedAsync(field.Selector, ParseBool(value), ct);
                break;
            case FormFieldType.Radio:
                // The schema's radio selector matches the whole group; append
                // a value attribute to target the specific option.
                await page.SetCheckedAsync(
                    $"{field.Selector}[value={JsonSerializer.Serialize(value)}]",
                    true,
                    ct);
                break;
            default:
                await page.FillAsync(field.Selector, value, ct);
                break;
        }
    }

    private static bool ParseBool(string value) =>
        value.Equals("true", StringComparison.OrdinalIgnoreCase)
        || value == "1"
        || value.Equals("on", StringComparison.OrdinalIgnoreCase)
        || value.Equals("yes", StringComparison.OrdinalIgnoreCase);

    private enum RowStatus
    {
        Success,
        ValidationError,
        Failed
    }

    private sealed record RowResult(int Index, RowStatus Status, string? Error);
}

/// <summary>
/// Outcome of <c>execute_form_batch</c>. <see cref="Status"/> is <c>done</c>
/// (every row succeeded), <c>partial</c> (some rows submitted), <c>failed</c>
/// (none did), <c>rejected</c> (the batch wasn't confirmed: declined, or
/// nobody could be asked) or <c>suspended</c> (nobody answered in time, or the
/// pod was full; resume with <see cref="SessionRef"/>). <see cref="Pending"/>
/// counts rows never attempted. <see cref="Error"/> is set when the batch
/// stopped on a browser failure or wasn't confirmed; <see cref="Rows"/> still
/// lists every row attempted.
/// </summary>
public sealed record FormBatchResult(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("successCount")] int SuccessCount,
    [property: JsonPropertyName("failureCount")] int FailureCount,
    [property: JsonPropertyName("pending")] int Pending,
    [property: JsonPropertyName("rows")] IReadOnlyList<FormBatchRowResult> Rows,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("sessionRef")] string? SessionRef = null);

/// <summary>One attempted row: <c>success</c>, <c>validation-error</c> or <c>failed</c>.</summary>
public sealed record FormBatchRowResult(
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("error")] string? Error);
