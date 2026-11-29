using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Capabilities.Takeover;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace Foragent.Agent.Takeover;

/// <summary>Takeover settings. Config section <c>Takeover</c>.</summary>
public sealed class TakeoverOptions
{
    public const string SectionName = "Takeover";

    /// <summary>
    /// The public base URL the human's browser reaches Foragent on, e.g.
    /// <c>https://foragent.example.ts.net</c>; links are
    /// <c>{PublicBaseUrl}/takeover/{token}</c>. When unset, takeover is
    /// unavailable and a task that needs one ends <c>rejected</c>.
    /// </summary>
    public string? PublicBaseUrl { get; set; }

    /// <summary>The configured base as a URI, or null when unset or not an absolute http(s) URL.</summary>
    internal Uri? BaseUri =>
        Uri.TryCreate(PublicBaseUrl?.Trim(), UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri
            : null;
}

/// <summary>
/// The live takeovers on this pod, and Foragent's <see cref="ITakeoverHost"/>:
/// each takeover gets a link with a sealed token and is served by
/// <see cref="TakeoverEndpoints"/> (spec §5.7 item 2). In-memory and bounded
/// by the hold: a takeover ends when its gate stops waiting (it disposes the
/// session), and a timer drops any whose lifetime passed.
/// </summary>
internal sealed class TakeoverRegistry : ITakeoverHost, IDisposable
{
    internal static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, TakeoverEntry> _entries = new(StringComparer.Ordinal);
    private readonly IOptionsMonitor<TakeoverOptions> _options;
    private readonly TakeoverToken _token;
    private readonly TimeProvider _time;
    private readonly ILogger<TakeoverRegistry> _logger;
    private readonly ITimer _pruneTimer;

    public TakeoverRegistry(
        IOptionsMonitor<TakeoverOptions> options, ILoggerFactory loggerFactory, TimeProvider? time = null)
    {
        _options = options;
        _token = new TakeoverToken(new EphemeralDataProtectionProvider(loggerFactory));
        _time = time ?? TimeProvider.System;
        _logger = loggerFactory.CreateLogger<TakeoverRegistry>();
        _pruneTimer = _time.CreateTimer(_ => Prune(), null, PruneInterval, PruneInterval);
    }

    /// <summary>True when a public base URL is configured, so takeovers can be offered.</summary>
    public bool IsConfigured => _options.CurrentValue.BaseUri is not null;

    private int _opened;

    /// <summary>Takeovers registered right now.</summary>
    public int Count => _entries.Count;

    /// <summary>Takeovers ever opened on this registry (diagnostics and tests).</summary>
    public int Opened => Volatile.Read(ref _opened);

    public Task<ITakeoverSession?> OpenAsync(
        IBrowserAgentPage page,
        ICallerContext caller,
        string reason,
        TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_options.CurrentValue.BaseUri is not { } baseUri)
            return Task.FromResult<ITakeoverSession?>(null);

        Prune();
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        var token = _token.Protect(new TakeoverTicket(id, caller.TenantId, caller.CallerId), lifetime);
        var basePath = baseUri.AbsolutePath.TrimEnd('/');
        var path = $"{basePath}/takeover/{token}";
        var entry = new TakeoverEntry(
            this, id, caller.TenantId, caller.CallerId, reason, page,
            new Uri(baseUri, path), path, baseUri.Scheme == Uri.UriSchemeHttps, _time.GetUtcNow() + lifetime);
        _entries[id] = entry;
        Interlocked.Increment(ref _opened);
        // The id only: the link is a capability and never reaches a log.
        _logger.LogInformation("Takeover {TakeoverId} opened for {CallerId} on {Host}", id, caller.CallerId, entry.PageHost);
        return Task.FromResult<ITakeoverSession?>(entry);
    }

    /// <summary>
    /// The live takeover a link's token names, or null when the token is
    /// tampered with, expired, or names a takeover that has ended.
    /// </summary>
    public TakeoverEntry? Resolve(string? token)
    {
        if (_token.Unprotect(token) is not { } ticket)
            return null;
        return _entries.TryGetValue(ticket.TakeoverId, out var entry)
            && string.Equals(entry.TenantId, ticket.TenantId, StringComparison.Ordinal)
            && string.Equals(entry.CallerId, ticket.CallerId, StringComparison.Ordinal)
            && !entry.IsEnded
            && entry.ExpiresAt > _time.GetUtcNow()
                ? entry
                : null;
    }

    internal DateTimeOffset Now => _time.GetUtcNow();

