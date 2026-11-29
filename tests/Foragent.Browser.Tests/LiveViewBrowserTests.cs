using Xunit;

namespace Foragent.Browser.Tests;

/// <summary>
/// The live view step 12's takeover streams (spec §5.7 item 2), against real
/// Chromium: a CDP screencast out, mouse and keyboard in, and the context's
/// allowlist still enforced for navigation the human starts.
/// </summary>
[Collection("Playwright")]
public class LiveViewBrowserTests(TestPageServerFixture fixture)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private sealed class Frames
    {
        private readonly List<LiveViewFrame> _frames = [];
        public readonly TaskCompletionSource First = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Count
        {
            get { lock (_frames) return _frames.Count; }
        }

        public LiveViewFrame Latest
        {
            get { lock (_frames) return _frames[^1]; }
        }

        public Task OnFrame(LiveViewFrame frame)
        {
            lock (_frames)
                _frames.Add(frame);
            First.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private async Task<(IBrowserSession Session, IBrowserAgentPage Page)> OpenAsync(Func<Uri, bool>? allowed = null)
    {
        var session = await fixture.Factory.CreateSessionAsync(allowed ?? (_ => true));
        var page = await session.OpenAgentPageAsync();
        await page.NavigateAsync(fixture.Url("/liveview"));
        return (session, page);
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

    [Fact]
    public async Task EmitsJpegFrames_WithTheViewportSize()
    {
        var (session, page) = await OpenAsync();
        await using var _ = session;
        var frames = new Frames();

        await using var view = await page.OpenLiveViewAsync(frames.OnFrame);
        await frames.First.Task.WaitAsync(Timeout);

        var frame = frames.Latest;
        Assert.True(frame.Jpeg.Length > 100);
        Assert.Equal(0xFF, frame.Jpeg.Span[0]);
        Assert.Equal(0xD8, frame.Jpeg.Span[1]);
        Assert.InRange(frame.Width, 200, 4000);
        Assert.InRange(frame.Height, 200, 4000);
    }

    [Fact]
    public async Task MouseClick_AtAButtonsPosition_ClicksIt()
    {
        var (session, page) = await OpenAsync();
        await using var _ = session;
        await using var view = await page.OpenLiveViewAsync(_ => Task.CompletedTask);

        await view.MouseAsync(new LiveMouseEvent(LiveMouseAction.Click, 50, 50));

        Assert.Equal("clicked", await WaitForTitleAsync(page, "clicked"));
    }

    [Fact]
    public async Task Keyboard_TypesIntoTheFocusedInput()
    {
        var (session, page) = await OpenAsync();
        await using var _ = session;
        await using var view = await page.OpenLiveViewAsync(_ => Task.CompletedTask);

        await view.MouseAsync(new LiveMouseEvent(LiveMouseAction.Click, 350, 10));
        await view.InsertTextAsync("abc");
        await view.KeyAsync(new LiveKeyEvent(LiveKeyAction.Press, "d"));
        Assert.Equal("typed:abcd", await WaitForTitleAsync(page, "typed:abcd"));

        await view.KeyAsync(new LiveKeyEvent(LiveKeyAction.Press, "Enter"));
        Assert.Equal("enter:abcd", await WaitForTitleAsync(page, "enter:abcd"));
    }

    [Fact]
    public async Task ANavigationTheHumanStarts_ToAnOffListPage_IsBlocked()
    {
        var (session, page) = await OpenAsync(u => u.AbsolutePath != "/blocked");
        await using var _ = session;
        await using var view = await page.OpenLiveViewAsync(_ => Task.CompletedTask);
        var before = fixture.BlockedHits;

        await view.MouseAsync(new LiveMouseEvent(LiveMouseAction.Click, 50, 225));
        await Task.Delay(750);

        Assert.Equal(before, fixture.BlockedHits);
        Assert.NotEqual("blocked", await page.GetTitleAsync());

        // Control: the same click with the page allowed does navigate.
        var (open, openPage) = await OpenAsync();
        await using var __ = open;
        await using var openView = await openPage.OpenLiveViewAsync(_ => Task.CompletedTask);
        await openView.MouseAsync(new LiveMouseEvent(LiveMouseAction.Click, 50, 225));
        Assert.Equal("blocked", await WaitForTitleAsync(openPage, "blocked"));
        Assert.Equal(before + 1, fixture.BlockedHits);
    }

    [Fact]
    public async Task Disposing_StopsTheFrames()
    {
        var (session, page) = await OpenAsync();
        await using var _ = session;
        var frames = new Frames();
        var view = await page.OpenLiveViewAsync(frames.OnFrame);
        await frames.First.Task.WaitAsync(Timeout);

        await view.DisposeAsync();
        await Task.Delay(300);
        var after = frames.Count;
        await Task.Delay(700);

        Assert.Equal(after, frames.Count);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => view.InsertTextAsync("x"));
    }
}
