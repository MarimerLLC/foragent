using Microsoft.Extensions.Options;

namespace Foragent.Credentials;

/// <summary>
/// Reads credentials from <see cref="InMemoryCredentialBrokerOptions"/> —
/// typically bound from a <c>Credentials</c> config section, which in dev is
/// populated via user-secrets (never appsettings.json). Spec §6.3 marks this
/// as dev/test only; production deployments plug in a k8s-secrets or vault
/// broker instead.
/// </summary>
public sealed class InMemoryCredentialBroker(
    IOptionsMonitor<InMemoryCredentialBrokerOptions> options) : ICredentialBroker, ICredentialCatalog
{
    public Task<IReadOnlyList<CredentialDescriptor>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<CredentialDescriptor> list = [.. options.CurrentValue.Credentials
            .Where(kvp => IsConfigured(kvp.Value) && IsVisibleTo(kvp.Value, tenantId))
            .OrderBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select(kvp => new CredentialDescriptor(kvp.Key, kvp.Value.Kind))];
        return Task.FromResult(list);
    }

    public Task<CredentialReference> ResolveAsync(
        string tenantId, string credentialId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = options.CurrentValue;
        // Another tenant's id answers exactly like an unknown one (spec §7.5).
        if (!snapshot.Credentials.TryGetValue(credentialId, out var entry)
            || !IsConfigured(entry)
            || !IsVisibleTo(entry, tenantId))
            throw new CredentialNotFoundException(credentialId);

        // Config binding is text-native (appsettings / user-secrets / env vars
        // all hand us strings). CredentialReference is byte-shaped for backend
        // generality — k8s Secrets and cert stores are byte-native — so UTF-8
        // encode at the boundary here rather than pushing encoding into every
        // consumer.
        return Task.FromResult(CredentialReference.FromText(
            credentialId,
            entry.Kind,
            entry.Values,
            [.. entry.Hosts.SelectMany(CredentialTenancy.SplitList)],
            [.. entry.Tenants.SelectMany(CredentialTenancy.SplitList)]));
    }

    private static bool IsVisibleTo(InMemoryCredentialEntry entry, string tenantId) =>
        CredentialTenancy.IsVisibleTo(entry.Tenants.SelectMany(CredentialTenancy.SplitList), tenantId);

    /// <summary>
    /// An entry with no non-empty value isn't a usable credential. Config
    /// templates (docker-compose's <c>${VAR:-}</c>) create such entries when
    /// the operator leaves the variables unset; listing them would invite
    /// callers to pass an id that can't authenticate.
    /// </summary>
    private static bool IsConfigured(InMemoryCredentialEntry entry) =>
        entry.Values.Values.Any(v => !string.IsNullOrEmpty(v));
}

public sealed class InMemoryCredentialBrokerOptions
{
    /// <summary>Keyed by the credential id a caller passes to the broker.</summary>
    public Dictionary<string, InMemoryCredentialEntry> Credentials { get; init; } = new();
}

public sealed class InMemoryCredentialEntry
{
    public string Kind { get; init; } = "username-password";
    public Dictionary<string, string> Values { get; init; } = new();

    /// <summary>
    /// Host patterns the credential may be typed into (<c>Credentials:{id}:Hosts</c>,
    /// comma-separated or an array). See <see cref="CredentialReference.AllowedHosts"/>.
    /// </summary>
    public List<string> Hosts { get; init; } = [];

    /// <summary>
    /// The tenants the credential belongs to (<c>Credentials:{id}:Tenants</c>,
    /// comma-separated or an array): only they can resolve or list it. Empty
    /// means no one. See <see cref="CredentialReference.AllowedTenants"/>.
    /// </summary>
    public List<string> Tenants { get; init; } = [];
}
