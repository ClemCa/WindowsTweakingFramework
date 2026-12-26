using TemporaryDirectory = WindowsTaskbarFramework.Tests.ModuleTests.TemporaryDirectory;

namespace WindowsTaskbarFramework.Tests;

public class RecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstalledPluginsSurviveRemovalOfSource(bool enabledAtRegistration)
    {
        using var temp = new TemporaryDirectory();
        var store = new LocalSettingsStore(Path.Combine(temp.Path, "profile"));
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var manifest = Path.Combine(source, "sample.taskbar.json");
        File.WriteAllText(manifest, """{"id":"sample","apiVersion":1,"entry":"plugin.js"}""");
        File.WriteAllText(Path.Combine(source, "plugin.js"), "sample");
        bool enabled = enabledAtRegistration;
        await using (var catalog = new Catalog((_, e) => throw e, store,
            value => { enabled = value; return Task.CompletedTask; }, () => enabled))
        {
            await catalog.RegisterAsync(manifest);
            if (!enabled) await catalog.SetStartWithWindowsAsync(true);
        }
        Directory.Delete(source, true);
        await using var restored = new Catalog((_, e) => throw e, store, startupEnabled: () => true);
        await restored.ReadAsync();
        await restored.RestoreAsync();
        IPluginManagement management = restored;
        Assert.True((await management.ListAsync()).Single(p => p.Id == "sample").Enabled);
        await management.SetEnabledAsync("sample", false);
        await management.SetEnabledAsync("sample", true);
        Assert.True((await management.ListAsync()).Single(p => p.Id == "sample").Enabled);
    }

    [Plugin("test.desktop", Name = "Example", Version = "1.0", Permissions = PluginPermissions.Desktop)]
    private sealed class DesktopExample : DesktopPlugin
    {
        public override void Initialize() => throw new InvalidOperationException();
    }

    [Fact]
    public void DesktopDiscoveryReadsDeclarationsWithoutInitializingThePlugin()
    {
        var plugin = PluginDeclaration.Read(typeof(DesktopExample).Assembly.Location);
        Assert.NotNull(plugin);
        Assert.Equal("test.desktop", plugin.Id);
        Assert.Equal("Example", plugin.Name);
        Assert.Equal("1.0", plugin.Version);
        DesktopBuild.Validate(plugin);
        Assert.Null(PluginDeclaration.Read(typeof(Plugin).Assembly.Location));
    }

    [Theory]
    [InlineData("core.app", PluginPermissions.Desktop)]
    [InlineData("app", (PluginPermissions)2)]
    [InlineData("app\nspoof", PluginPermissions.Desktop)]
    public void DesktopRegistrationRejectsInvalidRequests(string id, PluginPermissions permissions)
    {
        Assert.Throws<InvalidDataException>(() => DesktopBuild.Validate(new(id) { Permissions = permissions }));
    }

    [Plugin("recovery.observer")]
    public sealed class Observer : Plugin
    {
        internal static Queries.QuerySession Calculator = null!;
        public override void Initialize() => Calculator = Queries("core.calculator");
    }

    [Fact]
    public async Task MissingStartupPluginCanBeRetriedAfterRepair()
    {
        using var temp = new TemporaryDirectory();
        var store = new LocalSettingsStore(temp.Path);
        var path = Path.Combine(temp.Path, "missing.taskbar.json");
        await store.WriteAsync("core.plugins", new
        {
            Plugins = new[] { new { Id = "missing", Path = path } }, Disabled = Array.Empty<string>()
        });
        List<Exception> errors = [];
        await using var catalog = new Catalog((_, e) => errors.Add(e), store);
        IPluginManagement management = catalog;
        await catalog.ReadAsync();
        await catalog.RestoreAsync();
        Assert.IsType<FileNotFoundException>(Assert.Single(errors));
        var failed = (await management.ListAsync()).Single(p => p.Id == "missing");
        Assert.False(failed.Enabled);
        Assert.Equal(PluginState.Failed, failed.State);
        await Assert.ThrowsAsync<FileNotFoundException>(() => management.SetEnabledAsync("missing", true));
        File.WriteAllText(path, """{"id":"missing","apiVersion":1,"entry":"plugin.js"}""");
        File.WriteAllText(Path.Combine(temp.Path, "plugin.js"), "");
        await management.SetEnabledAsync("missing", true);
        Assert.True((await management.ListAsync()).Single(p => p.Id == "missing").Enabled);
    }

    [Fact]
    public async Task UnwritableSettingsDoNotPreventRuntimeDisableOrLaterPersistence()
    {
        using var temp = new TemporaryDirectory();
        var store = new LocalSettingsStore(temp.Path);
        await using var host = new ScreenFixture(typeof(Observer));
        await using var catalog = new Catalog((_, error) => throw error, store);
        await catalog.AttachAsync(host.Screen);
        IPluginManagement management = catalog;
        const string id = "core.calculator";
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("recovery.observer");
            Assert.Single(Observer.Calculator.Search("1+1"));
        });
        Assert.True((await management.ListAsync()).Single(p => p.Id == id).Enabled);
        var path = Path.Combine(temp.Path, "settings-core.plugins.json");
        using (File.Create(path))
        {
            var error = await Assert.ThrowsAsync<IOException>(() => management.SetEnabledAsync(id, false));
            Assert.Contains("for this session", error.Message);
            Assert.Equal(PluginState.Disabled, (await management.ListAsync()).Single(p => p.Id == id).State);
            await host.Screen.InvokeAsync(() => Assert.Empty(Observer.Calculator.Search("2+2")));
        }
        await management.SetEnabledAsync(id, false);
        await using var restored = new Catalog((_, error) => throw error, store);
        await restored.ReadAsync();
        Assert.False((await ((IPluginManagement)restored).ListAsync()).Single(p => p.Id == id).Enabled);
    }

    [Theory]
    [InlineData(0u, 8u)]
    [InlineData(1u, 9u)]
    public void GuardPreservesOtherFlagsAndSkipsMissingOrReusedWindows(uint initial, uint expected)
    {
        var guard = new Restoration();
        uint state = guard.EnableAutoHide(initial) ?? initial;
        Assert.Null(guard.EnableAutoHide(state));
        state |= 8;
        guard.Remember(1, 10);
        guard.Remember(1, 10);
        guard.Remember(2, 20);
        guard.Remember(3, 30);
        List<nint> shown = [];
        guard.Restore(() => state, value => state = value,
            hwnd => hwnd switch { 1 => 10u, 2 => 21u, _ => null }, shown.Add);
        Assert.Equal(expected, state);
        Assert.Equal((nint)1, Assert.Single(shown));
    }

    [Fact]
    public void RecoveryCountsOnlyFailuresWithinTheLastMinute()
    {
        var window = new CrashWindow();
        for (int i = 0; i < CrashWindow.Limit; i++) Assert.Equal(i + 1, window.Record(i));
        Assert.Equal(CrashWindow.Limit, window.Record(60_000));
        Assert.Equal(1, window.Record(120_000));
    }
}
