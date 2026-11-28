using System.Text.RegularExpressions;
using Xunit;

namespace Foragent.Browser.Tests;

/// <summary>
/// The browser pieces step 11 relies on, against real Chromium: describing a
/// ref (to classify a click and label typed fields) and exporting storage
/// state into a fresh context (to resume a suspended task).
/// </summary>
[Collection("Playwright")]
public class ConfirmationBrowserTests(TestPageServerFixture fixture)
{
    [Fact]
    public async Task DescribeRef_ReturnsRoleNameTypeAndFormMethod()
    {
        await using var session = await fixture.Factory.CreateSessionAsync(_ => true);
        await using var page = await session.OpenAgentPageAsync();
        await page.NavigateAsync(fixture.Url("/compose"));
        var snapshot = await page.AriaSnapshotAsync();

        var post = await page.DescribeRefAsync(RefOf(snapshot, "button", "Post"));
        Assert.Equal("button", post.Tag);
        Assert.Equal("button", post.Role);
        Assert.Equal("Post", post.Name);
        Assert.Equal("submit", post.InputType);
        Assert.Equal("post", post.FormMethod);

        var password = await page.DescribeRefAsync(RefOf(snapshot, "textbox", "Password"));
        Assert.Equal("password", password.InputType);
        Assert.Equal("Password", password.Name);
        Assert.Equal("current-password", password.Autocomplete);

        var text = await page.DescribeRefAsync(RefOf(snapshot, "textbox", "Post text"));
        Assert.Equal("textarea", text.Tag);
        Assert.Equal("Post text", text.Name);

        var link = await page.DescribeRefAsync(RefOf(snapshot, "link", "Home"));
        Assert.Equal("link", link.Role);
        Assert.Null(link.FormMethod);

        // A formmethod override on the control wins over the form's GET.
        var save = await page.DescribeRefAsync(RefOf(snapshot, "button", "Save"));
        Assert.Equal("post", save.FormMethod);

        // The DOM path is the element's identity, the same under a new snapshot.
        Assert.NotNull(post.Path);
        Assert.NotEqual(post.Path, save.Path);
        var again = await page.DescribeRefAsync(RefOf(await page.AriaSnapshotAsync(), "button", "Post"));
        Assert.Equal(post.Path, again.Path);
    }

    [Fact]
    public async Task DescribeRef_ReportsTheDocumentAnElementIsIn_IncludingAFrame()
    {
        await using var session = await fixture.Factory.CreateSessionAsync(_ => true);
        await using var page = await session.OpenAgentPageAsync();
        await page.NavigateAsync(fixture.Url("/framed"));
        string snapshot = "";
        Match framed = Match.Empty;
        // The frame loads after the page; wait for its fields to show up.
        for (var i = 0; i < 50 && !framed.Success; i++)
        {
            snapshot = await page.AriaSnapshotAsync();
            framed = Regex.Match(snapshot, @"textbox ""Password""[^\n]*\[ref=(f\d+e\d+)\]");
            if (!framed.Success)
                await Task.Delay(100);
        }
        Assert.True(framed.Success, $"no framed password field in snapshot:\n{snapshot}");

        var inFrame = await page.DescribeRefAsync(framed.Groups[1].Value);
        var outer = await page.DescribeRefAsync(RefOf(snapshot, "button", "Outer"));

        Assert.Equal("password", inFrame.InputType);
        Assert.EndsWith("/compose", inFrame.DocumentUrl);
        Assert.EndsWith("/framed", outer.DocumentUrl);
    }

    [Fact]
    public async Task ExportedStorageState_SeedsANewContext()
    {
        string state;
        await using (var first = await fixture.Factory.CreateSessionAsync(_ => true))
        {
            await using var page = await first.OpenPageAsync(fixture.Url("/set-cookie"));
            state = await first.ExportStorageStateAsync();
        }
        Assert.Contains("foragent-session", state);

        await using var fresh = await fixture.Factory.CreateSessionAsync(_ => true);
        await using (var page = await fresh.OpenPageAsync(fixture.Url("/echo-cookie")))
            Assert.Equal("none", await page.GetTextAsync("#cookie"));

        await using var resumed = await fixture.Factory.CreateSessionAsync(_ => true, state);
        await using var resumedPage = await resumed.OpenPageAsync(fixture.Url("/echo-cookie"));
        Assert.Equal("kept-across-contexts", await resumedPage.GetTextAsync("#cookie"));
    }

    /// <summary>The ref of the first <paramref name="role"/> named <paramref name="name"/> in an aria snapshot.</summary>
    private static string RefOf(string snapshot, string role, string name)
    {
        var match = Regex.Match(snapshot, $@"{role} ""{Regex.Escape(name)}""[^\n]*\[ref=(e\d+)\]");
        Assert.True(match.Success, $"no {role} '{name}' in snapshot:\n{snapshot}");
        return match.Groups[1].Value;
    }
}
