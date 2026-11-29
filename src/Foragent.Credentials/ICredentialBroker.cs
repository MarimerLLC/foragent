namespace Foragent.Credentials;

/// <summary>
/// Resolves credential identifiers to credential values inside the Foragent
/// process. The calling agent passes only the identifier across the MCP
/// boundary (spec §6.2); <see cref="ResolveAsync"/> produces the material that
/// actually unlocks a browser session.
/// </summary>
/// <remarks>
/// <para>
/// Resolution is scoped to a tenant (spec §7.5): a credential is visible only
/// to the tenants the operator bound it to (<see cref="CredentialReference.AllowedTenants"/>).
/// The tenant id comes from the authenticated MCP caller, never from tool
/// arguments. An id outside the caller's namespace is answered exactly like
/// an unknown id, so a caller can't probe which ids other tenants have.
/// </para>
/// <para>
/// Implementations MUST NOT log credential contents or surface them in
/// exception messages. Callers (Foragent capabilities) MUST NOT log
/// <see cref="CredentialReference.Values"/> or include them in tool results.
/// </para>
/// </remarks>
public interface ICredentialBroker
{
    /// <summary>
    /// Resolves a credential identifier for <paramref name="tenantId"/>.
    /// Throws <see cref="CredentialNotFoundException"/> if no credential with
    /// that id is configured, or it isn't bound to that tenant.
    /// </summary>
    Task<CredentialReference> ResolveAsync(
        string tenantId,
        string credentialId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Thrown when <see cref="ICredentialBroker.ResolveAsync"/> cannot find a
/// credential with the requested id in the caller's namespace. Carries the id
/// but never any credential material, and reads the same whether the id is
/// unknown or belongs to another tenant.
/// </summary>
public sealed class CredentialNotFoundException(string credentialId)
    : Exception($"No credential configured with id '{credentialId}'.")
{
    public string CredentialId { get; } = credentialId;
}
