using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Foragent.Credentials.Kubernetes;

/// <summary>
/// Credentials from Kubernetes Secrets (spec §6.3): every Secret in
/// <see cref="KubernetesCredentialBrokerOptions.Namespace"/> labelled
/// <c>foragent.dev/credential=true</c>. Read-only: Foragent's service account
/// needs only <c>get</c> and <c>list</c> there; credentials are added out of
/// band with the operator's own secrets workflow (spec §6.4).
/// </summary>
/// <remarks>
/// <para>
/// A Secret's <c>data</c> keys are the credential's fields; its annotations
/// carry the rest: <c>foragent.dev/id</c> (defaults to the Secret's name;
/// may contain slashes), <c>foragent.dev/kind</c> (default
/// <c>username-password</c>), <c>foragent.dev/hosts</c> and
/// <c>foragent.dev/tenants</c> (comma-separated). The tenants are the
/// credential's namespace (spec §7.5, <see cref="CredentialTenancy"/>): a
/// Secret without them is visible to no one.
/// </para>
/// <para>
/// The list is cached for <see cref="KubernetesCredentialBrokerOptions.RefreshInterval"/>,
/// so a new or rotated Secret is picked up within that time. A failed refresh
/// keeps serving the previous list (and tries again on the next call); a
/// failure before the first successful list propagates.
/// </para>
/// </remarks>
public sealed class KubernetesSecretsCredentialBroker : ICredentialBroker, ICredentialCatalog
{
    public const string CredentialLabel = "foragent.dev/credential";
    public const string IdAnnotation = "foragent.dev/id";
    public const string KindAnnotation = "foragent.dev/kind";
    public const string HostsAnnotation = "foragent.dev/hosts";
    public const string TenantsAnnotation = "foragent.dev/tenants";

    private readonly ISecretSource _source;
    private readonly KubernetesCredentialBrokerOptions _options;
    private readonly ILogger<KubernetesSecretsCredentialBroker> _logger;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private Snapshot? _snapshot;

    internal KubernetesSecretsCredentialBroker(
        ISecretSource source,
        IOptions<KubernetesCredentialBrokerOptions> options,
        ILogger<KubernetesSecretsCredentialBroker> logger,
        TimeProvider? time = null)
    {
        _source = source;
        _options = options.Value;
        if (string.IsNullOrWhiteSpace(_options.Namespace))
            throw new InvalidOperationException(
                $"{KubernetesCredentialBrokerOptions.SectionName}:Namespace is required for the Kubernetes credential broker.");
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<CredentialReference> ResolveAsync(
        string tenantId, string credentialId, CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken);
        // Another tenant's id answers exactly like an unknown one (spec §7.5).
        if (!snapshot.Entries.TryGetValue(credentialId, out var entry)
            || !CredentialTenancy.IsVisibleTo(entry.Tenants, tenantId))
            throw new CredentialNotFoundException(credentialId);

        return new CredentialReference(
            entry.Id,
            entry.Kind,
            entry.Values.ToDictionary(kvp => kvp.Key, kvp => (ReadOnlyMemory<byte>)kvp.Value, StringComparer.Ordinal),
            entry.Hosts,
            entry.Tenants);
    }

    public async Task<IReadOnlyList<CredentialDescriptor>> ListAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        var snapshot = await GetSnapshotAsync(cancellationToken);
        return [.. snapshot.Entries.Values
            .Where(e => CredentialTenancy.IsVisibleTo(e.Tenants, tenantId))
            .OrderBy(e => e.Id, StringComparer.Ordinal)
            .Select(e => new CredentialDescriptor(e.Id, e.Kind))];
    }

    private async Task<Snapshot> GetSnapshotAsync(CancellationToken cancellationToken)
    {
        var current = _snapshot;
        if (current is not null && !IsStale(current))
            return current;

        await _refresh.WaitAsync(cancellationToken);
        try
        {
            current = _snapshot;
            if (current is not null && !IsStale(current))
                return current;
            try
            {
                var secrets = await _source.ListAsync(_options.Namespace!, $"{CredentialLabel}=true", cancellationToken);
                var fresh = new Snapshot(Build(secrets), _time.GetUtcNow());
                _snapshot = fresh;
                return fresh;
            }
            catch (Exception ex) when (current is not null && ex is not OperationCanceledException)
            {
                // Keep serving what we had; try again on the next call. The
                // exception names the namespace and status only.
                _logger.LogWarning("Could not refresh credentials from namespace {Namespace} ({Error}); using the list from {FetchedAt:O}",
                    _options.Namespace, ex.Message, current.FetchedAt);
                return current;
            }
        }
        finally
        {
            _refresh.Release();
        }
    }

    private bool IsStale(Snapshot snapshot) => _time.GetUtcNow() - snapshot.FetchedAt >= _options.RefreshInterval;

    private Dictionary<string, Entry> Build(IReadOnlyList<SecretRecord> secrets)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (var secret in secrets.OrderBy(s => s.Name, StringComparer.Ordinal))
        {
            var id = secret.Annotation(IdAnnotation)?.Trim() is { Length: > 0 } annotated ? annotated : secret.Name;
            // Like the in-memory broker: a Secret with no non-empty value
            // can't authenticate, so it isn't offered.
            var values = secret.Data.Where(kvp => kvp.Value is { Length: > 0 })
                .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.Ordinal);
            if (values.Count == 0)
                continue;
            if (entries.TryGetValue(id, out var first))
            {
                _logger.LogWarning("Credential id {CredentialId} is defined by Secrets {Kept} and {Ignored}; ignoring the second",
                    id, first.SecretName, secret.Name);
                continue;
            }
            entries[id] = new Entry(
                id,
                secret.Name,
                secret.Annotation(KindAnnotation)?.Trim() is { Length: > 0 } kind ? kind : "username-password",
                values,
                [.. CredentialTenancy.SplitList(secret.Annotation(HostsAnnotation))],
                [.. CredentialTenancy.SplitList(secret.Annotation(TenantsAnnotation))]);
        }
        return entries;
    }

    private sealed record Snapshot(IReadOnlyDictionary<string, Entry> Entries, DateTimeOffset FetchedAt);

    /// <summary>Not a record: its <see cref="Values"/> are secret.</summary>
    private sealed class Entry(
        string id, string secretName, string kind, IReadOnlyDictionary<string, byte[]> values,
        IReadOnlyList<string> hosts, IReadOnlyList<string> tenants)
    {
        public string Id { get; } = id;
        public string SecretName { get; } = secretName;
        public string Kind { get; } = kind;
        public IReadOnlyDictionary<string, byte[]> Values { get; } = values;
        public IReadOnlyList<string> Hosts { get; } = hosts;
        public IReadOnlyList<string> Tenants { get; } = tenants;
        public override string ToString() => $"Entry(Id={Id})";
    }
}

/// <summary>Kubernetes credential broker settings. Config section <c>ForagentCredentials:Kubernetes</c>.</summary>
public sealed class KubernetesCredentialBrokerOptions
{
    public const string SectionName = "ForagentCredentials:Kubernetes";

    /// <summary>The namespace holding the credential Secrets. Required.</summary>
    public string? Namespace { get; set; }

    /// <summary>How long the Secret list is reused before it is listed again.</summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromSeconds(30);
}
