using Foragent.Capabilities;
using Foragent.Capabilities.Confirmation;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Adapts <see cref="ITaskInteraction"/> to MCP: progress notifications, and
/// confirmation through whichever channel the call has (see
/// <see cref="McpCallMode"/>). The SDK binds the tool's
/// <see cref="IProgress{T}"/> parameter to the request's <c>progressToken</c>
/// and makes it a no-op when the caller didn't ask for progress, so
/// reporting is always safe.
/// </summary>
/// <remarks>
/// <para>
/// Confirmation travels three ways: in task mode through
/// <c>ElicitAsync</c>, which the Tasks extension routes through the task store
/// (<see cref="ForTask"/>); on a plain call from an MRTR client through the
/// parked run's question channel (<see cref="ForHeldRun"/>); otherwise it is
/// <see cref="ConfirmationOutcome.Unavailable"/> and the capability fails
/// cleanly without acting.
/// </para>
/// <para>
/// MCP requires progress values to increase with every notification. A
/// capability that reports no counter gets 1, 2, 3…; one that repeats a
/// counter is nudged forward. When the nudged value would pass the total,
/// the total is dropped rather than reporting more than 100%.
/// </para>
/// </remarks>
internal sealed class McpTaskInteraction(
    IProgress<ProgressNotificationValue> sink,
    Func<ConfirmationRequest, CancellationToken, Task<ConfirmationOutcome>>? confirm = null) : ITaskInteraction
{
    private readonly Lock _gate = new();
    private float _last;

    /// <summary>Task mode: confirmation is an <c>ElicitAsync</c> through the task store, when the client can answer one.</summary>
    public static McpTaskInteraction ForTask(
        IProgress<ProgressNotificationValue> progress, McpServer server, bool clientCanElicit, ILogger logger) =>
        new(progress, clientCanElicit ? ElicitThrough(server, logger) : null);

    /// <summary>A plain MRTR call: confirmation is a question to the parked run's next request.</summary>
    public static McpTaskInteraction ForHeldRun(HeldRun run) =>
        new(run, async (request, ct) =>
            ConfirmationElicitation.Parse(await run.RequestInputAsync(ConfirmationElicitation.Build(request), ct)));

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

    public Task<ConfirmationOutcome> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
        confirm is null ? Task.FromResult(ConfirmationOutcome.Unavailable) : confirm(request, cancellationToken);

    public bool CanConfirm => confirm is not null;

    private static Func<ConfirmationRequest, CancellationToken, Task<ConfirmationOutcome>> ElicitThrough(
        McpServer server, ILogger logger) =>
        async (request, ct) =>
        {
            try
            {
#pragma warning disable MCP9005 // inside a task, ElicitAsync goes through the task store, not a session
                var result = await server.ElicitAsync(ConfirmationElicitation.Build(request), ct);
#pragma warning restore MCP9005
                return ConfirmationElicitation.Parse(result);
            }
            catch (Exception ex) when (ex is InvalidOperationException or McpException && !ct.IsCancellationRequested)
            {
                logger.LogInformation(ex, "Confirmation could not be asked through the task; treating it as unavailable");
                return ConfirmationOutcome.Unavailable;
            }
        };
}
