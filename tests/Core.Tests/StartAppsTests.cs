using WindowsTweakingFramework.Windows;
using WindowsTweakingFramework.BuiltIn;
using TemporaryDirectory = WindowsTweakingFramework.Tests.ModuleTests.TemporaryDirectory;

namespace WindowsTweakingFramework.Tests;

public class StartAppsTests
{
    [Fact]
    public async Task BrokerOnlyInspectsKnownAppsThroughFixedActions()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        const string path = @"C:\Windows\explorer.exe";
        var edit = StartAppBroker.HandleAsync("edit\n" + path, default, true);
        await Assert.ThrowsAsync<InvalidDataException>(() => edit);
        var properties = StartAppBroker.HandleAsync("properties\n" + path, default, false);
        await Assert.ThrowsAsync<InvalidDataException>(() => properties);
        Assert.Empty(await StartAppBroker.HandleAsync("location\n" + path, default, true));
        Assert.Empty(await StartAppBroker.HandleAsync("properties\napp.lnk\nextra.lnk", default, true));
    }

    [Fact]
    public void HidingBackfillsTheStripUntilThisDisplayReloads()
    {
        var pins = Enumerable.Range(1, 6).Select(i => new ShellLink($"App {i}", $"app{i}")).ToArray();
        HashSet<string> hidden = new(StringComparer.OrdinalIgnoreCase);
        var menu = TaskbarPlugin.Menu(pins[0], [], () => hidden.Add("APP1"));
        Assert.Equal(["Open file location", "Properties", "Hide for now"], menu.Actions.Select(a => a.Label));
        menu.Actions.Last().Run();
        Assert.Equal(pins.Skip(1), TaskbarPlugin.VisiblePins(pins, hidden, false));
        Assert.Equal(pins.Take(5), TaskbarPlugin.VisiblePins(pins, [], false));
        Assert.Equal(pins, TaskbarPlugin.VisiblePins(pins, [], true));
        hidden.UnionWith(pins.Select(p => p.Path));
        Assert.Empty(TaskbarPlugin.VisiblePins(pins, hidden, false));
    }

    [Fact]
    public void AppDetailsKeepUnknownCountsSeparateFromKnownDates()
    {
        var app = new ShellLink("Editor", "editor.lnk") { Description = "Edit files", Installed = new(2026, 1, 2) };
        var now = DateTime.Now;
        var menu = TaskbarPlugin.Menu(app, [new(app, 0, now.ToFileTime())], () => { });
        Assert.Equal("Edit files", menu.Description);
        Assert.Equal(now.ToString("g"), menu.LastLaunch);
        Assert.Equal("Unknown", menu.Launches);
        Assert.Equal(app.Installed.Value.ToString("d"), menu.Installed);
        var updated = TaskbarPlugin.Menu(app, [new(app, 7, 0)], () => { });
        Assert.Equal("7", updated.Launches);
        Assert.Equal("Unknown", updated.LastLaunch);
    }

    [Fact]
    public void RankingKeepsLayoutOrderAndExcludesUnknownActivity()
    {
        ShellLink a = new("A", "a"), b = new("B", "b"), c = new("C", "c");
        var apps = new StartApps([new(a, 0, 0), new(b, 5, 2), new(c, 1, 4)]);
        Assert.Equal([a, b, c], apps.Pinned);
        Assert.Equal([b, c], apps.Popular);
        Assert.Equal([c, b], apps.Recent);
    }

    [Fact]
    public async Task FolderLinksDoNotCreditTheAppThatOpensThem()
    {
        using var temp = new TemporaryDirectory();
        var store = new LocalSettingsStore(temp.Path);
        const string id = "Microsoft.Windows.Explorer";
        ShellLink explorer = new("Explorer", @"shell:AppsFolder\" + id, id);
        ShellLink folder = new("Projects", @"C:\Links\Projects.lnk");
        ShellLink editor = new("Editor", @"shell:AppsFolder\Editor", "Editor");
        var names = ShellLinks.ShortcutNames([explorer, folder, editor]);
        Assert.Equal(folder.Path, names[folder.Path]);
        Assert.DoesNotContain(id, names.Keys);
        Assert.DoesNotContain("Editor", names.Keys);

        await store.WriteAsync("start-history", new Dictionary<string, object>
            { [explorer.Path] = new { Count = 500, Time = 42L } });
        var history = new StartHistory(store);
        StartUsage[] pins = [new(explorer, 0, 0), new(folder, 0, 0)];
        await history.MergeAsync(pins);
        Assert.True(history.Record(folder.Path));
        await history.Saved;
        var usage = await new StartHistory(store).MergeAsync(pins);
        Assert.Equal(new StartUsage(explorer, 1, 42), usage[0]);
        Assert.Equal(1u, usage[1].Launches);
    }

    [Fact]
    public async Task LocalLaunchesPersistWithoutDoubleCountingWindows()
    {
        using var temp = new TemporaryDirectory();
        var store = new LocalSettingsStore(temp.Path);
        var history = new StartHistory(store);
        ShellLink app = new("Example", "example.lnk");
        await history.MergeAsync([new(app, 3, 0)]);
        Assert.False(history.Record("unrelated"));
        Assert.True(history.Record("Example.lnk"));
        Assert.True(history.Record("example.lnk"));
        await history.Saved;
        var restored = new StartHistory(store);
        var usage = Assert.Single(await restored.MergeAsync([new(app, 0, 0)]));
        Assert.Equal(5u, usage.Launches);
        Assert.True(usage.LastLaunchFileTime > 0);
        Assert.Equal(5u, Assert.Single(await restored.MergeAsync([new(app, 5, 0)])).Launches);
        await restored.MergeAsync([]);
        Assert.False(restored.Record(app.Path));
    }
}
