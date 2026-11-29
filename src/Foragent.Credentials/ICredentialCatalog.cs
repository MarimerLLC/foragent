namespace Foragent.Credentials;

/// <summary>
/// Lists the credential ids a broker can resolve for a tenant, without their
/// values (spec §6.4). Lets a caller say "I'd need a Bluesky credential and
/// none is configured" instead of guessing ids. Served as an MCP resource.
/// </summary>
public interface ICredentialCatalog
{
    /// <summary>
    /// Returns id + kind for every credential visible to <paramref name="tenantId"/>
    /// (the same set <see cref="ICredentialBroker.ResolveAsync"/> resolves for it).
    /// Never values, never another tenant's ids.
    /// </summary>
    Task<IReadOnlyList<CredentialDescriptor>> ListAsync(string tenantId, CancellationToken cancellationToken = default);
}

/// <summary>
/// A credential's public face: its id and kind. Deliberately carries no
/// secret material, so it is safe to serialize to callers.
/// </summary>
public sealed record CredentialDescriptor(string Id, string Kind);
