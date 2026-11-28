using System.ComponentModel;
using System.Text.Json;
using Foragent.Agent.Auth;
using Foragent.Capabilities;
using Foragent.Capabilities.BrowserTask;
using Foragent.Capabilities.Forms;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Foragent's MCP surface: three task-level tools (spec §5.2). Each one
/// validates its arguments through the capability's input type, runs the
/// capability, and returns its typed result as both structured content and
/// JSON text. The page loop, aria snapshots and credentials stay inside
/// Foragent — this is not a Playwright MCP server (spec §3.2).
/// </summary>
/// <remarks>
/// <para>
/// Annotations matter to callers. RockBot's MCP bridge treats every tool
/// without <c>readOnlyHint: true</c> as side-effecting and routes it through
/// its consequential-action gate, so <c>browser_task</c> and
/// <c>execute_form_batch</c> must never claim to be read-only (spec Appendix
/// A #22). <c>learn_form_schema</c> navigates and scans but never submits.
/// </para>
/// <para>
/// All three run as MCP tasks when the caller opts in (the Tasks extension,
/// <see cref="Program"/>), and report progress either way. Cancellation —
/// <c>notifications/cancelled</c> for a plain call, task cancel for a task —
/// arrives as the method's <see cref="CancellationToken"/>.
/// </para>
/// </remarks>
[McpServerToolType]
internal sealed class ForagentTools(
    BrowserTaskCapability browserTask,
    LearnFormSchemaCapability learnFormSchema,
    ExecuteFormBatchCapability executeFormBatch,
    ILogger<ForagentTools> logger)
{
    public const string BrowserTaskName = "browser_task";
    public const string LearnFormSchemaName = "learn_form_schema";
    public const string ExecuteFormBatchName = "execute_form_batch";

    /// <summary>
    /// The one set of JSON options for this tool surface: the SDK generates
    /// each tool's input and output schema from them (passed to
    /// <c>WithTools</c>) and <see cref="ToResult{T}"/> serializes
    /// <c>structuredContent</c> with them, so the advertised
    /// <c>outputSchema</c> and the payload can't disagree. Enums are camelCase
    /// strings (<c>"email"</c>, <c>"textArea"</c>), matching the persisted
    /// <see cref="FormSchema"/> format, and nulls are written rather than
    /// omitted, because the schema lists nullable record properties as
    /// required.
    /// </summary>
    internal static readonly JsonSerializerOptions ToolJsonOptions = CreateToolJsonOptions();

    private static JsonSerializerOptions CreateToolJsonOptions()
    {
        var options = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
            WriteIndented = false,
        };
        // First matching converter wins; put ours ahead of any default enum handling.
        options.Converters.Insert(0, new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    [McpServerTool(
        Name = BrowserTaskName,
        Title = "Browser task",
        ReadOnly = false,
        Destructive = true,
        Idempotent = false,
        OpenWorld = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(BrowserTaskResult))]
    [Description(
        "Accomplish a free-form task in a real web browser: read or extract information, navigate multi-step flows, " +
        "fill and submit forms, post content. Foragent plans and drives the browser itself; you describe WHAT to do, " +
        "not how. 'allowedHosts' is REQUIRED and bounds every navigation (spec §7.1): list only the hosts the task " +
        "needs (\"example.com\", \"*.example.com\"); use [\"*\"] only when any host is genuinely acceptable. " +
        "Never put passwords or secrets in 'intent' — pass a 'credentialId' from the foragent://credentials resource. " +
        "Runs take tens of seconds to minutes. Returns status (done | failed | incomplete), a summary, an optional " +
        "result value (ask for JSON in the intent if you want structured data), the step count and the URLs visited.")]
    public async Task<CallToolResult> BrowserTaskAsync(
        RequestContext<CallToolRequestParams> request,
        IProgress<ProgressNotificationValue> progress,
        [Description("What to accomplish, in plain language. Include any value you want back.")] string intent,
        [Description("Host patterns the browser may visit: exact (\"bsky.app\"), subdomain wildcard (\"*.example.com\"), or \"*\" for any host.")]
        string[] allowedHosts,
        [Description("Optional absolute http(s) URL to start from. Must be inside allowedHosts.")] string? url = null,
        [Description("Optional credential id (never a value) from the foragent://credentials resource.")] string? credentialId = null,
        [Description("Optional tool-call budget for the planner. Default 60, maximum 150.")] int? maxSteps = null,
        [Description("Optional wall-clock budget in seconds. Default 120, maximum 600.")] int? maxSeconds = null,
        CancellationToken cancellationToken = default)
    {
        var caller = ClaimsCallerContext.From(request.User);
        var (input, error) = BrowserTaskInput.Create(intent, allowedHosts, url, credentialId, maxSteps, maxSeconds);
        if (input is null)
            return Error(error!);

        using var scope = BeginCallerScope(caller, BrowserTaskName);
        // Audit (spec §7.4): capability, allowlist, start host, credential id.
        // Not the intent text, which may carry caller data.
        logger.LogInformation(
            "browser_task for {CallerId}: allowedHosts={AllowedHosts} start={StartHost} credential={CredentialId} budget={MaxSteps}/{MaxSeconds}s",
            caller.CallerId, input.Allowlist.Patterns, input.Url?.Host, input.CredentialId ?? "(none)",
            input.MaxSteps, input.MaxSeconds);

        var outcome = await browserTask.ExecuteAsync(input, new McpTaskInteraction(progress), cancellationToken);
        return ToResult(outcome);
    }

    [McpServerTool(
        Name = LearnFormSchemaName,
        Title = "Learn form schema",
        ReadOnly = true,
        Destructive = false,
        Idempotent = true,
        OpenWorld = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(LearnFormSchemaResult))]
    [Description(
        "Open a web form and learn its structure — fields, types, options, validation and dependencies — WITHOUT " +
        "submitting anything. The schema is saved as a reusable skill and returned for review. Step 1 of " +
        "learn → review → execute: show the schema to whoever owns the data, then call execute_form_batch with " +
        "the returned skillName as schemaRef. 'url' and 'allowedHosts' are required.")]
    public async Task<CallToolResult> LearnFormSchemaAsync(
        RequestContext<CallToolRequestParams> request,
        IProgress<ProgressNotificationValue> progress,
        [Description("Absolute http(s) URL of the page hosting the form.")] string url,
        [Description("Host patterns the browser may visit; must include the form's host.")] string[] allowedHosts,
        [Description("Optional CSS selector for the form when the page has more than one. Defaults to the first <form>.")]
        string? formSelector = null,
        [Description("Optional credential id (never a value) from the foragent://credentials resource.")] string? credentialId = null,
        [Description("Optional skill name to save the schema under. Defaults to sites/{host}/forms/{slug}.")] string? skillName = null,
        [Description("Optional description of what the form is for; stored with the schema.")] string? intent = null,
        CancellationToken cancellationToken = default)
    {
        var caller = ClaimsCallerContext.From(request.User);
        var (input, error) = LearnFormSchemaInput.Create(url, allowedHosts, formSelector, credentialId, skillName, intent);
        if (input is null)
            return Error(error!);

        using var scope = BeginCallerScope(caller, LearnFormSchemaName);
        logger.LogInformation(
            "learn_form_schema for {CallerId}: url={Url} allowedHosts={AllowedHosts} credential={CredentialId}",
            caller.CallerId, LogSafe.Url(input.Url), input.Allowlist.Patterns, input.CredentialId ?? "(none)");

        var outcome = await learnFormSchema.ExecuteAsync(input, new McpTaskInteraction(progress), cancellationToken);
        return ToResult(outcome);
    }

    [McpServerTool(
        Name = ExecuteFormBatchName,
        Title = "Execute form batch",
        ReadOnly = false,
        Destructive = true,
        Idempotent = false,
        OpenWorld = true,
        UseStructuredContent = true,
        OutputSchemaType = typeof(FormBatchResult))]
    [Description(
        "Submit a batch of rows to a web form learned by learn_form_schema. Each row is an object keyed by the " +
        "schema's field names. Pass exactly one of 'schemaRef' (the skillName learn_form_schema returned) or an " +
        "inline 'schema'. 'rows' and 'allowedHosts' are required. Default mode 'abort-on-first' stops at the first " +
        "failed row; 'continue' attempts every row. Reports per-row progress and returns each row's outcome, so a " +
        "partial batch shows exactly which rows were submitted. Submissions are real and usually irreversible.")]
    public async Task<CallToolResult> ExecuteFormBatchAsync(
        RequestContext<CallToolRequestParams> request,
        IProgress<ProgressNotificationValue> progress,
        [Description("Rows to submit. Each row is an object of fieldName → value (string, number or boolean), e.g. {\"email\":\"a@example.com\",\"subscribe\":true}.")]
        JsonElement[] rows,
        [Description("Host patterns the browser may visit; must include the form's host.")] string[] allowedHosts,
        [Description("Skill name of a schema saved by learn_form_schema (e.g. sites/example-com/forms/contact).")] string? schemaRef = null,
        [Description("Inline FormSchema object, as returned by learn_form_schema. Use instead of schemaRef.")] JsonElement? schema = null,
        [Description("Optional credential id (never a value) from the foragent://credentials resource.")] string? credentialId = null,
        [Description("'abort-on-first' (default) or 'continue'.")] string? mode = null,
        [Description("Optional CSS selector that appears only after a successful submit; the most reliable success signal.")]
        string? successIndicator = null,
        CancellationToken cancellationToken = default)
    {
        var caller = ClaimsCallerContext.From(request.User);
        var (input, error) = ExecuteFormBatchInput.Create(
            schemaRef, schema, rows, allowedHosts, credentialId, mode, successIndicator);
        if (input is null)
            return Error(error!);

        using var scope = BeginCallerScope(caller, ExecuteFormBatchName);
        // Field values are never logged (spec §7.4) — row count only.
        logger.LogInformation(
            "execute_form_batch for {CallerId}: schema={Schema} rows={RowCount} mode={Mode} allowedHosts={AllowedHosts} credential={CredentialId}",
            caller.CallerId, input.SchemaRef ?? "(inline)", input.Rows.Count, input.Mode,
            input.Allowlist.Patterns, input.CredentialId ?? "(none)");

        var outcome = await executeFormBatch.ExecuteAsync(input, new McpTaskInteraction(progress), cancellationToken);
        return ToResult(outcome);
    }

    private IDisposable? BeginCallerScope(ICallerContext caller, string tool) =>
        logger.BeginScope(new Dictionary<string, object>
        {
            ["CallerId"] = caller.CallerId,
            ["TenantId"] = caller.TenantId,
            ["Tool"] = tool
        });

    internal static CallToolResult ToResult<T>(CapabilityOutcome<T> outcome) where T : class
    {
        if (outcome.IsError)
            return Error(outcome.Error!);

        var element = JsonSerializer.SerializeToElement(outcome.Value, ToolJsonOptions);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = element.GetRawText() }],
            StructuredContent = element
        };
    }

    private static CallToolResult Error(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }]
    };
}
