namespace Foragent.Capabilities.Confirmation;

/// <summary>
/// Bounds on holding a browser context open while a human answers
/// (spec §3.5). Config section <c>ForagentHold</c>.
/// </summary>
public sealed class ContextHoldOptions
{
    public const string SectionName = "ForagentHold";

    /// <summary>How long a context waits for an answer before the task is suspended.</summary>
    public TimeSpan HoldTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// While a human works in a takeover, how often something is sent on the
    /// caller's open request, so an HTTP client or proxy idle timeout doesn't
    /// cancel it.
    /// </summary>
    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How many contexts this pod holds open at once; beyond that a step is suspended at once.</summary>
    public int MaxHeldContexts { get; set; } = 4;

    /// <summary>How long a saved session state stays resumable through its <c>sessionRef</c>.</summary>
    public TimeSpan SessionStateLifetime { get; set; } = TimeSpan.FromHours(1);

    /// <summary>Saved session states kept per tenant; saving another evicts that tenant's oldest.</summary>
    public int MaxSessionStatesPerTenant { get; set; } = 8;

    /// <summary>Saved session states kept per pod; saving another evicts the oldest.</summary>
    public int MaxSessionStates { get; set; } = 64;
}

/// <summary>
/// Counts held contexts against <see cref="ContextHoldOptions.MaxHeldContexts"/>.
/// Non-blocking: a full pod refuses the hold rather than queueing it, so a
/// burst of confirmations can't pin every browser context. Shared with
/// the takeover gate.
/// </summary>
public sealed class ContextHoldGate
{
    private readonly int _max;
    private int _held;

    public ContextHoldGate(Microsoft.Extensions.Options.IOptions<ContextHoldOptions> options)
    {
        _max = Math.Max(0, options.Value.MaxHeldContexts);
    }

    /// <summary>Contexts held right now.</summary>
    public int Held => Volatile.Read(ref _held);

    /// <summary>Takes a slot, or returns null when the pod is full. Dispose the lease to release it.</summary>
    public IDisposable? TryAcquire()
    {
        while (true)
        {
            var current = Volatile.Read(ref _held);
            if (current >= _max)
                return null;
            if (Interlocked.CompareExchange(ref _held, current + 1, current) == current)
                return new Lease(this);
        }
    }

    private sealed class Lease(ContextHoldGate gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
                Interlocked.Decrement(ref gate._held);
        }
    }
}
