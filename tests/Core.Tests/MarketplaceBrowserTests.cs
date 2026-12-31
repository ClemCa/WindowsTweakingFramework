using System.Runtime.InteropServices;
using System.Threading.Channels;
using WindowsTweakingFramework.BuiltIn;
using WindowsTweakingFramework.Rendering;

namespace WindowsTweakingFramework.Tests;

public class MarketplaceBrowserTests
{
    private static readonly MarketplaceItem Weather = new("sample.weather", "Weather", "1.10.0", false,
        "Local forecasts and weather alerts in the taskbar.", 4.7, 45, "1.2.0", false);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(null, false, "Install")]
    [InlineData("1.2.0", false, "Update")]
    [InlineData("1.10.0", true, "Manage")]
    [InlineData("1.10.0", false, "Review")]
    [InlineData("2.0.0", false, "Review")]
    public void RowsExposeIdentityPermissionsAndTheAvailableAction(string? version, bool same, string action)
    {
        int selected = 0, managed = 0;
        var item = Weather with { InstalledVersion = version, SameRelease = same };
        var row = MarketplaceBrowser.Listing(item, () => selected++, () => managed++);
        Assert.Equal(action, row.Category);
        string accessible = PaletteAccessibility.Name(row, null);
        foreach (var text in new[] { "Weather", "Display", item.Id, item.Version, item.Description, action, "45" })
            Assert.Contains(text, accessible);
        if (version != null) Assert.Contains(version, accessible);
        row.Run();
        Assert.Equal(same ? (0, 1) : (1, 0), (selected, managed));
    }

    [Fact]
    public void SameVersionLocalCopyOffersSwitchBeforeManage()
    {
        var item = Weather with { InstalledVersion = Weather.Version, LocalBuild = true, SameRelease = true,
            SwitchProvider = true, LocalId = "weather" };
        bool switched = false;
        var row = MarketplaceBrowser.Listing(item, () => switched = true, () => throw new Exception());
        Assert.Equal("Switch", row.Category);
        Assert.Contains("Local copy", row.Subtitle);
        row.Run();
        Assert.True(switched);
        Assert.Equal("Manage", MarketplaceBrowser.Listing(item with { SwitchProvider = false }, () => { }, () => { }).Category);
    }

    [Fact]
    public async Task SearchRejectsLateResponsesAndCancelsOnClose()
    {
        await using var screen = new ScreenFixture();
        var start = Channel.CreateUnbounded<(string Query, CancellationToken Token)>();
        var stale = new TaskCompletionSource<MarketplacePage>();
        var painted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int paints = 0;
        var browser = new MarketplaceBrowser((query, page, token) =>
        {
            start.Writer.TryWrite((query, token));
            return query == "new" ? Task.FromResult(new MarketplacePage([Weather], 1, 1, false)) : stale.Task;
        }, (_, _) => throw new Exception(), _ => { }, _ => { paints++; painted.TrySetResult(); }, default);
        try
        {
            await screen.Screen.InvokeAsync(() => { browser.Filter("skip"); browser.Filter("old"); });
            var old = await start.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
            Assert.Equal("old", old.Query);
            await screen.Screen.InvokeAsync(() => Assert.Empty(browser.Filter(" new ")));
            Assert.True(old.Token.IsCancellationRequested);
            Assert.Equal("new", (await start.Reader.ReadAsync().AsTask().WaitAsync(Timeout)).Query);
            await painted.Task.WaitAsync(Timeout);
            stale.SetResult(new([], 1, 0, false));
            await screen.Screen.InvokeAsync(() =>
            {
                Assert.Equal(Weather.Id, Assert.Single(browser.Filter("new")).Id);
                Assert.Equal(1, paints);
            });
        }
        finally { await screen.Screen.InvokeAsync(browser.Dispose); }

        var cancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new MarketplaceBrowser(async (query, _, token) =>
        {
            start.Writer.TryWrite((query, token));
            using var registration = token.Register(() => cancellation.TrySetResult());
            await Task.Delay(System.Threading.Timeout.Infinite, token);
            throw new Exception();
        }, (_, _) => throw new Exception(), _ => { }, _ => paints++, default);
        await screen.Screen.InvokeAsync(() => second.Filter("open"));
        await start.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        await screen.Screen.InvokeAsync(second.Dispose);
        await cancellation.Task.WaitAsync(Timeout);
        Assert.Equal(1, paints);
    }

    [Fact]
    public async Task RetryAndPagingKeepTheQueryAndReselectionDoesNotStartAnotherInstall()
    {
        await using var screen = new ScreenFixture();
        var paints = Channel.CreateUnbounded<string?>();
        var installing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempts = 0, installs = 0;
        var browser = new MarketplaceBrowser((query, page, _) =>
        {
            if (query != "weather") throw new Exception("Lost query");
            if (++attempts == 1) throw new HttpRequestException();
            return Task.FromResult(new MarketplacePage([Weather], page, 21, page == 1));
        }, (item, _) =>
        {
            if (item != Weather) throw new Exception("Wrong plugin");
            installs++;
            return installing.Task;
        }, _ => { }, feedback => paints.Writer.TryWrite(feedback), default);
        Task<string?> Repaint() => paints.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
        IReadOnlyList<MenuEntry> Rows() => browser.Filter("weather");
        try
        {
            await screen.Screen.InvokeAsync(() => Assert.Empty(Rows()));
            await Repaint();
            await screen.Screen.InvokeAsync(() =>
            {
                var retry = Assert.Single(Rows());
                Assert.Equal("Retry", retry.Category);
                retry.Run();
            });
            Assert.Null(await Repaint());
            Assert.Null(await Repaint());
            Assert.Contains("Page 1", browser.NavigationHint);
            await screen.Screen.InvokeAsync(() => Rows().Single(r => r.Label == "Next page").Run());
            Assert.Null(await Repaint());
            Assert.Null(await Repaint());
            Assert.Contains("Page 2", browser.NavigationHint);
            await screen.Screen.InvokeAsync(() =>
            {
                Assert.Equal("Previous page", Rows()[1].Label);
                var start = Rows()[0].Run;
                start();
                start();
                Assert.Empty(Rows());
                Assert.True(browser.Installing);
                Assert.Equal(1, installs);
            });
            Assert.Null(await Repaint());
            installing.SetResult();
            Assert.Contains("Installed Weather", await Repaint());
            Assert.Contains("Installed Weather", await Repaint());
            await screen.Screen.InvokeAsync(() =>
            {
                Assert.False(browser.Installing);
                Assert.Equal("Previous page", Rows()[1].Label);
            });
        }
        finally { await screen.Screen.InvokeAsync(browser.Dispose); }
    }

    [DllImport("user32")] private static extern nint SendMessageW(nint window, uint message, nint w, nint l);

    [Fact]
    public async Task HiddenMarketplacePaletteRendersAndInvokesTheSelectedListing()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return;
        await using var host = new ScreenFixture();
        MarketplaceItem[] items = [
            Weather,
            new("studio.snap", "Window Snap", "2.0.1", true, "Arrange windows using keyboard shortcuts.", 4.9, 124, null, false),
            new("sample.clock", "Clock", "1.0.0", false, "A world clock for each display.", 0, 0, "1.0.0", true),
            new("studio.notes", "Quick Notes", "1.1.0", false, "", 3.8, 37, null, false),
            new("sample.focus", "Focus Timer", "2.0.0", false, new string('w', 500), 0, 0, "2.1.0", false)
        ];
        var selected = new TaskCompletionSource<MarketplaceItem>(TaskCreationOptions.RunContinuationsAsynchronously);
        var rows = items.Select(item => MarketplaceBrowser.Listing(item, () => selected.TrySetResult(item), () => { })).ToList();
        var palette = new PaletteWindow(host.Screen, null, PaletteTheme.Default, _ => rows, null, null,
            () => { }, e => selected.TrySetException(e), MarketplaceBrowser.Title, keepOpen: true) { RowHeight = 74 };
        nint owner = 0;
        try
        {
            await host.Screen.InvokeAsync(() =>
            {
                owner = NativeWindow.CreateWindowExW(0, "STATIC", "", 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
                Assert.NotEqual(0, owner);
                palette.Open(owner, show: false);
                SendMessageW(palette.EditHandle, 0x100, 40, 0);
                SendMessageW(palette.EditHandle, 0x100, 13, 0);
            });
            Assert.Equal(items[1], await selected.Task.WaitAsync(Timeout));
        }
        finally
        {
            await host.Screen.InvokeAsync(() =>
            {
                palette.Dispose();
                if (owner != 0) NativeWindow.DestroyWindow(owner);
            });
        }
    }
}
