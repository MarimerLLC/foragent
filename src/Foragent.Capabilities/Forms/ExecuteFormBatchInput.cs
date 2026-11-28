using System.Text.Json;
using Foragent.Capabilities.BrowserTask;
using Foragent.Capabilities.Confirmation;

namespace Foragent.Capabilities.Forms;

/// <summary>
/// Validated input for <c>execute_form_batch</c> (spec §5.2, phase 3 of §5.5).
/// Exactly one of <see cref="SchemaRef"/> (a skill name written by
/// <c>learn_form_schema</c>) and <see cref="InlineSchema"/> is set.
/// </summary>
public sealed record ExecuteFormBatchInput
{
    private ExecuteFormBatchInput(
        string? schemaRef,
        FormSchema? inlineSchema,
        IReadOnlyList<IReadOnlyDictionary<string, string>> rows,
        HostAllowlist allowlist,
        string? credentialId,
        ExecuteFormBatchMode mode,
        string? successIndicator,
        ConfirmPolicy confirm,
        string? sessionRef)
    {
        Confirm = confirm;
        SessionRef = sessionRef;
        SchemaRef = schemaRef;
        InlineSchema = inlineSchema;
        Rows = rows;
        Allowlist = allowlist;
        CredentialId = credentialId;
        Mode = mode;
        SuccessIndicator = successIndicator;
    }

    public string? SchemaRef { get; }

    public FormSchema? InlineSchema { get; }

    /// <summary>Rows keyed by field name, with values normalised to strings.</summary>
    public IReadOnlyList<IReadOnlyDictionary<string, string>> Rows { get; }

    public HostAllowlist Allowlist { get; }

    public string? CredentialId { get; }

    /// <summary>Default <see cref="ExecuteFormBatchMode.AbortOnFirst"/> (spec open question #8).</summary>
    public ExecuteFormBatchMode Mode { get; }

    /// <summary>Optional CSS selector that signals a successful submission.</summary>
    public string? SuccessIndicator { get; }

    /// <summary>Whether to ask the human once before the first row is submitted (spec §5.7 item 3).</summary>
    public ConfirmPolicy Confirm { get; }

    /// <summary>Optional ref of a saved session state to resume from (a suspended result's <c>sessionRef</c>).</summary>
    public string? SessionRef { get; }

    /// <summary>The same input with a different confirmation policy.</summary>
    public ExecuteFormBatchInput WithConfirm(ConfirmPolicy confirm) =>
        new(SchemaRef, InlineSchema, Rows, Allowlist, CredentialId, Mode, SuccessIndicator, confirm, SessionRef);

    /// <summary>
    /// Validates the raw arguments. <paramref name="schema"/> is the inline
    /// <see cref="FormSchema"/> as JSON (deserialised with
    /// <see cref="FormSchema.SerializerOptions"/>, so enum casing matches what
    /// <c>learn_form_schema</c> returns).
    /// </summary>
    public static (ExecuteFormBatchInput? Input, string? Error) Create(
        string? schemaRef,
        JsonElement? schema,
        IReadOnlyList<JsonElement>? rows,
        IReadOnlyList<string>? allowedHosts,
        string? credentialId = null,
        string? mode = null,
        string? successIndicator = null,
        string? confirm = null,
        string? sessionRef = null)
    {
        schemaRef = string.IsNullOrWhiteSpace(schemaRef) ? null : schemaRef.Trim();

        FormSchema? inlineSchema = null;
        if (schema is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } s)
        {
            if (s.ValueKind != JsonValueKind.Object)
                return Fail("Inline 'schema' must be a JSON object (a FormSchema from learn_form_schema).");
            try
            {
                inlineSchema = s.Deserialize<FormSchema>(FormSchema.SerializerOptions);
            }
            catch (JsonException ex)
            {
                return Fail($"Inline 'schema' is not a valid FormSchema: {ex.Message}");
            }
            if (inlineSchema is null || string.IsNullOrWhiteSpace(inlineSchema.Url) || inlineSchema.Fields is null)
                return Fail("Inline 'schema' is not a valid FormSchema: 'url' and 'fields' are required.");
        }

        if (schemaRef is null && inlineSchema is null)
            return Fail("Provide either 'schemaRef' (a skill name from learn_form_schema) or inline 'schema'.");
        if (schemaRef is not null && inlineSchema is not null)
            return Fail("Provide only one of 'schemaRef' or 'schema', not both.");
        if (rows is null || rows.Count == 0)
            return Fail("Missing 'rows' — must be a non-empty array of objects keyed by field name.");
        if (allowedHosts is null || allowedHosts.Count == 0)
            return Fail("Missing 'allowedHosts' — execute_form_batch requires an explicit allowlist (spec §7.1).");

        HostAllowlist allowlist;
        try
        {
            allowlist = HostAllowlist.Parse(allowedHosts);
        }
        catch (ArgumentException ex)
        {
            return Fail(ex.Message);
        }

        var parsedMode = (mode?.Trim().ToLowerInvariant()) switch
        {
            null or "" or "abort-on-first" => ExecuteFormBatchMode.AbortOnFirst,
            "continue" => ExecuteFormBatchMode.Continue,
            _ => (ExecuteFormBatchMode?)null
        };
        if (parsedMode is null)
            return Fail($"Unknown 'mode' '{mode}'. Valid values: 'abort-on-first' (default), 'continue'.");

        var (policy, confirmError) = ConfirmPolicyParser.Parse(confirm);
        if (policy is null)
            return Fail(confirmError!);

        if (inlineSchema is not null &&
            (!Uri.TryCreate(inlineSchema.Url, UriKind.Absolute, out var schemaUrl) || !allowlist.IsAllowed(schemaUrl)))
            return Fail($"Inline schema URL '{inlineSchema.Url}' is not in the allowlist.");

        var normalised = new List<IReadOnlyDictionary<string, string>>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            // Rows arrive as raw JSON so a null, string or number row gets a
            // row-indexed message here instead of a generic binding failure.
            if (rows[i].ValueKind != JsonValueKind.Object)
                return Fail($"Row {i} is not an object (got {Describe(rows[i].ValueKind)}). Each row must be an object of fieldName → value.");

            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in rows[i].EnumerateObject())
            {
                var value = property.Value;
                dict[property.Name] = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString() ?? string.Empty,
                    JsonValueKind.Number => value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                    _ => value.GetRawText()
                };
            }
            normalised.Add(dict);
        }

        return (new ExecuteFormBatchInput(
            schemaRef,
            inlineSchema,
            normalised,
            allowlist,
            string.IsNullOrWhiteSpace(credentialId) ? null : credentialId.Trim(),
            parsedMode.Value,
            string.IsNullOrWhiteSpace(successIndicator) ? null : successIndicator.Trim(),
            policy.Value,
            string.IsNullOrWhiteSpace(sessionRef) ? null : sessionRef.Trim()), null);
    }

    private static (ExecuteFormBatchInput?, string?) Fail(string message) => (null, message);

    private static string Describe(JsonValueKind kind) => kind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => "null",
        JsonValueKind.Array => "an array",
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        _ => "a boolean"
    };
}

public enum ExecuteFormBatchMode
{
    AbortOnFirst,
    Continue
}
