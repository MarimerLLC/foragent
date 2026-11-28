using Foragent.Capabilities;
using ModelContextProtocol;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Adapts <see cref="ITaskInteraction"/> to MCP progress notifications. The
/// SDK binds the tool's <see cref="IProgress{T}"/> parameter to the request's
/// <c>progressToken</c> and makes it a no-op when the caller didn't ask for
/// progress, so reporting is always safe.
/// </summary>
/// <remarks>
/// MCP requires progress values to increase with every notification. A
/// capability that reports no counter gets 1, 2, 3…; one that repeats a
/// counter is nudged forward. When the nudged value would pass the total,
/// the total is dropped rather than reporting more than 100%.
/// </remarks>
internal sealed class McpTaskInteraction(IProgress<ProgressNotificationValue> sink) : ITaskInteraction
{
    private readonly Lock _gate = new();
    private float _last;

    public Task ReportProgressAsync(
        string message,
        double? progress = null,
        double? total = null,
        CancellationToken cancellationToken = default)
    {
        ProgressNotificationValue value;
        lock (_gate)
        {
            var next = (float)(progress ?? _last + 1);
            if (next <= _last)
                next = _last + 0.01f;
            _last = next;

            float? reportedTotal = total is { } t && next <= t ? (float)t : null;
            value = new ProgressNotificationValue { Progress = next, Total = reportedTotal, Message = message };
        }

        sink.Report(value);
        return Task.CompletedTask;
    }
}
