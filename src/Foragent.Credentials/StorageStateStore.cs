using Microsoft.Extensions.Options;

namespace Foragent.Credentials;

/// <summary>
/// Saved browser sessions (Playwright <c>storageState</c>: cookies and local
/// storage), keyed by tenant and credential id, so a later task with the same
/// <c>credentialId</c> starts signed in instead of logging in again (spec
/// §6.5). Writable, unlike <see cref="ICredentialBroker"/>: a takeover or an
/// auto-login refreshes the entry.
/// </summary>
/// <remarks>
/// The state is credential-class: never log it, never return it to a caller,
/// never put it in an exception message. Entries older than
/// <see cref="StorageStateOptions.MaxAge"/> load as null, so the planner logs
/// in again.
/// </remarks>
public interface IStorageStateStore
{
    /// <summary>The saved session, or null when there is none, it is too old, or it is another tenant's.</summary>
    Task<StoredSession?> LoadAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default);

    /// <summary>Saves (or replaces) the session for <paramref name="tenantId"/> and <paramref name="credentialId"/>.</summary>
    Task SaveAsync(string tenantId, string credentialId, string storageStateJson, CancellationToken cancellationToken = default);

    /// <summary>Drops the saved session; a no-op when there is none.</summary>
    Task DeleteAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default);
}

/// <summary>
/// A saved session. Not a record: a record's generated <c>ToString</c> would
/// print <see cref="Json"/>, which holds session cookies.
/// </summary>
public sealed class StoredSession(string json, DateTimeOffset savedAt)
{
    /// <summary>The storage-state JSON. Credential-class.</summary>
    public string Json { get; } = json;

    /// <summary>When it was saved.</summary>
    public DateTimeOffset SavedAt { get; } = savedAt;

    public override string ToString() => $"StoredSession(SavedAt={SavedAt:O})";
}

/// <summary>Saved-session settings. Config section <c>ForagentSessions</c>.</summary>
public sealed class StorageStateOptions
{
    public const string SectionName = "ForagentSessions";

    /// <summary>
    /// Directory for the encrypted file store. When unset, sessions are kept
    /// in memory only and a restart forgets them.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>Directory for the Data Protection key ring that encrypts the file store.</summary>
    public string KeysPath { get; set; } = "data/keys";

    /// <summary>How long a saved session is reused before the planner logs in again (spec §6.5: weekly).</summary>
    public TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(7);
}

/// <summary>
/// In-memory <see cref="IStorageStateStore"/>: the default when no
/// <see cref="StorageStateOptions.Path"/> is configured, and for tests. A
/// restart forgets every session.
/// </summary>
public sealed class InMemoryStorageStateStore(IOptions<StorageStateOptions> options, TimeProvider? time = null)
    : IStorageStateStore
{
    private readonly Dictionary<(string Tenant, string Credential), StoredSession> _entries = [];
    private readonly Lock _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _maxAge = options.Value.MaxAge;

    /// <summary>Saved sessions right now.</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public Task<StoredSession?> LoadAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_entries.TryGetValue((tenantId, credentialId), out var entry))
                return Task.FromResult<StoredSession?>(null);
            if (entry.SavedAt + _maxAge <= _time.GetUtcNow())
            {
                _entries.Remove((tenantId, credentialId));
                return Task.FromResult<StoredSession?>(null);
            }
            return Task.FromResult<StoredSession?>(entry);
        }
    }

    public Task SaveAsync(string tenantId, string credentialId, string storageStateJson, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentException.ThrowIfNullOrEmpty(credentialId);
        ArgumentNullException.ThrowIfNull(storageStateJson);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            _entries[(tenantId, credentialId)] = new StoredSession(storageStateJson, _time.GetUtcNow());
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
            _entries.Remove((tenantId, credentialId));
        return Task.CompletedTask;
    }
}
