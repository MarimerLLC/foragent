using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading.Channels;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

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
internal sealed class HeldRunRegistry(ILogger<HeldRunRegistry> logger, TimeProvider? time = null) : IDisposable
{
    /// <summary>Cancels every parked run when the host shuts down.</summary>
    public void Dispose()
    {
        foreach (var run in _runs.Values)
            run.Cancel();
        _runs.Clear();
    }

    private readonly ConcurrentDictionary<string, HeldRun> _runs = new(StringComparer.Ordinal);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Runs currently registered (parked or attached).</summary>
    public int Count => _runs.Count;

    /// <summary>
    /// Registers a run, attaches <paramref name="progress"/> to it and starts
    /// <paramref name="body"/> in the background with the run's own
    /// cancellation, independent of any request.
    /// </summary>
    public HeldRun Start(
        string tenantId,
        string argsHash,
        IProgress<ProgressNotificationValue> progress,
        Func<HeldRun, CancellationToken, Task<CallToolResult>> body)
    {
        Prune();
        var run = new HeldRun(NewId(), tenantId, argsHash);
        run.Attach(progress);
        _runs[run.RunId] = run;
        _ = Task.Run(() => RunBodyAsync(run, body), CancellationToken.None);
        return run;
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
            logger.LogWarning(ex, "Held run {RunId} failed", run.RunId);
            result = ErrorResult($"The run failed: {ex.Message}");
        }
        run.Complete(result);
    }

    /// <summary>Cancels and drops runs nobody is attached to whose token has expired.</summary>
    private void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var run in _runs.Values)
        {
            if (!run.IsAttached && run.ExpiresAt <= now && _runs.TryRemove(new KeyValuePair<string, HeldRun>(run.RunId, run)))
            {
                logger.LogInformation("Evicted held run {RunId}: its answer never came back", run.RunId);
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

/// <summary>The run needs the human's answer to question <paramref name="Round"/>.</summary>
internal sealed record NeedsInput(int Round, ElicitRequestParams Params) : RunEvent;

/// <summary>The run finished; <paramref name="Result"/> is the tool result.</summary>
internal sealed record Completed(CallToolResult Result) : RunEvent;

/// <summary>
/// One parked run: its events, the question it is waiting on, its own
/// cancellation, and a progress sink that follows the attached request.
/// </summary>
internal sealed class HeldRun : IProgress<ProgressNotificationValue>
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<RunEvent> _events = Channel.CreateUnbounded<RunEvent>();
    private readonly Lock _gate = new();
    private Pending? _pending;
    private int _round;
    private IProgress<ProgressNotificationValue>? _sink;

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
        get { lock (_gate) return _sink is not null; }
    }

    /// <summary>When an unattached run may be evicted.</summary>
    public DateTimeOffset ExpiresAt { get; private set; } = DateTimeOffset.MaxValue;

    /// <summary>
    /// Asks the attached request's client a question and waits for the
    /// answer (null when the retry carried none). Cancelled by
    /// <paramref name="ct"/> (the hold timeout) or the run's own cancellation.
    /// </summary>
    public async Task<ElicitResult?> RequestInputAsync(ElicitRequestParams question, CancellationToken ct)
    {
        Pending pending;
        lock (_gate)
        {
            pending = new Pending(++_round);
            _pending = pending;
        }
        _events.Writer.TryWrite(new NeedsInput(pending.Round, question));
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

    /// <summary>Delivers the answer to question <paramref name="round"/>; false when it is no longer asked.</summary>
    public bool Deliver(int round, ElicitResult? answer)
    {
        Pending? pending;
        lock (_gate)
            pending = _pending?.Round == round ? _pending : null;
        return pending?.Answer.TrySetResult(answer) == true;
    }

    public ValueTask<RunEvent> NextEventAsync(CancellationToken ct) => _events.Reader.ReadAsync(ct);

    public void Attach(IProgress<ProgressNotificationValue> sink)
    {
        lock (_gate)
        {
            _sink = sink;
            ExpiresAt = DateTimeOffset.MaxValue;
        }
    }

    /// <summary>Detaches the request; the run may be evicted from <paramref name="expiresAt"/>.</summary>
    public void Detach(DateTimeOffset expiresAt)
    {
        lock (_gate)
        {
            _sink = null;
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
    public void Report(ProgressNotificationValue value)
    {
        IProgress<ProgressNotificationValue>? sink;
        lock (_gate)
            sink = _sink;
        sink?.Report(value);
    }

    private sealed class Pending(int round)
    {
        public int Round { get; } = round;

        public TaskCompletionSource<ElicitResult?> Answer { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
