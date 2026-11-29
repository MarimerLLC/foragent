using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Foragent.Agent.Auth;
using Foragent.Credentials;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RockBot.Host;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Foragent's MCP resources: the credential-id catalog (spec §6.4) and the
/// learned site knowledge (spec §5.6) — primers, learned skills and form
/// schemas under <c>sites/</c>. Everything here is read-only; credential
/// <em>values</em> are never exposed.
/// </summary>
[McpServerResourceType]
internal sealed class ForagentResources(ICredentialCatalog credentials, ISkillStore skills)
{
    public const string CredentialsUri = "foragent://credentials";
    public const string SkillsUri = "foragent://skills";
    public const string SkillUriTemplate = "foragent://skills/{+name}";
    public const string SchemaUriTemplate = "foragent://schemas/{+name}";

    private const string SitePrefix = "sites/";
    private const string SchemaFile = "schema.json";

    [McpServerResource(UriTemplate = CredentialsUri, Name = "credentials", Title = "Credential ids", MimeType = "application/json")]
    [Description(
        "The credential ids Foragent can use, with their kind (e.g. username-password). Ids and kinds only — " +
        "never values. Pass an id as credentialId; if the site you need has no credential, ask the user to add one.")]
    public async Task<string> ListCredentialsAsync(
        RequestContext<ReadResourceRequestParams> request, CancellationToken cancellationToken)
    {
        // Only the caller's own namespace (spec §7.5): the tenant comes from
        // the authenticated key, never from the request.
        var caller = ClaimsCallerContext.From(request.User);
        var list = await credentials.ListAsync(caller.TenantId, cancellationToken);
        return JsonSerializer.Serialize(
            new CredentialCatalogDocument([.. list.Select(c => new CredentialCatalogEntry(c.Id, c.Kind))]),
            ForagentTools.ToolJsonOptions);
    }

    [McpServerResource(UriTemplate = SkillsUri, Name = "skills", Title = "Site skills", MimeType = "application/json")]
    [Description(
        "What Foragent has learned about sites: operator primers, skills learned from past tasks, and form schemas " +
        "saved by learn_form_schema. Form schemas (hasSchema=true) can be passed to execute_form_batch as schemaRef.")]
    public async Task<string> ListSkillsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var all = await skills.ListAsync();
        var entries = all
            .Where(s => s.Name.StartsWith(SitePrefix, StringComparison.Ordinal))
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new SkillCatalogEntry(
                s.Name,
                s.Summary,
                s.Manifest?.Any(r => r.Filename == SchemaFile) == true,
                $"foragent://skills/{s.Name}"))
            .ToList();
        return JsonSerializer.Serialize(new SkillCatalogDocument(entries), ForagentTools.ToolJsonOptions);
    }

    [McpServerResource(UriTemplate = SkillUriTemplate, Name = "skill", Title = "Site skill", MimeType = "text/markdown")]
    [Description("One site skill's markdown content, by name (e.g. sites/bsky-app/login).")]
    public async Task<string> ReadSkillAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var skill = IsSiteSkill(name) ? await skills.GetAsync(name) : null;
        return skill?.Content
            ?? throw new McpException($"No site skill named '{name}'.");
    }

    [McpServerResource(UriTemplate = SchemaUriTemplate, Name = "form-schema", Title = "Form schema", MimeType = "application/json")]
    [Description("A form schema saved by learn_form_schema, by skill name (e.g. sites/example-com/forms/contact).")]
    public async Task<string> ReadSchemaAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var content = IsSiteSkill(name) ? await skills.GetResourceAsync(name, SchemaFile) : null;
        return content
            ?? throw new McpException($"No form schema saved under '{name}'.");
    }

    // Only site knowledge is exposed; anything else in the store (dream
    // bookkeeping, future internal skills) stays private.
    private static bool IsSiteSkill(string name) =>
        name.StartsWith(SitePrefix, StringComparison.Ordinal) && !name.Contains("..", StringComparison.Ordinal);

    private sealed record CredentialCatalogDocument(
        [property: JsonPropertyName("credentials")] IReadOnlyList<CredentialCatalogEntry> Credentials);

    private sealed record CredentialCatalogEntry(
        [property: JsonPropertyName("id")] string Id,
        [property: JsonPropertyName("kind")] string Kind);

    private sealed record SkillCatalogDocument(
        [property: JsonPropertyName("skills")] IReadOnlyList<SkillCatalogEntry> Skills);

    private sealed record SkillCatalogEntry(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("summary")] string Summary,
        [property: JsonPropertyName("hasSchema")] bool HasSchema,
        [property: JsonPropertyName("uri")] string Uri);
}
