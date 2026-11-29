using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Foragent.Browser;
using Foragent.Capabilities.Takeover;

namespace Foragent.Agent.Takeover;

/// <summary>
/// The takeover web surface (spec §5.7 item 2): a page with a live view of
/// the task's browser, a WebSocket that streams frames out and input in, and
/// a completion endpoint for the page's "Done" / "I can't do this" buttons.
/// </summary>
/// <remarks>
/// <para>
/// The link's token is the capability, so the routes are anonymous. The first
/// browser to *run the page* claims it: the page's script POSTs
/// <c>/claim</c> and gets an HttpOnly, SameSite=Strict cookie (Secure on
/// https) scoped to the takeover's path, holding a 128-bit secret. The socket
/// and completion endpoints require it. A plain GET never claims, so a link
/// preview or safe-link scanner that fetches the URL first doesn't lock the
/// human out. Once claimed, any other browser gets 410. An expired,
/// tampered, unknown or ended token gets 404, with no detail.
/// </para>
/// <para>
/// Responses are never cached, never sent as a referrer (the token is in the
/// URL) and can't be framed. Input content is never logged.
/// </para>
/// </remarks>
public static class TakeoverEndpoints
{
    /// <summary>The claim cookie's name.</summary>
    public const string ClaimCookie = "foragent_takeover";

    private const int MaxMessageBytes = 16 * 1024;
    private const int MaxTextLength = 4096;

    /// <summary>
    /// Maps <c>/takeover/{token}</c>, <c>/takeover/{token}/claim</c>,
    /// <c>/takeover/{token}/ws</c> and <c>/takeover/{token}/complete</c>. Needs <c>app.UseWebSockets()</c>
    /// before it. Logs a warning when <c>Takeover:PublicBaseUrl</c> isn't set.
    /// </summary>
    public static IEndpointConventionBuilder MapForagentTakeover(this IEndpointRouteBuilder endpoints)
    {
        var registry = endpoints.ServiceProvider.GetRequiredService<TakeoverRegistry>();
        if (!registry.IsConfigured)
        {
            endpoints.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(TakeoverEndpoints))
                .LogWarning(
                    "Takeover:PublicBaseUrl is not set, so browser takeover is unavailable: a task that hits a login "
                    + "wall, captcha or 2FA prompt ends 'rejected'. Set it to the URL a human's browser reaches "
                    + "Foragent on (e.g. http://localhost:5210).");
        }