    internal void Remove(TakeoverEntry entry) =>
        _entries.TryRemove(new KeyValuePair<string, TakeoverEntry>(entry.Id, entry));

    internal void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var entry in _entries.Values)
        {
            if (entry.ExpiresAt <= now)
            {
                _logger.LogInformation("Takeover {TakeoverId} expired", entry.Id);
                _ = entry.DisposeAsync().AsTask();
            }
        }
    }

    public void Dispose()
    {
        _pruneTimer.Dispose();
        foreach (var entry in _entries.Values)
            _ = entry.DisposeAsync().AsTask();
        _entries.Clear();
    }
}

/// <summary>
/// One live takeover: the page it shows, who may open it, the one browser
/// that claimed it, the viewer connected now, and how it ended.
/// </summary>
internal sealed class TakeoverEntry : ITakeoverSession
{
    private readonly TakeoverRegistry _registry;
    private readonly TaskCompletionSource<TakeoverEnd> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Lock _gate = new();
    private byte[]? _claimSecret;
    private CancellationTokenSource? _viewer;
    private int _ended;

    public TakeoverEntry(
        TakeoverRegistry registry, string id, string tenantId, string callerId, string reason,
        IBrowserAgentPage page, Uri url, string cookiePath, bool secure, DateTimeOffset expiresAt)
    {
        _registry = registry;
        Id = id;
        TenantId = tenantId;
        CallerId = callerId;
        Reason = reason;
        Page = page;
        PageHost = page.CurrentUrl.IsAbsoluteUri ? page.CurrentUrl.Host : "";
        Url = url;
        CookiePath = cookiePath;
        Secure = secure;
        ExpiresAt = expiresAt;
    }

    public string Id { get; }
    public string TenantId { get; }
    public string CallerId { get; }
    public string Reason { get; }
    public IBrowserAgentPage Page { get; }
    public string PageHost { get; }
    public Uri Url { get; }

    /// <summary>The public path of this takeover's page; the claim cookie is scoped to it.</summary>
    public string CookiePath { get; }

    /// <summary>Whether the public base is https, so the claim cookie is <c>Secure</c>.</summary>
    public bool Secure { get; }

    public DateTimeOffset ExpiresAt { get; }
    public string ElicitationId => Id;
    public Task<TakeoverEnd> Completion => _end.Task;
    public bool IsEnded => Volatile.Read(ref _ended) != 0;

    /// <summary>True once a browser has claimed this takeover.</summary>
    public bool IsClaimed
    {
        get { lock (_gate) return _claimSecret is not null; }
    }

    /// <summary>
    /// The first open claims the takeover: returns the claim secret to set as
    /// a cookie, or null when another browser already claimed it.
    /// </summary>
    public string? TryClaim()
    {
        lock (_gate)
        {
            if (_claimSecret is not null || IsEnded)
                return null;
            _claimSecret = RandomNumberGenerator.GetBytes(16);
            return Convert.ToBase64String(_claimSecret).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
    }

    /// <summary>True when <paramref name="cookie"/> is the claim secret (compared in fixed time).</summary>
    public bool IsClaimedBy(string? cookie)
    {
        byte[]? secret;
        lock (_gate)
            secret = _claimSecret;
        if (secret is null || string.IsNullOrEmpty(cookie))
            return false;
        var expected = Encoding.ASCII.GetBytes(Convert.ToBase64String(secret).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        var actual = Encoding.ASCII.GetBytes(cookie);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>The human pressed "Done" or "I can't do this".</summary>
    public bool Complete(TakeoverEnd end) => !IsEnded && _end.TrySetResult(end);

    /// <summary>
    /// Starts a viewer connection and returns its token, cancelled when the
    /// takeover ends or a newer viewer replaces this one (a reload).
    /// </summary>
    public CancellationTokenSource BeginViewer(CancellationToken requestAborted)
    {
        var viewer = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        CancellationTokenSource? previous;
        lock (_gate)
        {
            previous = _viewer;
            _viewer = viewer;
        }
        Cancel(previous);
        if (IsEnded)
            Cancel(viewer);
        return viewer;
    }

    /// <summary>Ends the takeover: the viewer disconnects, the link stops working.</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _ended, 1) != 0)
            return ValueTask.CompletedTask;
        _registry.Remove(this);
        CancellationTokenSource? viewer;
        lock (_gate)
        {
            viewer = _viewer;
            _viewer = null;
        }
        Cancel(viewer);
        _end.TrySetCanceled();
        return ValueTask.CompletedTask;
    }

    private static void Cancel(CancellationTokenSource? cts)
    {
        try
        {
            cts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
