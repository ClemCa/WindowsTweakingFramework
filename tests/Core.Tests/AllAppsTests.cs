using WindowsTweakingFramework.BuiltIn;
using WindowsTweakingFramework.Queries;
using WindowsTweakingFramework.Windows;

namespace WindowsTweakingFramework.Tests;

public class AllAppsTests
{
    [Plugin("test.all-apps")]
    public sealed class Probe : Plugin
    {
        internal static QuerySession Session = null!;

        public override void Initialize() => Session = Queries(Taskbar.Queries);
    }

    [Fact]
    public async Task QuickActionsOpensTheAllAppsMenu()
    {
        await using var screen = new ScreenFixture(typeof(Probe));
        await screen.Screen.InvokeAsync(() =>
        {
            screen.Manager.Load("test.all-apps");
            var host = new MenuHost();
            QuickActions.Open(host, [], [], [], [], PaletteTheme.Default, Probe.Session);

            var entry = Assert.Single(host.Search("all apps"));
            entry.Run();

            Assert.Equal(AllApps.MenuId, host.OpenedMenu);
        });
    }

    [Fact]
    public void AllAppsShowsAnAlphabeticalSearchableCatalog()
    {
        var host = new MenuHost();
        AllApps.Open(host,
            [
                new("Windows Terminal", @"shell:AppsFolder\Terminal"),
                new("Notepad", @"C:\Programs\Notepad.lnk"),
                new("Notepad", @"C:\PROGRAMS\NOTEPAD.LNK"),
                new("Calculator", @"shell:AppsFolder\Calculator")
            ], PaletteTheme.Default);

        Assert.Equal(["Calculator", "Notepad", "Windows Terminal"], host.Search("").Select(app => app.Label));
        Assert.Equal("Windows Terminal", Assert.Single(host.Search("wt")).Label);
        Assert.Empty(host.Search("show desktop"));
    }

    private sealed class MenuHost : IMenuHost
    {
        public string Id => "test.all-apps";
        public IReadOnlyList<LauncherEntry> Entries => [];
        internal Func<string, IReadOnlyList<PaletteEntry>> Search { get; private set; } = null!;
        internal string? OpenedMenu { get; private set; }

        public void ShowPalette(Func<string, IReadOnlyList<PaletteEntry>> search, PaletteTheme? theme = null,
            PalettePreview? preview = null, QuerySession? queries = null) => Search = search;

        public void ShowStartMenu(string id = IStartMenu.DefaultId) => OpenedMenu = id;
        public void ShowMenu(IReadOnlyList<LauncherEntry> entries) => throw new NotSupportedException();
        public void ShowNativeStartMenu() => throw new NotSupportedException();
    }
}
