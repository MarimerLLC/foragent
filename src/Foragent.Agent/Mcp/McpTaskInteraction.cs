using Foragent.Capabilities;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Takeover;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Foragent.Agent.Mcp;

/// <summary>Sends one progress notification; awaited, so notifications stay ahead of the result.</summary>
internal delegate Task ProgressSender(ProgressNotificationValue value, CancellationToken cancellationToken);

/// <summary>
/// Adapts <see cref="ITaskInteraction"/> to MCP: progress notifications, and
/// confirmation through whichever channel the call has (see
/// <see cref="McpCallMode"/>).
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
/// A takeover offer (spec §5.7 item 2) is a URL-mode elicitation and travels
/// the same two ways, but only to a client that advertises URL mode
/// (<see cref="McpCallMode.ClientCanElicitUrl"/>). Anything else can't take
/// over: there is no fallback to a form carrying the link, since a form
/// answer may come from a model, and the link would land in its context.
/// </para>
/// <para>
/// Progress on a plain call is sent with <c>NotifyProgressAsync</c> on the
/// request's server and awaited (<see cref="ProgressFor"/>). The SDK's
/// <see cref="IProgress{T}"/> sends fire-and-forget, so a fast call's last
/// notifications could land after the result and be dropped. Task mode keeps
/// the SDK's <see cref="IProgress{T}"/>, since its request has already ended.
/// Sending never throws into the capability: a caller that isn't listening
/// just doesn't hear.
/// </para>
/// <para>
/// MCP requires progress values to increase with every notification. A
/// capability that reports no counter gets 1, 2, 3…; one that repeats a
/// counter is nudged forward. When the nudged value would pass the total,
/// the total is dropped rather than reporting more than 100%.
/// </para>
/// </remarks>
internal sealed class McpTaskInteraction(
    ProgressSender send,
    Func<ConfirmationRequest, CancellationToken, Task<ConfirmationOutcome>>? confirm = null,
    Func<TakeoverRequest, CancellationToken, Task<TakeoverOffer>>? takeover = null,
    Func<string, Task>? takeoverCompleted = null,
    Func<string, CancellationToken, Task>? keepAlive = null) : ITaskInteraction
{
    private readonly Lock _gate = new();
    private float _last;

    /// <summary>Wraps the SDK's progress sink (task mode, and tests).</summary>
    public McpTaskInteraction(IProgress<ProgressNotificationValue> sink)
        : this(FromProgress(sink))
    {
    }

    /// <summary>
    /// The awaited sender for a plain call: <c>NotifyProgressAsync</c> on the
    /// request-bound server when the client sent a progress token; otherwise
    /// nothing to send.
    /// </summary>
    public static ProgressSender ProgressFor(RequestContext<CallToolRequestParams> request)
    {
        if (request.Params?.ProgressToken is not { } token || request.Server is not { } server)
            return static (_, _) => Task.CompletedTask;
        return (value, ct) => server.NotifyProgressAsync(token, value, cancellationToken: ct);
    }

    public static ProgressSender FromProgress(IProgress<ProgressNotificationValue> sink) =>
        (value, _) =>
        {
            sink.Report(value);
            return Task.CompletedTask;
        };

    /// <summary>
    /// Task mode: confirmation and takeover are <c>ElicitAsync</c> calls
    /// through the task store, when the client can answer that mode.
    /// </summary>
    public static McpTaskInteraction ForTask(
        IProgress<ProgressNotificationValue> progress, McpServer server, bool clientCanElicit, bool clientCanElicitUrl,
        ILogger logger) =>
        new(FromProgress(progress),
            clientCanElicit ? ElicitThrough(server, logger) : null,
            clientCanElicitUrl ? OfferThrough(server, logger) : null,
            clientCanElicitUrl ? id => NotifyCompletedAsync(server, id, logger) : null);

    /// <summary>
    /// A plain MRTR call: progress goes to the attached request; confirmation
    /// and takeover are questions to its next one.
    /// </summary>
    public static McpTaskInteraction ForHeldRun(HeldRun run, bool clientCanElicit, bool clientCanElicitUrl, ILogger logger) =>
        new(run.SendProgressAsync,
            clientCanElicit
                ? async (request, ct) => ConfirmationElicitation.Parse(
                    await run.RequestInputAsync(ConfirmationElicitation.DecisionKey, ConfirmationElicitation.Build(request), ct))
                : null,
            clientCanElicitUrl
                ? async (request, ct) => TakeoverElicitation.Parse(
                    await run.RequestInputAsync(TakeoverElicitation.InputKey, TakeoverElicitation.Build(request), ct))
                : null,
            clientCanElicitUrl
                ? id => run.AttachedServer is { } server ? NotifyCompletedAsync(server, id, logger) : Task.CompletedTask
                : null,
            null)
        {
            _heldRun = run
        };

    private HeldRun? _heldRun;

    public async Task ReportProgressAsync(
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

        try
        {
            await send(value, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // A caller that isn't listening (or a stream that already closed)
            // must never fail the capability.
        }
    }

    public Task<ConfirmationOutcome> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
        confirm is null ? Task.FromResult(ConfirmationOutcome.Unavailable) : confirm(request, cancellationToken);

    public bool CanConfirm => confirm is not null;

    public bool CanTakeover => takeover is not null;

    public Task<TakeoverOffer> OfferTakeoverAsync(TakeoverRequest request, CancellationToken cancellationToken = default) =>
        takeover is null ? Task.FromResult(TakeoverOffer.Unavailable) : takeover(request, cancellationToken);

    public Task TakeoverCompletedAsync(string elicitationId, CancellationToken cancellationToken = default) =>
        takeoverCompleted is null ? Task.CompletedTask : takeoverCompleted(elicitationId);

    /// <summary>
    /// For a parked MRTR run: sends something on the attached request so it
    /// doesn't idle out while the human works. Until a stateless server sends
    /// a message on a request, it sends no response headers either, so an
    /// HTTP client's timeout (100 s by default) or a proxy's idle timeout
    /// would cancel the request, and with it the run. A request with a
    /// progress token gets a progress notification. One without has nothing
    /// else to carry it but a <c>notifications/message</c> (deprecated in
    /// 2026-07-28, but clients still accept it); recorded in
    /// framework-feedback. The message carries no task data. Task mode needs
    /// none of this: the client polls.
    /// </summary>
    public async Task KeepAliveAsync(string message, CancellationToken cancellationToken = default)
    {
        if (keepAlive is not null)
        {
            await keepAlive(message, cancellationToken);
            return;
        }
        if (_heldRun is not { } run || run.AttachedServer is not { } server)
            return;
        if (run.AttachedHasProgressToken)
        {
            await ReportProgressAsync(message, cancellationToken: cancellationToken);
            return;
        }
        await SendLogKeepAliveAsync(server, message, cancellationToken);
    }

    private static async Task SendLogKeepAliveAsync(McpServer server, string message, CancellationToken ct)
    {
        try
        {
#pragma warning disable MCP9005 // logging is deprecated in 2026-07-28, but it's the only notification a request without a progress token can carry
            await server.SendNotificationAsync(
                NotificationMethods.LoggingMessageNotification,
                new LoggingMessageNotificationParams
                {
                    Level = LoggingLevel.Info,
                    Logger = "foragent",
                    Data = System.Text.Json.JsonSerializer.SerializeToElement(message),
                },
                McpJsonUtilities.DefaultOptions,
                ct);
#pragma warning restore MCP9005
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // The request ended meanwhile; the next attached one gets the next.
        }
    }

    private static Func<TakeoverRequest, CancellationToken, Task<TakeoverOffer>> OfferThrough(McpServer server, ILogger logger) =>
        async (request, ct) =>
        {
            try
            {
#pragma warning disable MCP9005 // inside a task, ElicitAsync goes through the task store, not a session
                var result = await server.ElicitAsync(TakeoverElicitation.Build(request), ct);
#pragma warning restore MCP9005
                return TakeoverElicitation.Parse(result);
            }
            catch (Exception ex) when (ex is InvalidOperationException or McpException && !ct.IsCancellationRequested)
            {
                logger.LogInformation(ex, "A takeover could not be offered through the task; treating it as unavailable");
                return TakeoverOffer.Unavailable;
            }
        };

    /// <summary>
    /// Sends <c>notifications/elicitation/complete</c> on <paramref name="server"/>.
    /// Best effort: on a stateless server it only reaches the client while a
    /// request stream is open, and the real signal is the tool call finishing.
    /// </summary>
    private static async Task NotifyCompletedAsync(McpServer server, string elicitationId, ILogger logger)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await server.SendNotificationAsync(
                NotificationMethods.ElicitationCompleteNotification,
                new ElicitationCompleteNotificationParams { ElicitationId = elicitationId },
                McpJsonUtilities.DefaultOptions,
                timeout.Token);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "The elicitation-complete notification could not be sent");
        }
    }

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
