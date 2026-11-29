using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Foragent.Credentials.Kubernetes;

/// <summary>
/// Saved browser sessions (spec §6.5) as Kubernetes Secrets: one per tenant
/// and credential id in <see cref="KubernetesSessionStoreOptions.Namespace"/>,
/// a namespace of their own so Foragent's write access there never reaches
/// the credential Secrets.
/// </summary>
/// <remarks>
/// <para>
/// The Secret is named <c>session-</c> + <see cref="StorageStateKey.For"/>, so
/// neither the tenant nor the id is in the name. Its annotations name the
/// tenant and credential id, and a load checks them, so a Secret copied onto
/// another tenant's name reads as nothing. The state is in <c>data.state</c>,
/// not additionally encrypted: it is the same class as the credential Secrets
/// and protected the same way (RBAC, and etcd encryption at rest if the
/// cluster enables it).
/// </para>
/// <para>
/// A state larger than <see cref="MaxStateBytes"/> isn't saved (a Secret is
/// capped at 1 MiB); the planner logs in again next time. A save that loses
/// a race with another save retries once.
/// </para>
/// </remarks>
public sealed class KubernetesSecretStorageStateStore : IStorageStateStore
{
    public const string SessionLabel = "foragent.dev/session";
    public const string TenantAnnotation = "foragent.dev/tenant";
    public const string CredentialIdAnnotation = "foragent.dev/credential-id";
    public const string SavedAtAnnotation = "foragent.dev/saved-at";
    public const string StateKey = "state";

    /// <summary>Below the 1 MiB Secret limit, leaving room for metadata.</summary>
    public const int MaxStateBytes = 900 * 1024;

    private readonly ISecretSource _source;
    private readonly string _namespace;
    private readonly TimeSpan _maxAge;
    private readonly TimeProvider _time;
    private readonly ILogger<KubernetesSecretStorageStateStore> _logger;

    internal KubernetesSecretStorageStateStore(
        ISecretSource source,
        IOptions<KubernetesSessionStoreOptions> options,
        IOptions<StorageStateOptions> storage,
        ILogger<KubernetesSecretStorageStateStore> logger,
        TimeProvider? time = null)
    {
        _source = source;
        _namespace = options.Value.Namespace is { Length: > 0 } ns
            ? ns
            : throw new InvalidOperationException(
                $"{KubernetesSessionStoreOptions.SectionName}:Namespace is required for the Kubernetes session store.");
        _maxAge = storage.Value.MaxAge;
        _time = time ?? TimeProvider.System;
        _logger = logger;
    }

    /// <summary>The Secret name for a tenant and credential id.</summary>
    public static string SecretName(string tenantId, string credentialId) =>
        "session-" + StorageStateKey.For(tenantId, credentialId);

    public async Task<StoredSession?> LoadAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default)
    {
        var name = SecretName(tenantId, credentialId);
        SecretRecord? secret;
        try
        {
            secret = await _source.GetAsync(_namespace, name, cancellationToken);
        }
        catch (SecretSourceException ex)
        {
            // Unreadable reads as absent: the planner logs in again.
            _logger.LogWarning("Saved session for credential {CredentialId} could not be read ({Error}); ignoring it",
                credentialId, ex.Message);
            return null;
        }

        if (secret is null
            || !string.Equals(secret.Annotation(TenantAnnotation), tenantId, StringComparison.Ordinal)
            || !string.Equals(secret.Annotation(CredentialIdAnnotation), credentialId, StringComparison.Ordinal)
            || !secret.Data.TryGetValue(StateKey, out var state)
            || !DateTimeOffset.TryParse(secret.Annotation(SavedAtAnnotation), CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var savedAt))
            return null;

        if (savedAt + _maxAge <= _time.GetUtcNow())
        {
            try
            {
                await _source.DeleteAsync(_namespace, name, cancellationToken);
            }
            catch (SecretSourceException)
            {
            }
            return null;
        }

        return new StoredSession(Encoding.UTF8.GetString(state), savedAt);
    }

    public async Task SaveAsync(string tenantId, string credentialId, string storageStateJson, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(credentialId);
        ArgumentNullException.ThrowIfNull(storageStateJson);

        var state = Encoding.UTF8.GetBytes(storageStateJson);
        if (state.Length > MaxStateBytes)
        {
            _logger.LogWarning("Saved session for credential {CredentialId} is {Bytes} bytes, over the {Max}-byte Secret limit; not saved",
                credentialId, state.Length, MaxStateBytes);
            return;
        }

        var name = SecretName(tenantId, credentialId);
        for (var attempt = 1; ; attempt++)
        {
            var existing = await _source.GetAsync(_namespace, name, cancellationToken);
            var secret = new SecretRecord(
                name,
                new Dictionary<string, string> { [SessionLabel] = "true" },
                new Dictionary<string, string>
                {
                    [TenantAnnotation] = tenantId,
                    [CredentialIdAnnotation] = credentialId,
                    [SavedAtAnnotation] = _time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture),
                },
                new Dictionary<string, byte[]> { [StateKey] = state },
                existing?.ResourceVersion);
            try
            {
                if (existing is null)
                    await _source.CreateAsync(_namespace, secret, cancellationToken);
                else
                    await _source.ReplaceAsync(_namespace, secret, cancellationToken);
                return;
            }
            catch (SecretConflictException) when (attempt == 1)
            {
                // Another save won the race; read it again and replace it.
            }
        }
    }

    public Task DeleteAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default) =>
        _source.DeleteAsync(_namespace, SecretName(tenantId, credentialId), cancellationToken);
}

/// <summary>Kubernetes session store settings. Config section <c>ForagentSessions:Kubernetes</c>.</summary>
public sealed class KubernetesSessionStoreOptions
{
    public const string SectionName = "ForagentSessions:Kubernetes";

    /// <summary>The namespace saved-session Secrets are written to. Required.</summary>
    public string? Namespace { get; set; }
}