        var group = endpoints.MapGroup("/takeover").AllowAnonymous();
        group.MapGet("/{token}", PageAsync);
        group.MapPost("/{token}/claim", ClaimAsync);
        group.MapGet("/{token}/ws", SocketAsync);
        group.MapPost("/{token}/complete", CompleteAsync);
        return group;
    }

    private static IResult PageAsync(string token, HttpContext context, TakeoverRegistry registry)
    {
        SetCommonHeaders(context.Response);
        if (registry.Resolve(token) is not { } entry)
            return NotFound();

        // Serving the page claims nothing: a scanner that fetches the link
        // runs no script, so it never POSTs /claim.
        if (entry.IsClaimed && !entry.IsClaimedBy(context.Request.Cookies[ClaimCookie]))
            return AlreadyClaimed();

        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        context.Response.Headers.ContentSecurityPolicy =
            $"default-src 'self'; script-src 'nonce-{nonce}'; style-src 'nonce-{nonce}'; img-src 'self' blob: data:; "
            + "connect-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        return Results.Content(TakeoverPage.Render(entry.Reason, entry.PageHost, nonce), "text/html; charset=utf-8");
    }

    /// <summary>
    /// The page's script claims the takeover for this browser. Same-origin and
    /// JSON only, so another site can't claim it with a form post.
    /// </summary>
    private static IResult ClaimAsync(string token, HttpContext context, TakeoverRegistry registry)
    {
        SetCommonHeaders(context.Response);
        if (registry.Resolve(token) is not { } entry)
            return NotFound();
        if (!IsSameOrigin(context, entry))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
        if (entry.IsClaimedBy(context.Request.Cookies[ClaimCookie]))
            return Results.NoContent();
        if (entry.TryClaim() is not { } secret)
            return AlreadyClaimed();

        context.Response.Cookies.Append(ClaimCookie, secret, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Secure = entry.Secure || context.Request.IsHttps,
            Path = entry.CookiePath,
            MaxAge = entry.ExpiresAt - registry.Now,
            IsEssential = true,
        });
        return Results.NoContent();
    }

    private static IResult AlreadyClaimed() =>
        Results.Text("This takeover link was already opened in another browser.", "text/plain", statusCode: 410);

    private static async Task<IResult> CompleteAsync(string token, HttpContext context, TakeoverRegistry registry)
    {
        SetCommonHeaders(context.Response);
        if (registry.Resolve(token) is not { } entry)
            return NotFound();
        if (!entry.IsClaimedBy(context.Request.Cookies[ClaimCookie]) || !IsSameOrigin(context, entry))
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        if (context.Request.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) != true)
            return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

        string? outcome;
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            outcome = body.RootElement.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String
                ? o.GetString()
                : null;
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }

        TakeoverEnd? end = outcome switch
        {
            "done" => TakeoverEnd.Done,
            "cancel" => TakeoverEnd.Cancelled,
            _ => null,
        };
        if (end is null)
            return Results.BadRequest();
        entry.Complete(end.Value);
        return Results.NoContent();
    }

    private static async Task SocketAsync(string token, HttpContext context, TakeoverRegistry registry, ILoggerFactory loggers)
    {
        SetCommonHeaders(context.Response);
        if (registry.Resolve(token) is not { } entry)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        // The cookie is SameSite=Strict, and a browser's handshake names its
        // page's origin: refuse one from anywhere but the takeover page.
        if (!entry.IsClaimedBy(context.Request.Cookies[ClaimCookie]) || !IsSameOrigin(context, entry))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var logger = loggers.CreateLogger(typeof(TakeoverEndpoints));
        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var viewer = entry.BeginViewer(context.RequestAborted);
        await RunViewerAsync(socket, entry, viewer.Token, logger);
    }

    /// <summary>
    /// Streams frames to the socket and applies the input it sends until the
    /// takeover ends, a newer viewer replaces this one, or the socket closes.
    /// The live view runs only while a viewer is connected.
    /// </summary>
    private static async Task RunViewerAsync(WebSocket socket, TakeoverEntry entry, CancellationToken ct, ILogger logger)
    {
        using var sendLock = new SemaphoreSlim(1, 1);
        var size = (Width: 0, Height: 0);

        async Task SendFrameAsync(LiveViewFrame frame)
        {
            if (ct.IsCancellationRequested || socket.State != WebSocketState.Open)
                return;
            await sendLock.WaitAsync(ct);
            try
            {
                if ((frame.Width, frame.Height) != size)
                {
                    size = (frame.Width, frame.Height);
                    var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { w = frame.Width, h = frame.Height }));
                    await socket.SendAsync(json, WebSocketMessageType.Text, endOfMessage: true, ct);
                }
                // Awaited: a slow viewer holds the frame ack, which slows the stream.
                await socket.SendAsync(frame.Jpeg, WebSocketMessageType.Binary, endOfMessage: true, ct);
            }
            finally
            {
                sendLock.Release();
            }
        }

        ILiveView? live = null;
        try
        {
            live = await entry.Page.OpenLiveViewAsync(SendFrameAsync, ct);
            var buffer = new byte[MaxMessageBytes];
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                var (type, length) = await ReceiveMessageAsync(socket, buffer, ct);
                if (type == WebSocketMessageType.Close)
                    break;
                if (type != WebSocketMessageType.Text || length < 0)
                    continue;
                await ApplyInputAsync(live, buffer.AsMemory(0, length), ct, logger);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            // The takeover ended, a reload replaced this viewer, or the socket dropped.
        }
        finally
        {
            if (live is not null)
                await live.DisposeAsync();
            // A frame may still be mid-send: a WebSocket allows one send at a
            // time, and the close is a send. Wait for it briefly first.
            var locked = await sendLock.WaitAsync(TimeSpan.FromSeconds(2));
            try
            {
                await TryCloseAsync(socket, entry.IsEnded ? "ended" : "closed");
            }
            finally
            {
                if (locked)
                    sendLock.Release();
            }
        }
    }

    /// <summary>One whole message; length -1 when it was larger than the buffer (skipped).</summary>
    private static async Task<(WebSocketMessageType Type, int Length)> ReceiveMessageAsync(
        WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        var overflow = false;
        while (true)
        {
            var segment = overflow ? new ArraySegment<byte>(buffer) : new ArraySegment<byte>(buffer, length, buffer.Length - length);
            if (segment.Count == 0)
            {
                overflow = true;
                segment = new ArraySegment<byte>(buffer);
            }
            var result = await socket.ReceiveAsync(segment, ct);
            if (result.MessageType == WebSocketMessageType.Close)
                return (WebSocketMessageType.Close, 0);
            if (!overflow)
                length += result.Count;
            if (result.EndOfMessage)
                return (result.MessageType, overflow ? -1 : length);
        }
    }

    /// <summary>
    /// Applies one input message: <c>{t:"mouse",a,x,y,b,c}</c>,
    /// <c>{t:"wheel",dx,dy}</c>, <c>{t:"key",a,k}</c> or <c>{t:"text",s}</c>.
    /// A malformed message or one the page rejects (an unknown key name) is
    /// skipped. Nothing about its content is logged.
    /// </summary>
    internal static async Task ApplyInputAsync(ILiveView live, ReadOnlyMemory<byte> message, CancellationToken ct, ILogger logger)
    {
        try
        {
            using var doc = JsonDocument.Parse(message);
            var root = doc.RootElement;
            switch (Str(root, "t"))
            {
                case "mouse" when ParseMouse(Str(root, "a")) is { } action:
                    await live.MouseAsync(new LiveMouseEvent(
                        action, Num(root, "x"), Num(root, "y"), Str(root, "b") ?? "left", (int)Math.Max(1, Num(root, "c", 1))), ct);
                    break;
                case "wheel":
                    await live.WheelAsync(Clamp(Num(root, "dx")), Clamp(Num(root, "dy")), ct);
                    break;
                case "key" when ParseKey(Str(root, "a")) is { } keyAction && Str(root, "k") is { Length: > 0 and <= 32 } key:
                    await live.KeyAsync(new LiveKeyEvent(keyAction, key), ct);
                    break;
                case "text" when Str(root, "s") is { Length: > 0 and <= MaxTextLength } text:
                    await live.InsertTextAsync(text, ct);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not ObjectDisposedException)
        {
            // Malformed JSON, or input the page rejects (Playwright reports an
            // unknown key name as its own exception type). Type only — never
            // the content.
            logger.LogDebug("Takeover input skipped ({Error})", ex.GetType().Name);
        }
    }

    private static double Clamp(double delta) => Math.Clamp(delta, -5000, 5000);

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double Num(JsonElement e, string name, double fallback = 0) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d)
            ? d
            : fallback;

    private static LiveMouseAction? ParseMouse(string? action) => action switch
    {
        "move" => LiveMouseAction.Move,
        "down" => LiveMouseAction.Down,
        "up" => LiveMouseAction.Up,
        "click" => LiveMouseAction.Click,
        _ => null,
    };

    private static LiveKeyAction? ParseKey(string? action) => action switch
    {
        "down" => LiveKeyAction.Down,
        "up" => LiveKeyAction.Up,
        "press" => LiveKeyAction.Press,
        _ => null,
    };

    private static async Task TryCloseAsync(WebSocket socket, string reason)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived))
            return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, reason, timeout.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException
                                       or InvalidOperationException)
        {
            // Already closing, aborted, or a send still outstanding: the
            // client sees the connection drop, which the page handles.
        }
    }

    /// <summary>
    /// True when the request has no <c>Origin</c> (not from a browser page)
    /// or its origin is the takeover link's: the public base URL's scheme,
    /// host and port.
    /// </summary>
    internal static bool IsSameOrigin(HttpContext context, TakeoverEntry entry)
    {
        var origin = context.Request.Headers.Origin.ToString();
        if (string.IsNullOrEmpty(origin))
            return true;
        return Uri.TryCreate(origin, UriKind.Absolute, out var o)
            && string.Equals(o.Scheme, entry.Url.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(o.Host, entry.Url.Host, StringComparison.OrdinalIgnoreCase)
            && o.Port == entry.Url.Port;
    }

    private static IResult NotFound() => Results.Text("Not found.", "text/plain", statusCode: 404);

    private static void SetCommonHeaders(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers.XFrameOptions = "DENY";
        response.Headers.XContentTypeOptions = "nosniff";
    }
}
