using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Foragent.Capabilities.Confirmation;

/// <summary>
/// Saved browser storage state (cookies, local storage), keyed by an opaque
/// <c>sessionRef</c> the caller passes back to resume (spec §3.5). Storage
/// state is credential-class: it is never logged and never returned, only its
/// ref. Refs are tenant-scoped; another tenant's ref reads as unknown.
/// </summary>
public interface ISessionStateStore
{
    /// <summary>Saves <paramref name="storageStateJson"/> for <paramref name="tenantId"/> and returns its ref.</summary>
    string Save(string tenantId, string storageStateJson);

    /// <summary>The saved state, or null when the ref is unknown, expired or another tenant's.</summary>
    string? TryGet(string tenantId, string sessionRef);

    /// <summary>Drops a saved state (no-op when unknown).</summary>
    void Remove(string tenantId, string sessionRef);
}

/// <summary>
/// In-memory <see cref="ISessionStateStore"/>: a pod restart drops saved
/// states, like in-flight tasks (spec §3.6). Step 12 persists through the
/// credential broker.
/// </summary>
public sealed class InMemorySessionStateStore(IOptions<ContextHoldOptions> options, TimeProvider? time = null)
    : ISessionStateStore
{
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _lifetime = options.Value.SessionStateLifetime;

    public string Save(string tenantId, string storageStateJson)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        ArgumentNullException.ThrowIfNull(storageStateJson);
        Prune();
        // 128 random bits, URL-safe base64 without padding.
        var sessionRef = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        _entries[sessionRef] = new Entry(tenantId, storageStateJson, _time.GetUtcNow() + _lifetime);
        return sessionRef;
    }

    public string? TryGet(string tenantId, string sessionRef)
    {
        if (string.IsNullOrEmpty(sessionRef) || !_entries.TryGetValue(sessionRef, out var entry))
            return null;
        if (entry.ExpiresAt <= _time.GetUtcNow())
        {
            _entries.TryRemove(sessionRef, out _);
            return null;
        }
        return string.Equals(entry.TenantId, tenantId, StringComparison.Ordinal) ? entry.State : null;
    }

    public void Remove(string tenantId, string sessionRef)
    {
        if (_entries.TryGetValue(sessionRef, out var entry) &&
            string.Equals(entry.TenantId, tenantId, StringComparison.Ordinal))
            _entries.TryRemove(sessionRef, out _);
    }

    private void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
                _entries.TryRemove(key, out _);
        }
    }

    private sealed record Entry(string TenantId, string State, DateTimeOffset ExpiresAt);
}
