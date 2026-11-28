using Foragent.Agent.Takeover;
using Foragent.Capabilities;
using Foragent.Capabilities.Takeover;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Xunit;

namespace Foragent.Browser.Tests;

/// <summary>
/// The takeover page end to end in real Chromium (spec §5.7 item 2): a second
/// browser opens the link, the page's script connects its WebSocket under the
/// CSP, a click on the canvas lands on the agent page at the same spot, and
/// Done completes the takeover.
/// </summary>
[Collection("Playwright")]
public class TakeoverPageBrowserTests(TestPageServerFixture fixture)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    private sealed record Caller(string CallerId, string TenantId, bool AllowConfirmNever = false) : ICallerContext;

    [Fact]
    public async Task TheHumanSeesThePage_ClicksThroughTheCanvas_AndPressesDone()
    {
        await using var app = await StartTakeoverHostAsync();

        await using var agentSession = await fixture.Factory.CreateSessionAsync(_ => true);
        await using var agentPage = await agentSession.OpenAgentPageAsync();
        await agentPage.NavigateAsync(fixture.Url("/liveview"));

        var registry = app.Services.GetRequiredService<TakeoverRegistry>();
        await using var takeover = (await registry.OpenAsync(
            agentPage, new Caller("caller", "tenant"), "Press the button", TimeSpan.FromMinutes(2)))!;

        var consoleErrors = new List<string>();
        await using var humanContext = await fixture.RawBrowser.NewContextAsync();
        var human = await humanContext.NewPageAsync();
        human.Console += (_, message) =>
        {
            if (message.Type == "error")
                consoleErrors.Add(message.Text);
        };

        await human.GotoAsync(takeover.Url.ToString());
        Assert.Equal("Press the button", await human.Locator("header strong").InnerTextAsync());
        await human.WaitForFunctionAsync(
            "() => document.getElementById('status').textContent.startsWith('Connected')",
            null, new PageWaitForFunctionOptions { Timeout = (float)Timeout.TotalMilliseconds });
        // The first frame resizes the canvas to the agent page's 1280x720 viewport.
        await human.WaitForFunctionAsync(
            "() => document.getElementById('view').height === 720",
            null, new PageWaitForFunctionOptions { Timeout = (float)Timeout.TotalMilliseconds });

        // Click the canvas where the agent page's button is (50, 50 in its CSS pixels).
        // The canvas is taller than the human's viewport: focusing it must not
        // scroll it out from under the pointer.
        var box = (await human.Locator("#view").BoundingBoxAsync())!;
        await human.Mouse.ClickAsync(box.X + 50 * box.Width / 1280, box.Y + 50 * box.Height / 720);
        Assert.Equal("clicked", await WaitForTitleAsync(agentPage, "clicked"));

        // Then the input (at 350, 10) and some typing.
        await human.Mouse.ClickAsync(box.X + 350 * box.Width / 1280, box.Y + 10 * box.Height / 720);
        await human.Keyboard.TypeAsync("ab");
        Assert.Equal("typed:ab", await WaitForTitleAsync(agentPage, "typed:ab"));

        await human.ClickAsync("#done");
        Assert.Equal(TakeoverEnd.Done, await takeover.Completion.WaitAsync(Timeout));
        Assert.Empty(consoleErrors);
    }

    private static async Task<string?> WaitForTitleAsync(IBrowserAgentPage page, string expected)
    {
        string? title = null;
        for (var i = 0; i < 100; i++)
        {
            title = await page.GetTitleAsync();
            if (title == expected)
                break;
            await Task.Delay(50);
        }
        return title;
    }

    /// <summary>
    /// A host serving only the takeover endpoints. The public URL must be
    /// known before start, so the port is picked up front, and picked again if
    /// someone else took it first.
    /// </summary>
    private static async Task<WebApplication> StartTakeoverHostAsync()
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = FreePort();
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            builder.Logging.ClearProviders();
            builder.Services.AddOptions<TakeoverOptions>().Configure(o => o.PublicBaseUrl = $"http://127.0.0.1:{port}");
            builder.Services.AddSingleton<TakeoverRegistry>();
            var app = builder.Build();
            app.UseWebSockets();
            app.MapForagentTakeover();
            try
            {
                await app.StartAsync();
                return app;
            }
            catch (IOException) when (attempt < 5)
            {
                await app.DisposeAsync();
            }
        }
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        return ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    }
}
