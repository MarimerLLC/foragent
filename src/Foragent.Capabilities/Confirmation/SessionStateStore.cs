using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Foragent.Capabilities.Confirmation;

/// <summary>
/// Saved browser storage state (cookies, local storage), keyed by an opaque
/// <c>sessionRef</c> the caller passes back to resume (spec §3.5). Storage
/// state is credential-class: it is never logged and never returned, only its
/// ref. Refs are tenant-scoped (another tenant's ref reads as unknown) and
/// single-use: a resume consumes the ref.
/// </summary>
public interface ISessionStateStore
{
    /// <summary>Saves <paramref name="storageStateJson"/> for <paramref name="tenantId"/> and returns its ref.</summary>
    string Save(string tenantId, string storageStateJson);

    /// <summary>
    /// Takes the saved state, removing it, or returns null when the ref is
    /// unknown, expired or another tenant's.
    /// </summary>
    string? TryTake(string tenantId, string sessionRef);

    /// <summary>Drops a saved state (no-op when unknown or another tenant's).</summary>
    void Remove(string tenantId, string sessionRef);
}

/// <summary>
/// In-memory <see cref="ISessionStateStore"/>: a pod restart drops saved
/// states, like in-flight tasks (spec §3.6). (A signed-in session kept per
/// credential is a different, persistent store: <c>IStorageStateStore</c>.)
/// Bounded by <see cref="ContextHoldOptions.SessionStateLifetime"/>
/// and by count, per tenant and per pod: saving beyond a cap evicts the
/// oldest entry, so a caller that keeps hitting a full pod can't grow memory
/// without limit.
/// </summary>
public sealed class InMemorySessionStateStore(IOptions<ContextHoldOptions> options, TimeProvider? time = null)
    : ISessionStateStore
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _lifetime = options.Value.SessionStateLifetime;
    private readonly int _maxPerTenant = Math.Max(1, options.Value.MaxSessionStatesPerTenant);
    private readonly int _maxTotal = Math.Max(1, options.Value.MaxSessionStates);

    /// <summary>Saved states right now.</summary>
    public int Count
    {
        get { lock (_gate) return _entries.Count; }
    }

    public string Save(string tenantId, string storageStateJson)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentNullException.ThrowIfNull(storageStateJson);
        // 128 random bits, URL-safe base64 without padding.
        var sessionRef = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            Prune(now);
            EvictOldest(e => string.Equals(e.TenantId, tenantId, StringComparison.Ordinal), _maxPerTenant - 1);
            EvictOldest(_ => true, _maxTotal - 1);
            _entries[sessionRef] = new Entry(tenantId, storageStateJson, now, now + _lifetime);
        }
        return sessionRef;
    }

    public string? TryTake(string tenantId, string sessionRef)
    {
        lock (_gate)
        {
            if (string.IsNullOrEmpty(sessionRef) || !_entries.TryGetValue(sessionRef, out var entry))
                return null;
            if (entry.ExpiresAt <= _time.GetUtcNow())
            {
                _entries.Remove(sessionRef);
                return null;
            }
            if (!string.Equals(entry.TenantId, tenantId, StringComparison.Ordinal))
                return null;
            _entries.Remove(sessionRef);
            return entry.State;
        }
    }

    /// <summary>Reads a saved state without consuming it. Diagnostics and tests only.</summary>
    public string? Peek(string tenantId, string sessionRef)
    {
        lock (_gate)
        {
            return _entries.TryGetValue(sessionRef, out var entry)
                && entry.ExpiresAt > _time.GetUtcNow()
                && string.Equals(entry.TenantId, tenantId, StringComparison.Ordinal)
                ? entry.State
                : null;
        }
    }

    public void Remove(string tenantId, string sessionRef)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(sessionRef, out var entry) &&
                string.Equals(entry.TenantId, tenantId, StringComparison.Ordinal))
                _entries.Remove(sessionRef);
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _entries.Where(e => e.Value.ExpiresAt <= now).Select(e => e.Key).ToList())
            _entries.Remove(key);
    }

    /// <summary>Removes the oldest matching entries until at most <paramref name="keep"/> match.</summary>
    private void EvictOldest(Func<Entry, bool> match, int keep)
    {
        var matching = _entries.Where(e => match(e.Value)).OrderBy(e => e.Value.SavedAt).ToList();
        for (var i = 0; i < matching.Count - keep; i++)
            _entries.Remove(matching[i].Key);
    }

    private sealed record Entry(string TenantId, string State, DateTimeOffset SavedAt, DateTimeOffset ExpiresAt);
}
