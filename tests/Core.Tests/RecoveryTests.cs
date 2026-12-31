using System.Security.Cryptography;
using TemporaryDirectory = WindowsTweakingFramework.Tests.ModuleTests.TemporaryDirectory;

namespace WindowsTweakingFramework.Tests;

public class RecoveryTests
{
    [Fact]
    public async Task PreviousDesktopBuildDeclineIsRememberedAndEnableRetriesWithoutTrustingPath()
    {
        using var temp = new TemporaryDirectory();
        var settings = new LocalSettingsStore(temp.Path);
        var installed = new PluginStore(Path.Combine(temp.Path, "installed"));
        var key = Guid.NewGuid();
        await settings.WriteAsync("core.plugins", new
        {
            Plugins = new[] { new { Id = "weather", Path = @"C:\untrusted.dll", Build = key, Debug = false } },
            Disabled = Array.Empty<string>()
        });
        var requests = new List<string>();
        Task<string> Request(string text)
        {
            requests.Add(text);
            return Task.FromResult("declined");
        }
        await using (var first = new Catalog((_, e) => throw e, settings, request: Request, installed: installed))
        {
            await first.ReadAsync();
            await first.RestoreAsync();
            Assert.Empty(requests);
            await first.ReviewPreviousAsync();
            Assert.Equal($"review:weather:{key:N}", Assert.Single(requests));
        }
        await using var next = new Catalog((_, e) => throw e, settings, request: Request, installed: installed);
        await next.ReadAsync();
        await next.ReviewPreviousAsync();
        Assert.Single(requests);
        await ((IPluginManagement)next).SetEnabledAsync("weather", true);
        Assert.Equal(2, requests.Count);
        Assert.Equal(requests[0], requests[1]);
        Assert.Null(installed.Current("weather"));
    }

