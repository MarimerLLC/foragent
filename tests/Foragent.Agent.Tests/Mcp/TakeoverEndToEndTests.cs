using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Foragent.Agent.Mcp;
using Foragent.Agent.Takeover;
using Foragent.Agent.Tests.BrowserTask;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Foragent.Agent.Tests.Mcp;

/// <summary>
/// Browser takeover over real streamable HTTP (spec §5.7 item 2): the planner
/// asks for a takeover, the client gets a URL-mode elicitation pointing at a
/// live view on this server, and the test plays the human with an HTTP
/// client and a WebSocket. Covers task mode, a plain MRTR call, the claim
/// cookie, the unavailable paths, the hold timeout and the credential canary.
/// </summary>
public class TakeoverEndToEndTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private const string Reason = "Solve the captcha";

    /// <summary>The planner's script: ask for a takeover, then finish.</summary>
    private static ScriptedChatClient TakeoverModel() => new(
        ScriptedChatClient.ToolCall("request_takeover", new { reason = Reason }),
        ScriptedChatClient.ToolCall("done", new { summary = "signed in after the takeover" }),
        ScriptedChatClient.Text("stopping"));

    private static async Task<ForagentServerHarness> StartAsync(
        IChatClient? model = null, Dictionary<string, string?>? settings = null, bool takeover = true)
    {
        var server = await ForagentServerHarness.StartAsync(model ?? TakeoverModel(), settings, takeover);
        server.Browser.AgentPage.CurrentUrl = new Uri("https://social.example/login");
        return server;
    }

    private static Dictionary<string, object?> Args(string? credentialId = null)
    {
        var args = new Dictionary<string, object?>
        {
            ["intent"] = "sign in and read the feed",
            ["allowedHosts"] = new[] { "social.example" },
        };
        if (credentialId is not null)
            args["credentialId"] = credentialId;
        return args;
    }

    /// <summary>A URL elicitation the client saw, and a handler that records it and accepts.</summary>
    private sealed class Human
    {
        public TaskCompletionSource<ElicitRequestParams> Offer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Func<ElicitRequestParams?, CancellationToken, ValueTask<ElicitResult>> Handler(string action = "accept") =>
            (request, _) =>
            {
                if (request is { Mode: "url" })
                    Offer.TrySetResult(request);
                return ValueTask.FromResult(new ElicitResult { Action = action });
            };
    }

    /// <summary>A browser for the human: keeps its cookies, never follows redirects.</summary>
    private static HttpClient Browser(CookieContainer? cookies = null) =>
        new(new HttpClientHandler { CookieContainer = cookies ?? new CookieContainer(), AllowAutoRedirect = false });

    /// <summary>What the page's script does on load: claim the takeover for this browser.</summary>
    private static Task<HttpResponseMessage> ClaimAsync(
        HttpClient browser, string url, string? origin = null, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url + "/claim")
        {
            Content = new StringContent("{}", Encoding.UTF8, contentType),
        };
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        return browser.SendAsync(request);
    }

    /// <summary>A human opening the link: the page loads, then its script claims the takeover.</summary>
    private static async Task OpenAsync(HttpClient browser, string url)
    {
        using (var page = await browser.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        using var claim = await ClaimAsync(browser, url);
        Assert.Equal(HttpStatusCode.NoContent, claim.StatusCode);
    }

    private static async Task<HttpStatusCode> CompleteAsync(HttpClient browser, string url, string outcome)
    {
        using var response = await browser.PostAsync(url + "/complete",
            new StringContent(JsonSerializer.Serialize(new { outcome }), Encoding.UTF8, "application/json"));
        return response.StatusCode;
    }

    private static JsonElement Structured(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        return Assert.IsType<JsonElement>(result.StructuredContent);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        for (var i = 0; i < 400 && !condition(); i++)
            await Task.Delay(25);
        Assert.True(condition(), $"timed out waiting for: {what}");
    }

    // ── Task mode ────────────────────────────────────────────────────────

    [Fact]
    public async Task TaskMode_UrlElicitation_HumanFinishes_TaskIsDone_AndTheSessionIsSaved()
    {
        await using var server = await StartAsync();
        var human = new Human();
        var client = await server.ConnectAsync(elicit: human.Handler(), urlElicitation: true);

        var call = client.CallToolWithPollingAsync(
            ForagentServerHarness.Call(ForagentTools.BrowserTaskName, Args(ForagentServerHarness.CanaryCredentialId)), 20).AsTask();

        var offer = await human.Offer.Task.WaitAsync(Timeout);
        Assert.Equal("url", offer.Mode);
        Assert.StartsWith(new Uri(server.BaseUri, "/takeover/").ToString(), offer.Url);
        Assert.False(string.IsNullOrEmpty(offer.ElicitationId));
        Assert.Contains(Reason, offer.Message);
        Assert.Contains("social.example", offer.Message);
        Assert.DoesNotContain("/takeover/", offer.Message);

        using var browser = Browser();
        using (var page = await browser.GetAsync(offer.Url))
        {
            Assert.Equal(HttpStatusCode.OK, page.StatusCode);
            Assert.Contains(Reason, await page.Content.ReadAsStringAsync());
            Assert.Equal("no-referrer", page.Headers.GetValues("Referrer-Policy").Single());
            Assert.Contains("no-store", page.Headers.CacheControl!.ToString());
            // Serving the page claims nothing.
            Assert.False(page.Headers.Contains("Set-Cookie"));
        }
        using (var claim = await ClaimAsync(browser, offer.Url!))
        {
            Assert.Equal(HttpStatusCode.NoContent, claim.StatusCode);
            var setCookie = claim.Headers.GetValues("Set-Cookie").Single();
            Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("path=" + new Uri(offer.Url!).AbsolutePath, setCookie, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(HttpStatusCode.NoContent, await CompleteAsync(browser, offer.Url!, "done"));

        var result = await call.WaitAsync(Timeout);
        var structured = Structured(result);
        Assert.Equal("done", structured.GetProperty("status").GetString());
        Assert.DoesNotContain("/takeover/", result.Content.OfType<TextContentBlock>().Single().Text);

        var saved = await server.SavedSessions.LoadAsync(ForagentServerHarness.CallerId, ForagentServerHarness.CanaryCredentialId);
        Assert.Equal(server.Browser.ExportedState, saved?.Json);
        // The takeover ended with the gate: its link is dead.
        await WaitUntilAsync(() => server.Takeovers.Count == 0, "the takeover to be removed");
        using var after = await browser.GetAsync(offer.Url);
        Assert.Equal(HttpStatusCode.NotFound, after.StatusCode);
    }

    // ── Plain MRTR call ──────────────────────────────────────────────────

    [Fact]
    public async Task PlainCall_TheParkedRunTakesTheOffer_AndFinishesAfterTheHuman()
    {
        await using var server = await StartAsync();
        var human = new Human();
        var client = await server.ConnectAsync(elicit: human.Handler(), urlElicitation: true);

        var call = client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask();
        var offer = await human.Offer.Task.WaitAsync(Timeout);
        Assert.Equal("url", offer.Mode);

        using var browser = Browser();
        await OpenAsync(browser, offer.Url!);
        Assert.Equal(HttpStatusCode.NoContent, await CompleteAsync(browser, offer.Url!, "done"));

        Assert.Equal("done", Structured(await call.WaitAsync(Timeout)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task PlainCall_HumanCancelsInTheView_IsRejected()
    {
        await using var server = await StartAsync();
        var human = new Human();
        var client = await server.ConnectAsync(elicit: human.Handler(), urlElicitation: true);

        var call = client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask();
        var offer = await human.Offer.Task.WaitAsync(Timeout);
        using var browser = Browser();
        await OpenAsync(browser, offer.Url!);
        Assert.Equal(HttpStatusCode.NoContent, await CompleteAsync(browser, offer.Url!, "cancel"));

        var structured = Structured(await call.WaitAsync(Timeout));
        Assert.Equal("rejected", structured.GetProperty("status").GetString());
        Assert.Contains("couldn't finish", structured.GetProperty("summary").GetString());
    }

    [Fact]
    public async Task DeclinedOffer_IsRejected_AndNothingIsServed()
    {
        await using var server = await StartAsync();
        var human = new Human();
        var client = await server.ConnectAsync(elicit: human.Handler("decline"), urlElicitation: true);

        var structured = Structured(await client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask().WaitAsync(Timeout));

        Assert.Equal("rejected", structured.GetProperty("status").GetString());
        Assert.Contains("declined", structured.GetProperty("summary").GetString());
        var offer = await human.Offer.Task.WaitAsync(Timeout);
        await WaitUntilAsync(() => server.Takeovers.Count == 0, "the takeover to be removed");
        using var browser = Browser();
        using var page = await browser.GetAsync(offer.Url);
        Assert.Equal(HttpStatusCode.NotFound, page.StatusCode);
    }

    // ── The link: claim cookie, tampering, the socket ────────────────────

    [Fact]
    public async Task Link_IsClaimedByTheFirstBrowser_TamperedTokensAre404_AndTheSocketNeedsTheCookie()
    {
        await using var server = await StartAsync();
        var human = new Human();
        var client = await server.ConnectAsync(elicit: human.Handler(), urlElicitation: true);
        var call = client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask();
        var offer = await human.Offer.Task.WaitAsync(Timeout);
        var url = offer.Url!;

        var cookies = new CookieContainer();
        using var first = Browser(cookies);
        using var other = Browser();
        // A link-preview or safe-link scanner fetches the page first. It runs
        // no script, so it never claims, and the human still can.
        using (var scanner = Browser())
        using (var preview = await scanner.GetAsync(url))
            Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        // Another site can't claim it for its visitor, nor can a plain form post.
        using (var crossSiteClaim = await ClaimAsync(other, url, origin: "https://evil.example"))
            Assert.Equal(HttpStatusCode.Forbidden, crossSiteClaim.StatusCode);
        using (var formClaim = await ClaimAsync(other, url, contentType: "application/x-www-form-urlencoded"))
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, formClaim.StatusCode);

        await OpenAsync(first, url);
        // The claimed browser can reload and claim again; any other browser can't open it.
        await OpenAsync(first, url);
        using (var second = await other.GetAsync(url))
            Assert.Equal(HttpStatusCode.Gone, second.StatusCode);
        using (var secondClaim = await ClaimAsync(other, url))
            Assert.Equal(HttpStatusCode.Gone, secondClaim.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await CompleteAsync(other, url, "done"));

        var token = new Uri(url).Segments[^1];
        var tampered = url[..^token.Length] + token[..^2] + (token[^2] == 'A' ? 'B' : 'A') + token[^1];
        using (var bad = await other.GetAsync(tampered))
            Assert.Equal(HttpStatusCode.NotFound, bad.StatusCode);
        using (var unknown = await other.GetAsync(new Uri(server.BaseUri, "/takeover/not-a-token")))
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var wsUrl = new Uri(url.Replace("http://", "ws://") + "/ws");
        using (var stranger = new ClientWebSocket())
            await Assert.ThrowsAnyAsync<WebSocketException>(() => stranger.ConnectAsync(wsUrl, CancellationToken.None));
        // The right cookie from another site's page is refused too.
        using (var crossSite = new ClientWebSocket())
        {
            crossSite.Options.Cookies = cookies;
            crossSite.Options.SetRequestHeader("Origin", "https://evil.example");
            await Assert.ThrowsAnyAsync<WebSocketException>(() => crossSite.ConnectAsync(wsUrl, CancellationToken.None));
        }

        // With the cookie: frames out, input in.
        using (var socket = new ClientWebSocket())
        {
            socket.Options.Cookies = cookies;
            await socket.ConnectAsync(wsUrl, CancellationToken.None).WaitAsync(Timeout);
            var (sizeType, sizeText) = await ReceiveAsync(socket);
            Assert.Equal(WebSocketMessageType.Text, sizeType);
            Assert.Equal(1280, JsonDocument.Parse(sizeText).RootElement.GetProperty("w").GetInt32());
            var (frameType, _) = await ReceiveAsync(socket);
            Assert.Equal(WebSocketMessageType.Binary, frameType);

            await SendAsync(socket, new { t = "mouse", a = "click", x = 10, y = 20, b = "left", c = 1 });
            await SendAsync(socket, new { t = "key", a = "press", k = "Enter" });
            await SendAsync(socket, new { t = "text", s = "hunter2" });
            await SendAsync(socket, new { t = "bogus" });
            var view = server.Browser.AgentPage.LiveViews.Single();
            await WaitUntilAsync(() => view.Inputs.Count >= 3, "input to reach the live view");
            Assert.Equal(["mouse:Click:10,20", "key:Press:Enter", "text:7"], view.Inputs);
        }

        Assert.Equal(HttpStatusCode.NoContent, await CompleteAsync(first, url, "done"));
        Assert.Equal("done", Structured(await call.WaitAsync(Timeout)).GetProperty("status").GetString());
        await WaitUntilAsync(() => server.Browser.AgentPage.LiveViews.Single().Disposed, "the live view to close");
        using var ended = await first.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, ended.StatusCode);
    }

    // ── Long takeovers on a plain call ───────────────────────────────────

    [Fact]
    public async Task PlainCall_ATakeoverLongerThanTheClientsHttpTimeout_StillFinishes()
    {
        await using var server = await StartAsync(settings: new() { ["ForagentHold:KeepAliveInterval"] = "00:00:00.500" });
        var human = new Human();
        // HttpClient's timeout covers a request until its response headers
        // arrive; the human takes twice that.
        var client = await server.ConnectAsync(elicit: human.Handler(), urlElicitation: true, httpTimeout: TimeSpan.FromSeconds(2));

        var call = client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask();
        var offer = await human.Offer.Task.WaitAsync(Timeout);
        using var browser = Browser();
        await OpenAsync(browser, offer.Url!);
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(HttpStatusCode.NoContent, await CompleteAsync(browser, offer.Url!, "done"));

        Assert.Equal("done", Structured(await call.WaitAsync(Timeout)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task UrlOnlyClient_CanTakeOver_ButIsNotAskedAFormConfirmation()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("request_takeover", new { reason = Reason }),
            ScriptedChatClient.ToolCall("confirm", new { @ref = "e5", action = "Publish post", summary = "Posts." }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await StartAsync(model);
        server.Browser.AgentPage.Descriptions["e5"] = FakeBrowserAgentPage.PostButton();
        var seen = new List<string?>();
        var human = new Human();
        var handler = human.Handler();
        var client = await server.ConnectAsync(
            elicit: (request, ct) =>
            {
                lock (seen)
                    seen.Add(request?.Mode);
                return handler(request, ct);
            },
            urlOnly: true);

        var call = client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask();
        var offer = await human.Offer.Task.WaitAsync(Timeout);
        using var browser = Browser();
        await OpenAsync(browser, offer.Url!);
        Assert.Equal(HttpStatusCode.NoContent, await CompleteAsync(browser, offer.Url!, "done"));

        var structured = Structured(await call.WaitAsync(Timeout));
        // The confirmation that follows can't be asked as a form: rejected
        // with guidance, never sent to a client that said it can't answer it.
        Assert.Equal("rejected", structured.GetProperty("status").GetString());
        Assert.Contains("supports elicitation", structured.GetProperty("summary").GetString());
        Assert.Equal(["url"], seen);
        Assert.Empty(server.Browser.AgentPage.Clicks);
    }

    // ── No way to take over ──────────────────────────────────────────────

    [Fact]
    public async Task FormOnlyClient_IsRejected_WithGuidance_AndNoTakeoverIsOpened()
    {
        await using var server = await StartAsync();
        var seen = new List<ElicitRequestParams?>();
        // Like RockBot today: an elicitation handler, form mode only.
        var client = await server.ConnectAsync(elicit: ForagentServerHarness.Answer("approve", seen));

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask().WaitAsync(Timeout);

        var structured = Structured(result);
        Assert.Equal("rejected", structured.GetProperty("status").GetString());
        Assert.Contains("URL-mode elicitation", structured.GetProperty("summary").GetString());
        Assert.Empty(seen);
        Assert.Equal(0, server.Takeovers.Opened);
        Assert.DoesNotContain("/takeover/", result.Content.OfType<TextContentBlock>().Single().Text);
    }

    [Fact]
    public async Task NoPublicBaseUrl_IsRejected_WithAConfigurationHint()
    {
        await using var server = await StartAsync(takeover: false);
        var human = new Human();
        var client = await server.ConnectAsync(elicit: human.Handler(), urlElicitation: true);

        var structured = Structured(await client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask().WaitAsync(Timeout));

        Assert.Equal("rejected", structured.GetProperty("status").GetString());
        Assert.Contains("Takeover:PublicBaseUrl", structured.GetProperty("summary").GetString());
        Assert.False(human.Offer.Task.IsCompleted);
    }

    // ── Hold timeout ─────────────────────────────────────────────────────

    [Fact]
    public async Task HoldTimeout_DuringATakeover_IsSuspended_AndTheLiveViewCloses()
    {
        await using var server = await StartAsync(settings: new() { ["ForagentHold:HoldTimeout"] = "00:00:02" });
        var human = new Human();
        var client = await server.ConnectAsync(elicit: human.Handler(), urlElicitation: true);

        var call = client.CallToolAsync(ForagentTools.BrowserTaskName, Args()).AsTask();
        var offer = await human.Offer.Task.WaitAsync(Timeout);
        var cookies = new CookieContainer();
        using var browser = Browser(cookies);
        await OpenAsync(browser, offer.Url!);
        using var socket = new ClientWebSocket();
        socket.Options.Cookies = cookies;
        await socket.ConnectAsync(new Uri(offer.Url!.Replace("http://", "ws://") + "/ws"), CancellationToken.None);
        await WaitUntilAsync(() => server.Browser.AgentPage.LiveViews.Count == 1, "the live view to open");
        // The human never presses Done.

        var structured = Structured(await call.WaitAsync(Timeout));

        Assert.Equal("suspended", structured.GetProperty("status").GetString());
        Assert.False(string.IsNullOrEmpty(structured.GetProperty("sessionRef").GetString()));
        await WaitUntilAsync(() => server.Browser.AgentPage.LiveViews.Single().Disposed, "the live view to close");
    }

    // ── Credential canary ────────────────────────────────────────────────

    [Fact]
    public async Task FillCredential_TheSecretNeverAppearsInAnyMcpPayload()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("snapshot"),
            ScriptedChatClient.ToolCall("fill_credential", new { @ref = "e1", field = "identifier" }),
            ScriptedChatClient.ToolCall("fill_credential", new { @ref = "e2", field = "password" }),
            ScriptedChatClient.ToolCall("click", new { @ref = "e3" }),
            ScriptedChatClient.ToolCall("done", new { summary = "signed in" }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await StartAsync(model);
        var page = server.Browser.AgentPage;
        page.Descriptions["e1"] = FakeBrowserAgentPage.TextBox("Username", path: "#user");
        page.Descriptions["e2"] = FakeBrowserAgentPage.TextBox("Password", type: "password", path: "#pw");
        page.Descriptions["e3"] = FakeBrowserAgentPage.PostButton("Sign in", path: "#go");
        var recorder = new RecordingHandler();
        var client = await server.ConnectAsync(recorder: recorder);

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, Args(ForagentServerHarness.CanaryCredentialId))
            .AsTask().WaitAsync(Timeout);

        Assert.Equal("done", Structured(result).GetProperty("status").GetString());
        // The password was typed (by length), and the login submit went through without a confirmation.
        Assert.Contains($"type:e2:{ForagentServerHarness.CanarySecret.Length}", page.Actions);
        Assert.Equal(["e3"], page.Clicks);
        Assert.NotEmpty(recorder.Bodies);
        Assert.All(recorder.Bodies, body => Assert.DoesNotContain(ForagentServerHarness.CanarySecret, body));
        Assert.DoesNotContain(ForagentServerHarness.CanarySecret,
            JsonSerializer.Serialize(model.LastMessages, AIJsonUtilities.DefaultOptions));
    }

    [Fact]
    public async Task ACredentialBoundToAnotherTenant_ReadsAsNotConfigured()
    {
        var model = new ScriptedChatClient(
            ScriptedChatClient.ToolCall("fill_credential", new { @ref = "e2", field = "password" }),
            ScriptedChatClient.ToolCall("done", new { summary = "gave up" }),
            ScriptedChatClient.Text("stopping"));
        await using var server = await StartAsync(model);
        server.Browser.AgentPage.Descriptions["e2"] = FakeBrowserAgentPage.TextBox("Password", type: "password", path: "#pw");
        // Another tenant's key, asking for the canary credential by id: outside
        // its namespace (spec §7.5), so the same answer as an unknown id, and
        // no browsing at all.
        var client = await server.ConnectAsync(ForagentServerHarness.OtherApiKey);

        var result = await client.CallToolAsync(ForagentTools.BrowserTaskName, Args(ForagentServerHarness.CanaryCredentialId))
            .AsTask().WaitAsync(Timeout);
        var unknown = await client.CallToolAsync(ForagentTools.BrowserTaskName, Args("no-such-credential"))
            .AsTask().WaitAsync(Timeout);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Equal($"Credential '{ForagentServerHarness.CanaryCredentialId}' is not configured.", text);
        Assert.Equal(
            Assert.IsType<TextContentBlock>(Assert.Single(unknown.Content)).Text.Replace("no-such-credential", ForagentServerHarness.CanaryCredentialId),
            text);
        Assert.Empty(server.Browser.AgentPage.Actions);
        Assert.Null(model.FirstOptions);
    }
    private static async Task<(WebSocketMessageType Type, string Text)> ReceiveAsync(WebSocket socket)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(Timeout);
            ms.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);
        return (result.MessageType, Encoding.UTF8.GetString(ms.ToArray()));
    }

    private static Task SendAsync(WebSocket socket, object message) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(message)), WebSocketMessageType.Text, true, CancellationToken.None);
}
