namespace Foragent.Capabilities;

/// <summary>
/// The capability's channel back to whoever invoked it, kept free of any
/// transport types so capabilities stay testable and transport-neutral
/// (spec §5.1). The MCP host adapts this to progress notifications; step 11
/// adds confirmation and step 12 adds takeover (spec §5.7).
/// </summary>
public interface ITaskInteraction
{
    /// <summary>
    /// Reports progress on a long-running capability. <paramref name="progress"/>
    /// and <paramref name="total"/> are optional counters (e.g. row 3 of 10).
    /// Implementations must not throw for a caller that isn't listening.
    /// </summary>
    Task ReportProgressAsync(
        string message,
        double? progress = null,
        double? total = null,
        CancellationToken cancellationToken = default);
}

/// <summary>An <see cref="ITaskInteraction"/> that discards everything. For tests and internal callers.</summary>
public sealed class NullTaskInteraction : ITaskInteraction
{
    public static NullTaskInteraction Instance { get; } = new();

    public Task ReportProgressAsync(
        string message,
        double? progress = null,
        double? total = null,
        CancellationToken cancellationToken = default) => Task.CompletedTask;
}