    [Fact]
    public async Task PreviousDisplayApprovalPinsOnlyTheSelectedDisplayFile()
    {
        using var temp = new TemporaryDirectory();
        var store = new PluginStore(temp.Path);
        var source = typeof(HelloWorld).Assembly.Location;
        var item = await PreviousDisplay.DescribeAsync("sample.hello", source);
        var json = System.Text.Json.JsonSerializer.Serialize(item);
        Assert.Equal("declined", await PreviousDisplay.ReviewAsync(json, store, (_, _) => false, default));
        Assert.Null(store.Current(item.Id));
        Assert.Equal("accepted", await PreviousDisplay.ReviewAsync(json, store, (p, _) => p.Details.Contains(source), default));
        var plugin = store.Current(item.Id)!;
        Assert.False(plugin.Desktop);
        Assert.True(plugin.LocalApproval);
        Assert.Equal(source, plugin.DisplaySource);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source))), plugin.Hash);
        Assert.Throws<InvalidDataException>(() => (plugin with { Desktop = true }).Validate(item.Id));
        Assert.Throws<UnauthorizedAccessException>(() => store.Open(plugin));
    }

    // Model an already verified build in a private test installation. The
    // end-to-end CLI test exercises verification with real signed releases.
    private static async Task<InstalledPlugin> InstallHelloAsync(PluginStore installed, string source, Catalog catalog)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(source)));
        var plugin = new InstalledPlugin(Guid.NewGuid(), "sample.hello", "Hello World", "1.0.0", "dll", 1, false,
            hash, new string('a', 128), new string('b', 128), new string('c', 128));
        Directory.CreateDirectory(installed.Folder(plugin.Build));
        File.Copy(source, installed.Entry(plugin));
        await installed.InstallAsync(plugin, _ => Task.CompletedTask, p => catalog.ActivateAsync(p.Id, p.Build));
        return plugin;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InstalledPluginsSurviveRemovalOfSource(bool enabledAtRegistration)
    {
        using var temp = new TemporaryDirectory();
        var store = new LocalSettingsStore(Path.Combine(temp.Path, "profile"));
        var installed = new PluginStore(Path.Combine(temp.Path, "installed"));
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var path = Path.Combine(source, "sample.dll");
        File.Copy(typeof(HelloWorld).Assembly.Location, path);
        bool enabled = enabledAtRegistration;
        await using (var catalog = new Catalog((_, e) => throw e, store,
            value => { enabled = value; return Task.CompletedTask; }, () => enabled, installed: installed))
        {
            await InstallHelloAsync(installed, path, catalog);
            if (!enabled) await catalog.SetStartWithWindowsAsync(true);
        }
        Directory.Delete(source, true);
        await using var restored = new Catalog((_, e) => throw e, store, startupEnabled: () => true, installed: installed);
        await restored.ReadAsync();
        await restored.RestoreAsync();
        IPluginManagement management = restored;
        Assert.True((await management.ListAsync()).Single(p => p.Id == "sample.hello").Enabled);
        await management.SetEnabledAsync("sample.hello", false);
        await management.SetEnabledAsync("sample.hello", true);
        Assert.True((await management.ListAsync()).Single(p => p.Id == "sample.hello").Enabled);
    }

    [Plugin("test.desktop", Name = "Example", Version = "1.0", Permissions = PluginPermissions.Desktop)]
    private sealed class DesktopExample : DesktopPlugin
    {
        public override void Initialize() => throw new InvalidOperationException();
    }

    [Fact]
    public void DesktopDiscoveryReadsDeclarationsWithoutInitializingThePlugin()
    {
        var plugin = PluginDeclaration.Declarations(typeof(DesktopExample).Assembly.Location, includePrivate: true)
            .Single(p => p.Id == "test.desktop");
        Assert.NotNull(plugin);
        Assert.Equal("test.desktop", plugin.Id);
        Assert.Equal("Example", plugin.Name);
        Assert.Equal("1.0", plugin.Version);
        DesktopBuild.Validate(plugin);
        Assert.Throws<InvalidDataException>(() => PluginDeclaration.Read(typeof(Plugin).Assembly.Location));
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
        public override void Initialize() => Calculator = Query("core.calculator");
    }

    [Fact]
    public async Task MissingStartupPluginCanBeRetriedAfterRepair()
    {
        using var temp = new TemporaryDirectory();
        var store = new LocalSettingsStore(temp.Path);
        var installed = new PluginStore(Path.Combine(temp.Path, "installed"));
        string path;
        await using (var original = new Catalog((_, e) => throw e, store, installed: installed))
        {
            var plugin = await InstallHelloAsync(installed, typeof(HelloWorld).Assembly.Location, original);
            path = installed.Entry(plugin);
        }
        File.Delete(path);
        List<Exception> errors = [];
        await using var catalog = new Catalog((_, e) => errors.Add(e), store, installed: installed);
        IPluginManagement management = catalog;
        await catalog.ReadAsync();
        await catalog.RestoreAsync();
        Assert.IsType<FileNotFoundException>(Assert.Single(errors));
        var failed = (await management.ListAsync()).Single(p => p.Id == "sample.hello");
        Assert.False(failed.Enabled);
        Assert.Equal(PluginState.Failed, failed.State);
        await Assert.ThrowsAsync<FileNotFoundException>(() => management.SetEnabledAsync("sample.hello", true));
        File.Copy(typeof(Counter).Assembly.Location, path);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => management.SetEnabledAsync("sample.hello", true));
        File.Copy(typeof(HelloWorld).Assembly.Location, path, overwrite: true);
        await management.SetEnabledAsync("sample.hello", true);
        Assert.True((await management.ListAsync()).Single(p => p.Id == "sample.hello").Enabled);
    }

    [Fact]
    public async Task UntrustedSettingsCannotSupplyABuildOrRestoreADebugPath()
    {
        using var temp = new TemporaryDirectory();
        var installed = new PluginStore(Path.Combine(temp.Path, "installed"));
        var store = new LocalSettingsStore(temp.Path);
        string path = typeof(HelloWorld).Assembly.Location;
        await using (var session = new Catalog((_, e) => throw e, store, installed: installed))
            await session.DebugAsync(path);
        Assert.DoesNotContain("sample.hello", File.ReadAllText(Path.Combine(temp.Path, "settings-core.plugins.json")));
        await store.WriteAsync("core.plugins", new
        {
            Plugins = new[] { new { Id = "sample.hello", Path = path, Debug = true, Build = Guid.NewGuid() } },
            Disabled = Array.Empty<string>()
        });
        List<Exception> errors = [];
        await using var catalog = new Catalog((_, e) => errors.Add(e), store, installed: installed);
        await catalog.ReadAsync();
        await catalog.RestoreAsync();
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(errors));
        IPluginManagement management = catalog;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => management.SetEnabledAsync("sample.hello", true));
        Assert.Equal(PluginState.Failed, (await management.ListAsync()).Single(p => p.Id == "sample.hello").State);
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
