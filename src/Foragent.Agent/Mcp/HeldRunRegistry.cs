using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Runs that outlive the HTTP request that started them, so a plain (MRTR)
/// call can ask the human a question and pick up where it stopped when the
/// client retries with the answer (spec §5.7). The SDK's own MRTR
/// continuation needs a stateful transport; Foragent's server is stateless,
/// so it parks the run here.
/// </summary>
/// <remarks>
/// A parked run is bounded three ways: the confirmation gate's hold timeout
/// (it stops waiting and suspends the task), the <c>MaxHeldContexts</c> slot
/// it holds while it waits, and eviction once its token has expired with no
/// request attached. A pod restart drops parked runs, like in-memory tasks
/// (spec §3.6).
/// </remarks>
internal sealed class HeldRunRegistry : IDisposable
{
    /// <summary>How often expired runs are evicted even when no request arrives.</summary>
    internal static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, HeldRun> _runs = new(StringComparer.Ordinal);
    private readonly ILogger<HeldRunRegistry> _logger;
    private readonly TimeProvider _time;
    private readonly ITimer _pruneTimer;

    public HeldRunRegistry(ILogger<HeldRunRegistry> logger, TimeProvider? time = null)
    {
        _logger = logger;
        _time = time ?? TimeProvider.System;
        // Without this, an idle pod would never evict runs whose answer
        // never came back (Start and Find also prune).
        _pruneTimer = _time.CreateTimer(_ => Prune(), null, PruneInterval, PruneInterval);
    }

    /// <summary>Cancels every parked run when the host shuts down.</summary>
    public void Dispose()
    {
        _pruneTimer.Dispose();
        foreach (var run in _runs.Values)
            run.Cancel();
        _runs.Clear();
    }

    /// <summary>Runs currently registered (parked or attached).</summary>
    public int Count => _runs.Count;

    /// <summary>
    /// Registers a run, attaches the starting request to it (the returned
    /// owner) and starts <paramref name="body"/> in the background with the
    /// run's own cancellation, independent of any request.
    /// </summary>
    public (HeldRun Run, object Owner) Start(
        string tenantId,
        string argsHash,
        ProgressSender progress,
        Func<HeldRun, CancellationToken, Task<CallToolResult>> body,
        McpServer? server = null,
        bool hasProgressToken = false)
    {
        Prune();
        var run = new HeldRun(NewId(), tenantId, argsHash);
        var owner = run.TryAttach(progress, server, hasProgressToken)!;
        _runs[run.RunId] = run;
        _ = Task.Run(() => RunBodyAsync(run, body), CancellationToken.None);
        return (run, owner);
    }

    /// <summary>The run, when it exists and belongs to <paramref name="tenantId"/>.</summary>
    public HeldRun? Find(string runId, string tenantId)
    {
        Prune();
        return _runs.TryGetValue(runId, out var run) && string.Equals(run.TenantId, tenantId, StringComparison.Ordinal)
            ? run
            : null;
    }

    public void Remove(HeldRun run) => _runs.TryRemove(new KeyValuePair<string, HeldRun>(run.RunId, run));

    private async Task RunBodyAsync(HeldRun run, Func<HeldRun, CancellationToken, Task<CallToolResult>> body)
    {
        CallToolResult result;
        try
        {
            result = await body(run, run.Token);
        }
        catch (OperationCanceledException) when (run.Token.IsCancellationRequested)
        {
            result = ErrorResult("The run was cancelled.");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Held run {RunId} failed", run.RunId);
            result = ErrorResult($"The run failed: {ex.Message}");
        }
        run.Complete(result);
    }

    /// <summary>Cancels and drops runs nobody is attached to whose token has expired.</summary>
    internal void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var run in _runs.Values)
        {
            if (!run.IsAttached && run.ExpiresAt <= now && _runs.TryRemove(new KeyValuePair<string, HeldRun>(run.RunId, run)))
            {
                _logger.LogInformation("Evicted held run {RunId}: its answer never came back", run.RunId);
                run.Cancel();
            }
        }
    }

    internal DateTimeOffset Now => _time.GetUtcNow();

    private static string NewId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    internal static CallToolResult ErrorResult(string message) => new()
    {
        IsError = true,
        Content = [new TextContentBlock { Text = message }],
    };
}

/// <summary>An event a parked run sends to whichever request is attached to it.</summary>
internal abstract record RunEvent;

/// <summary>
/// The run needs the human's answer to question <paramref name="Round"/>,
/// sent under MRTR input key <paramref name="Key"/>.
/// </summary>
internal sealed record NeedsInput(int Round, string Key, ElicitRequestParams Params) : RunEvent;

/// <summary>The run finished; <paramref name="Result"/> is the tool result.</summary>
internal sealed record Completed(CallToolResult Result) : RunEvent;

