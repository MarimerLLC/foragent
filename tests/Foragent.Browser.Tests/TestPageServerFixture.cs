using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Foragent.Browser.Tests;

/// <summary>
/// xUnit collection fixture that stands up a Kestrel host serving canned pages
/// plus a shared <see cref="PlaywrightBrowserHost"/>. Tests get fresh
/// <see cref="IBrowserSession"/> instances from the real factory, so they
/// exercise the same code path the agent uses in production. Chromium binaries
/// are installed on first run (cached under ~/.cache/ms-playwright).
/// </summary>
public sealed class TestPageServerFixture : IAsyncLifetime
{
    private WebApplication? _app;
    private PlaywrightBrowserHost? _browserHost;

    private int _blockedHits;

    /// <summary>The cookie <c>POST /login</c> sets.</summary>
    public const string LoginCookie = "LOGIN-COOKIE-6c2d-do-not-leak";

    private readonly List<(string User, string Password)> _logins = [];

    /// <summary>What <c>POST /login</c> received.</summary>
    public IReadOnlyList<(string User, string Password)> Logins
    {
        get { lock (_logins) return [.. _logins]; }
    }

    public IBrowserSessionFactory Factory { get; private set; } = null!;

    /// <summary>Requests that reached <c>/blocked</c>; the live-view test's allowlist must keep this at zero.</summary>
    public int BlockedHits => Volatile.Read(ref _blockedHits);
    public string BaseUrl { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        EnsureChromiumInstalled();

        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRoutingCore();
        builder.Logging.ClearProviders();

        _app = builder.Build();
        _app.UseRouting();

        _app.MapGet("/plain", () => Results.Content(
            "<html><head><title>Hello World</title></head><body>hi</body></html>", "text/html"));

        _app.MapGet("/no-title", () => Results.Content(
            "<html><body>no head here</body></html>", "text/html"));

        _app.MapGet("/entities", () => Results.Content(
            "<html><head><title>AT&amp;T &mdash; Home</title></head></html>", "text/html"));

        _app.MapGet("/js-title", () => Results.Content(
            """<!doctype html><html><head><title>initial</title><script>document.title='updated by js';</script></head><body></body></html>""",
            "text/html"));

        _app.MapGet("/redirect", () => Results.Redirect("/plain"));

        _app.MapGet("/not-found", () => Results.NotFound());

        // Step 11: a compose form for DescribeRefAsync, and a cookie round trip
        // for storage-state export/import.
        _app.MapGet("/compose", () => Results.Content(
            """
            <!doctype html><html><head><title>Compose</title></head><body>
              <form method="POST" action="/posted">
                <label for="text">Post text</label><textarea id="text" name="text"></textarea>
                <label for="pw">Password</label><input id="pw" name="pw" type="password" autocomplete="current-password">
                <button>Post</button>
              </form>
              <form method="get" action="/search"><input name="q" aria-label="Query"><button formmethod="post">Save</button></form>
              <a href="/plain">Home</a>
            </body></html>
            """, "text/html"));

        // Step 12: refs reach into frames, so DescribeRefAsync reports the
        // element's own document.
        _app.MapGet("/framed", () => Results.Content(
            """<!doctype html><html><head><title>framed</title></head><body><button>Outer</button><iframe src="/compose" width="600" height="400"></iframe></body></html>""",
            "text/html"));

        _app.MapGet("/set-cookie", (HttpContext ctx) =>
        {
            ctx.Response.Cookies.Append("foragent-session", "kept-across-contexts");
            return Results.Content("<html><head><title>set</title></head><body>set</body></html>", "text/html");
        });

        _app.MapGet("/echo-cookie", (HttpContext ctx) => Results.Content(
            $"<html><head><title>echo</title></head><body><p id=\"cookie\">{ctx.Request.Cookies["foragent-session"] ?? "none"}</p></body></html>",
            "text/html"));

        // Step 12: a page for the live view — a button and a link at fixed
        // positions, a focused input, and a ticker so the screencast keeps
        // producing frames.
        _app.MapGet("/liveview", () => Results.Content(
            """
            <!doctype html><html><head><title>live</title>
            <style>body{margin:0} #btn{position:absolute;left:0;top:0;width:200px;height:100px}
            #off{position:absolute;left:0;top:200px;display:block;width:200px;height:50px}
            #box{position:absolute;left:300px;top:0;width:200px}</style></head><body>
              <button id="btn" onclick="document.title='clicked'">Press</button>
              <input id="box" autofocus oninput="document.title='typed:'+this.value"
                     onkeydown="if(event.key==='Enter')document.title='enter:'+this.value">
              <a id="off" href="/blocked">Off the list</a>
              <p id="tick" style="position:absolute;top:300px">0</p>
              <script>let n=0;setInterval(()=>{document.getElementById('tick').textContent=String(++n)},40);</script>
            </body></html>
            """, "text/html"));

        // Step 13: a login form for the real-host secret-leak sweep. The POST
        // records what was typed (so the test knows the credential really
        // went in) and sets a session cookie, which must then never leave
        // Foragent unencrypted.
        _app.MapGet("/login", () => Results.Content(
            """
            <!doctype html><html><head><title>Sign in</title></head><body>
              <form method="POST" action="/login">
                <label for="user">Username</label><input id="user" name="user" autocomplete="username">
                <label for="pw">Password</label><input id="pw" name="pw" type="password" autocomplete="current-password">
                <button>Log in</button>
              </form>
            </body></html>
            """, "text/html"));

        _app.MapPost("/login", async (HttpContext ctx) =>
        {
            var form = await ctx.Request.ReadFormAsync();
            lock (_logins)
                _logins.Add((form["user"].ToString(), form["pw"].ToString()));
            ctx.Response.Cookies.Append("site-session", LoginCookie);
            return Results.Redirect("/welcome");
        });

        _app.MapGet("/welcome", () => Results.Content(
            "<html><head><title>Welcome</title></head><body><h1>Signed in</h1></body></html>", "text/html"));

        _app.MapGet("/blocked", () =>
        {
            Interlocked.Increment(ref _blockedHits);
            return Results.Content("<html><head><title>blocked</title></head></html>", "text/html");
        });

        await _app.StartAsync();
        var server = _app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()!.Addresses;
        BaseUrl = addresses.First().TrimEnd('/');

        _browserHost = new PlaywrightBrowserHost(NullLogger<PlaywrightBrowserHost>.Instance);
        await _browserHost.StartAsync(CancellationToken.None);
        Factory = new PlaywrightBrowserSessionFactory(_browserHost);
    }

    public async Task DisposeAsync()
    {
        if (_browserHost is not null) await _browserHost.DisposeAsync();
        if (_app is not null) await _app.DisposeAsync();
    }

    public Uri Url(string path) => new($"{BaseUrl}{path}");

    /// <summary>The shared Chromium, for tests that play a human with raw Playwright.</summary>
    internal Microsoft.Playwright.IBrowser RawBrowser => _browserHost!.Browser;

    private static void EnsureChromiumInstalled()
    {
        var exitCode = Microsoft.Playwright.Program.Main(["install", "chromium"]);
        if (exitCode != 0)
            throw new InvalidOperationException(
                $"Playwright Chromium install failed with exit code {exitCode}.");
    }
}

[CollectionDefinition("Playwright")]
public sealed class PlaywrightCollection : ICollectionFixture<TestPageServerFixture>
{
}
