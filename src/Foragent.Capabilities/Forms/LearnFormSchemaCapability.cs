using System.Text;
using System.Text.Json.Serialization;
using Foragent.Browser;
using Foragent.Credentials;
using Microsoft.Extensions.Logging;
using RockBot.Host;

namespace Foragent.Capabilities.Forms;

/// <summary>
/// Phase-1 of the learn → review → execute flow (spec §5.5). Navigates to a
/// form, scans it deterministically, runs one LLM pass to infer dependencies
/// and compose a short note, persists the schema alongside a markdown primer
/// as a <see cref="Skill"/> + <see cref="SkillResourceType.JsonSchema"/>
/// resource, and returns the schema inline for caller review.
///
/// Scope cuts for step 8 (spec §9.1 step 8): file uploads and multi-step
/// wizards are out of scope. A single static form per call.
/// </summary>
public sealed class LearnFormSchemaCapability(
    IBrowserSessionFactory browserFactory,
    ICredentialBroker credentialBroker,
    FormSchemaEnricher enricher,
    ISkillStore skillStore,
    IStorageStateStore savedSessions,
    ILogger<LearnFormSchemaCapability> logger)
{
    public async Task<CapabilityOutcome<LearnFormSchemaResult>> ExecuteAsync(
        LearnFormSchemaInput input,
        ICallerContext caller,
        ITaskInteraction interaction,
        CancellationToken ct)
    {
        // A form behind a login is reached with the session an earlier
        // browser_task signed in with under the same credentialId (spec §6.5).
        // The credential itself is only resolved to fail fast on an unknown id:
        // this tool never logs in or hands over the browser.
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

        var storageState = input.CredentialId is null
            ? null
            : await SavedSessionLoader.TryLoadAsync(savedSessions, caller, input.CredentialId, logger, ct);

        FormSchema schema;
        try
        {
            await interaction.ReportProgressAsync($"Opening {input.Url.Host}", cancellationToken: ct);
            await using var session = await browserFactory.CreateSessionAsync(input.Allowlist.IsAllowed, storageState, ct);
            await using var page = await session.OpenPageAsync(input.Url, ct);

            var selector = string.IsNullOrWhiteSpace(input.FormSelector) ? "form" : input.FormSelector!;
            try
            {
                await page.WaitForSelectorAsync(selector, TimeSpan.FromSeconds(15), ct);
            }
            catch (TimeoutException)
            {
                return Fail($"No form matching '{selector}' appeared within 15s.");
            }

            await interaction.ReportProgressAsync("Scanning form", cancellationToken: ct);
            var scan = await page.ScanFormAsync(input.FormSelector, ct);
            if (scan is null)
                return Fail($"No form matching '{selector}' was found on {input.Url}.");
            if (scan.Fields.Count == 0)
                return Fail($"The form at {input.Url} had no recognizable input fields.");

            var deterministic = FormSchemaMapper.Map(scan);
            await interaction.ReportProgressAsync("Inferring field dependencies", cancellationToken: ct);
            schema = await enricher.EnrichAsync(deterministic, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "learn_form_schema failed for {Url}", LogSafe.Url(input.Url));
            return Fail($"Form scan failed: {ex.Message}");
        }

        var skillName = input.SkillName ?? DeriveSkillName(input.Url, input.Intent);
        try
        {
            await PersistAsync(skillName, schema, input.Intent, ct);
            logger.LogInformation("Persisted form schema '{SkillName}' ({FieldCount} fields).", skillName, schema.Fields.Count);
        }
        catch (Exception ex)
        {
            // Persistence failure shouldn't fail the task — the schema still
            // goes back inline and the caller can retry. Log for the operator.
            logger.LogWarning(ex, "Failed to persist skill '{SkillName}'; returning schema inline anyway.", skillName);
        }

        return new LearnFormSchemaResult("done", skillName, schema);
    }

    private static CapabilityOutcome<LearnFormSchemaResult> Fail(string error) =>
        CapabilityOutcome<LearnFormSchemaResult>.Fail(error);

    private async Task PersistAsync(string skillName, FormSchema schema, string? intent, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var existing = await skillStore.GetAsync(skillName);
        var now = DateTimeOffset.UtcNow;

        var skill = new Skill(
            Name: skillName,
            Summary: BuildSummary(schema, intent),
            Content: BuildPrimer(schema, intent),
            CreatedAt: existing?.CreatedAt ?? now,
            UpdatedAt: existing is null ? null : now,
            LastUsedAt: now,
            SeeAlso: existing?.SeeAlso,
            Manifest: null);

        var resource = new SkillResourceInput(
            Filename: "schema.json",
            Type: SkillResourceType.JsonSchema,
            Description: "Typed form schema — fields, types, options, validation, dependencies.",
            Content: schema.Serialize());

        await skillStore.SaveAsync(skill, [resource]);
    }

    private static string BuildSummary(FormSchema schema, string? intent)
    {
        var uri = new Uri(schema.Url);
        var host = uri.Host;
        var prefix = string.IsNullOrWhiteSpace(intent) ? $"Form on {host}" : intent!.Trim();
        if (prefix.Length > 120) prefix = prefix[..120];
        return $"{prefix} — {schema.Fields.Count} fields.";
    }

    private static string BuildPrimer(FormSchema schema, string? intent)
    {
        var sb = new StringBuilder();
        sb.Append("# Form: ").AppendLine(schema.Url);
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(intent))
        {
            sb.AppendLine(intent!.Trim());
            sb.AppendLine();
        }
        sb.Append("Form selector: `").Append(schema.FormSelector ?? "form").AppendLine("`");
        if (!string.IsNullOrWhiteSpace(schema.SubmitSelector))
            sb.Append("Submit selector: `").Append(schema.SubmitSelector).AppendLine("`");
        sb.AppendLine();
        sb.AppendLine("## Fields");
        sb.AppendLine();
        foreach (var f in schema.Fields)
        {
            sb.Append("- **").Append(f.Name).Append("** (`").Append(f.Type).Append("`");
            if (f.Required) sb.Append(", required");
            sb.Append(") — selector `").Append(f.Selector).Append('`');
            if (!string.IsNullOrWhiteSpace(f.Label))
                sb.Append(" — label: ").Append(f.Label);
            if (f.Options is { Count: > 0 })
                sb.Append(" — options: ").Append(string.Join(", ", f.Options.Select(o => o.Label ?? o.Value)));
            if (f.DependsOn is { Count: > 0 })
                sb.Append(" — depends on: ").Append(string.Join(", ", f.DependsOn));
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(schema.Notes))
        {
            sb.AppendLine();
            sb.AppendLine("## Notes");
            sb.AppendLine();
            sb.AppendLine(schema.Notes);
        }

        sb.AppendLine();
        sb.AppendLine("The typed schema lives in the `schema.json` resource attached to this skill — that is the file `execute_form_batch` consumes.");
        return sb.ToString();
    }

    private static string DeriveSkillName(Uri url, string? intent)
    {
        var host = SkillNaming.SanitizeHost(url.Host.ToLowerInvariant());
        var slug = string.IsNullOrWhiteSpace(intent)
            ? SlugFromPath(url.AbsolutePath)
            : Slugify(intent!);
        if (string.IsNullOrEmpty(slug))
            slug = "form";
        return $"sites/{host}/forms/{slug}";
    }

    private static string SlugFromPath(string path)
    {
        var trimmed = path.Trim('/');
        if (string.IsNullOrEmpty(trimmed))
            return "root";
        return Slugify(trimmed);
    }

    private static string Slugify(string text)
    {
        var sb = new StringBuilder(capacity: Math.Min(text.Length, 48));
        var lastDash = true;
        foreach (var ch in text.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && sb.Length < 48)
            {
                sb.Append('-');
                lastDash = true;
            }
            if (sb.Length >= 48) break;
        }
        return sb.ToString().Trim('-');
    }
}

/// <summary>
/// Outcome of <c>learn_form_schema</c>: the typed schema for caller review
/// plus the skill name it was persisted under (pass it to
/// <c>execute_form_batch</c> as <c>schemaRef</c>).
/// </summary>
public sealed record LearnFormSchemaResult(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("skillName")] string SkillName,
    [property: JsonPropertyName("schema")] FormSchema Schema);