/// <summary>
/// One parked run: its events, the question it is waiting on, its own
/// cancellation, and a progress sink that follows the attached request.
/// </summary>
internal sealed class HeldRun
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<RunEvent> _events = Channel.CreateUnbounded<RunEvent>();
    private readonly Lock _gate = new();
    private Pending? _pending;
    private int _round;
    private ProgressSender? _sink;
    private McpServer? _server;
    private bool _hasProgressToken;
    private object? _owner;

    public HeldRun(string runId, string tenantId, string argsHash)
    {
        RunId = runId;
        TenantId = tenantId;
        ArgsHash = argsHash;
    }

    public string RunId { get; }

    public string TenantId { get; }

    public string ArgsHash { get; }

    public CancellationToken Token => _cts.Token;

    /// <summary>True while a request is waiting on this run.</summary>
    public bool IsAttached
    {
        get { lock (_gate) return _owner is not null; }
    }

    /// <summary>When an unattached run may be evicted.</summary>
    public DateTimeOffset ExpiresAt { get; private set; } = DateTimeOffset.MaxValue;

    /// <summary>
    /// Asks the attached request's client a question and waits for the
    /// answer (null when the retry carried none). Cancelled by
    /// <paramref name="ct"/> (the hold timeout) or the run's own cancellation.
    /// </summary>
    public async Task<ElicitResult?> RequestInputAsync(string key, ElicitRequestParams question, CancellationToken ct)
    {
        Pending pending;
        lock (_gate)
        {
            pending = new Pending(++_round, key);
            _pending = pending;
        }
        _events.Writer.TryWrite(new NeedsInput(pending.Round, key, question));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        using var registration = linked.Token.Register(() => pending.Answer.TrySetCanceled(linked.Token));
        try
        {
            return await pending.Answer.Task;
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_pending, pending))
                    _pending = null;
            }
        }
    }

    /// <summary>True when the run is still waiting on question <paramref name="round"/>.</summary>
    public bool IsWaitingOn(int round)
    {
        lock (_gate) return _pending?.Round == round;
    }

    /// <summary>The input key of question <paramref name="round"/>, while the run is waiting on it.</summary>
    public string? WaitingKey(int round)
    {
        lock (_gate) return _pending?.Round == round ? _pending.Key : null;
    }

    /// <summary>Delivers the answer to question <paramref name="round"/>; false when it is no longer asked.</summary>
    public bool Deliver(int round, ElicitResult? answer)
    {
        Pending? pending;
        lock (_gate)
            pending = _pending?.Round == round ? _pending : null;
        return pending?.Answer.TrySetResult(answer) == true;
    }

    public ValueTask<RunEvent> NextEventAsync(CancellationToken ct) => _events.Reader.ReadAsync(ct);

    /// <summary>
    /// Attaches a request, returning its owner handle, or null when another
    /// request is already attached: one request at a time reads the run's
    /// events, and only the owner may detach or cancel it.
    /// </summary>
    public object? TryAttach(ProgressSender sink, McpServer? server = null, bool hasProgressToken = false)
    {
        lock (_gate)
        {
            if (_owner is not null)
                return null;
            _owner = new object();
            _sink = sink;
            _server = server;
            _hasProgressToken = hasProgressToken;
            ExpiresAt = DateTimeOffset.MaxValue;
            return _owner;
        }
    }

    /// <summary>True while <paramref name="owner"/> is the attached request.</summary>
    public bool IsOwnedBy(object owner)
    {
        lock (_gate) return ReferenceEquals(_owner, owner);
    }

    /// <summary>
    /// Detaches <paramref name="owner"/>; the run may be evicted from
    /// <paramref name="expiresAt"/>. A no-op for a request that isn't the owner.
    /// </summary>
    public void Detach(object owner, DateTimeOffset expiresAt)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_owner, owner))
                return;
            _owner = null;
            _sink = null;
            _server = null;
            ExpiresAt = expiresAt;
        }
    }

    public void Cancel()
    {
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    internal void Complete(CallToolResult result) => _events.Writer.TryWrite(new Completed(result));

    /// <summary>Progress goes to the attached request, and nowhere between rounds.</summary>
    public Task SendProgressAsync(ProgressNotificationValue value, CancellationToken cancellationToken)
    {
        ProgressSender? sink;
        lock (_gate)
            sink = _sink;
        return sink?.Invoke(value, cancellationToken) ?? Task.CompletedTask;
    }

    /// <summary>
    /// The attached request's server, for a notification that belongs to the
    /// request in flight (<c>notifications/elicitation/complete</c>); null
    /// between rounds.
    /// </summary>
    public McpServer? AttachedServer
    {
        get { lock (_gate) return _server; }
    }

    /// <summary>True when the attached request carries a progress token, so progress reaches it.</summary>
    public bool AttachedHasProgressToken
    {
        get { lock (_gate) return _server is not null && _hasProgressToken; }
    }

    private sealed class Pending(int round, string key)
    {
        public int Round { get; } = round;

        public string Key { get; } = key;

        public TaskCompletionSource<ElicitResult?> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
