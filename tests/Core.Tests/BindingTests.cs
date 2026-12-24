using WindowsTaskbarFramework.Hosting;
using WindowsTaskbarFramework.Drawing;
using WindowsTaskbarFramework.Queries;
using TemporaryDirectory = WindowsTaskbarFramework.Tests.ModuleTests.TemporaryDirectory;

namespace WindowsTaskbarFramework.Tests;

public class BindingTests
{
    [Fact]
    public async Task DisabledIdCanImmediatelyMoveToAnotherPath()
    {
        using var temp = new TemporaryDirectory();
        await using var catalog = new Catalog((_, error) => throw error, new LocalSettingsStore(temp.Path));
        var first = Path.Combine(temp.Path, "first.taskbar.json");
        var second = Path.Combine(temp.Path, "second.taskbar.json");
        File.WriteAllText(Path.Combine(temp.Path, "plugin.js"), "");
        File.WriteAllText(first, """{"id":"moving","apiVersion":1,"entry":"plugin.js"}""");
        File.Copy(first, second);

        await catalog.RegisterAsync(first);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RegisterAsync(second));
        await catalog.DisableAsync("moving");
        await catalog.RegisterAsync(second);
        await Assert.ThrowsAsync<InvalidOperationException>(() => catalog.RegisterAsync(first));
        File.WriteAllText(first, """{"id":"replacement","apiVersion":1,"entry":"plugin.js"}""");
        await catalog.RegisterAsync(first);
        await catalog.DisableAsync("moving");
        File.Delete(first);
        await ((IPluginManagement)catalog).SetEnabledAsync("moving", true);
    }

    [Plugin("future", ApiVersion = int.MaxValue)]
    public sealed class Future : Plugin
    {
        public override void Initialize() => throw new Exception();
    }

    [Fact]
    public void ChecksApiBeforeCreatingPlugins()
    {
        Assert.Equal("1.0.0", Framework.Version);
        Assert.Equal(new Version(1, 0, 0, 0), typeof(Framework).Assembly.GetName().Version);
        Assert.True(Framework.Supports(1));
        Assert.False(Framework.Supports(0));
        Assert.False(Framework.Supports(Framework.ApiVersion + 1));
        Assert.Equal(1, new PluginRegistration(typeof(Observer)).Metadata.ApiVersion);
        Assert.Throws<InvalidOperationException>(() => new PluginRegistration(typeof(Future)));
        using var temp = new TemporaryDirectory();
        var path = Path.Combine(temp.Path, "test.taskbar.json");
        File.WriteAllText(path, """{"id":"future","apiVersion":0,"entry":"missing.exe"}""");
        Assert.Throws<InvalidOperationException>(() => ExternalPlugin.Read(path));
        File.WriteAllText(path, """{"id":"future","apiVersion":2147483647,"entry":"missing.exe"}""");
        Assert.Throws<InvalidOperationException>(() => ExternalPlugin.Read(path));
    }

    [Plugin("watch")]
    public sealed class Observer : Plugin
    {
        internal static PluginBus Messages = null!;
        internal static IBar Bar = null!;
        internal static QuerySession Session = null!;
        internal static QuerySession AsyncSession = null!;
        internal static IRegion Tray = null!;
        public override void Initialize()
        {
            Messages = Bus;
            Session = Queries("probe.query");
            AsyncSession = Queries("probe.async");
            Bar = Desktop.Bar("bar", Edge.Bottom, 40);
            Bar.Visible = false;
            var taskbar = Desktop.Bar("taskbar", Edge.Bottom, 40);
            taskbar.Visible = false;
            Tray = taskbar.Region("tray", UI.Auto);
        }
    }

    private sealed class BindingFactAttribute : FactAttribute
    {
        public BindingFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("WTF_BINDINGS") == null)
                Skip = "Build the probes and set WTF_BINDINGS to the frameworks directory.";
        }
    }

    [BindingFact]
    public async Task FailedInitializationNeverReportsEnabledAndCrashLimitSurvivesWriteFailure()
    {
        using var temp = new TemporaryDirectory();
        var manifest = Path.Combine(temp.Path, "broken.taskbar.json");
        File.WriteAllText(manifest, """{"id":"broken","apiVersion":1,"entry":"broken.mjs"}""");
        File.WriteAllText(Path.Combine(temp.Path, "broken.mjs"), """
            console.log('{"apiVersion":1}');
            process.stdin.once('data', () => setTimeout(() => console.log('{"error":"broken init"}'), 100));
            setInterval(() => {}, 1000);
            """);
        var store = new LocalSettingsStore(temp.Path);
        await using var host = new ScreenFixture();
        var writeError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        int failures = 0;
        await using var catalog = new Catalog((id, error) =>
        {
            if (id == "broken" && error.Message == "broken init") Interlocked.Increment(ref failures);
            else writeError.TrySetResult(error);
        }, store);
        await catalog.AttachAsync(host.Screen);
        IPluginManagement management = catalog;
        await catalog.SerializeAsync(() => catalog.RegisterAsync(manifest));
        using var locked = File.OpenRead(Path.Combine(temp.Path, "settings-core.plugins.json"));
        async Task<PluginState> State() => (await management.ListAsync()).Single(p => p.Id == "broken").State;
        Assert.Equal(PluginState.Starting, await State());
        using var timeout = new CancellationTokenSource(10000);
        while (!writeError.Task.IsCompleted)
        {
            Assert.NotEqual(PluginState.Enabled, await State());
            await Task.Delay(20, timeout.Token);
        }
        Assert.IsType<IOException>(await writeError.Task);
        Assert.Equal(CrashWindow.Limit, failures);
        Assert.Equal(PluginState.Disabled, await State());
    }

    [BindingFact]
    public async Task StalledCallbackReleasesDisplayAndUnloadsPlugin()
    {
        using var temp = new TemporaryDirectory();
        var manifest = Path.Combine(temp.Path, "stall.taskbar.json");
        File.WriteAllText(manifest, """{"id":"stall","apiVersion":1,"entry":"stall.mjs"}""");
        File.WriteAllText(Path.Combine(temp.Path, "stall.mjs"), """
            console.log('{"apiVersion":1}');
            process.stdin.once('data', () => {
              console.log('{"post":1}');
              console.log('{"value":null}');
              process.stdin.once('data', () => console.log('{"computed":42,"value":true}'));
              // Never answer the posted callback.
              setInterval(() => {}, 1000);
            });
            """);
        var registration = ExternalPlugin.Read(manifest);
        var instance = (ExternalPlugin)registration.Create();
        registration = new(registration.Metadata, () => instance) { Directory = temp.Path };
        using var timeout = new CancellationTokenSource(9000);
        var started = instance.Computation(42)(timeout.Token);
        await using var host = new ScreenFixture();
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Register(registration);
            Assert.True(host.Manager.Load("stall"));
        });
        Assert.True((await started).GetBoolean());
        await host.Screen.InvokeAsync(() =>
        {
            Assert.True(host.Manager.IsLoaded("stall"));
            Assert.False(instance.ConfidenceReady.IsCompleted);
        }).WaitAsync(TimeSpan.FromMilliseconds(500));
        await UntilAsync(host, () => !host.Manager.IsLoaded("stall"), timeout.Token);
        await host.Screen.InvokeAsync(() =>
        {
            var failure = Assert.Single(host.Errors);
            host.Errors.Clear();
            Assert.Equal("stall", failure.Id);
            Assert.IsType<TimeoutException>(failure.Error);
        });
    }

    private static async Task UntilAsync(ScreenFixture host, Func<bool> ready, CancellationToken token)
    {
        while (!await host.Screen.InvokeAsync(ready).WaitAsync(token))
            await Task.Delay(10, token);
    }

    [BindingFact]
    public async Task CounterExamples()
    {
        var root = Environment.GetEnvironmentVariable("WTF_BINDINGS")!;
        foreach (var file in new[] { "go/example/counter.taskbar.json", "ts/counter.taskbar.json" })
        {
            var path = Path.Combine(root, file);
            var registration = ExternalPlugin.Read(path);
            registration.Directory = Path.GetDirectoryName(path);
            await using var host = new ScreenFixture(typeof(Observer));
            await host.Screen.InvokeAsync(() =>
            {
                host.Manager.Load("watch");
                host.Manager.Register(registration);
                host.Manager.Load(registration.Id);
            });
            using var timeout = new CancellationTokenSource(5000);
            await UntilAsync(host, () => Observer.Tray.Items.Count != 0 &&
                host.Screen.Settings.Snapshot().Length != 0, timeout.Token);
            await host.Screen.InvokeAsync(() =>
            {
                Assert.Single(Observer.Tray.Items);
                Assert.Single(host.Screen.Settings.Snapshot());
                host.Manager.Unload(registration.Id);
                Assert.Empty(Observer.Tray.Items);
                Assert.Empty(host.Screen.Settings.Snapshot());
            });
        }
    }

    [BindingFact]
    public async Task ForeignCallbacks()
    {
        var root = Environment.GetEnvironmentVariable("WTF_BINDINGS")!;
        foreach (var entry in new[] { "go/testdata/probe.exe", "ts/test.mjs" })
        {
            using var temp = new TemporaryDirectory();
            var manifest = Path.Combine(temp.Path, "probe.taskbar.json");
            string path = Path.GetRelativePath(temp.Path, Path.Combine(root, entry)).Replace('\\', '/');
            File.WriteAllText(manifest, $$"""{"id":"probe","apiVersion":1,"entry":"{{path}}"}""");
            var registration = ExternalPlugin.Read(manifest);
            registration.Directory = temp.Path;
            await using var host = new ScreenFixture(typeof(Observer));
            await host.Screen.InvokeAsync(() =>
            {
                host.Manager.Register(registration);
                host.Manager.Load("probe");
                host.Manager.Load("watch");
            });
            using var timeout = new CancellationTokenSource(8000);
            await UntilAsync(host, () => Observer.Messages.Get(new("reply", BusShape.Any)) != null, timeout.Token);
            var response = await host.Screen.InvokeAsync(() => Observer.Messages.SendAsync(
                new("request", BusShape.Any), new("reply", BusShape.Any),
                System.Text.Json.JsonSerializer.SerializeToElement("from C#")));
            var answer = await response.AsTask().WaitAsync(timeout.Token);
            Assert.Equal("from C#", answer!.Value.GetProperty("payload").GetString());
            await host.Screen.InvokeAsync(() =>
            {
                Assert.Equal(42, Observer.Bar.Order);
                var reply = Observer.Messages.Get(new("reply", BusShape.Any))!.Value;
                Assert.Equal("probe", reply.GetProperty("owner").GetString());
                Assert.Equal("nested", reply.GetProperty("payload")[0].GetString());
                Assert.Empty(Observer.Session.Search("preview"));
            });
            await UntilAsync(host, () => Observer.Session.Results.Count != 0, timeout.Token);
            await UntilAsync(host, () =>
            {
                var preview = Assert.Single(Observer.Session.Results);
                Assert.Equal("preview", preview.Title);
                var area = new DrawContext(Engine.Instance.GetScreen(host.Screen.Monitor.Id));
                preview.Render(area);
                if (area.Finish().Commands.Count == 0) return false;
                var pixels = Assert.IsType<DrawPixels>(Assert.Single(area.Finish().Commands));
                Assert.Equal(new Color(1, 2, 3), pixels.Pixels.Span[0]);
                return true;
            }, timeout.Token);
            await host.Screen.InvokeAsync(() =>
            {
                Assert.Empty(Observer.AsyncSession.Search("old"));
            });
            while (!await host.Screen.InvokeAsync(() =>
                Observer.Messages.Get(new("ready", BusShape.Integer))?.GetInt32() == 7 &&
                Observer.Messages.Get(new("computed", BusShape.Integer))?.GetInt32() == 9 &&
                Observer.Messages.Get(new("failure", BusShape.String))?.GetString()?.Contains("lookup failed") == true &&
                Observer.Messages.Get(new("started", BusShape.Boolean))?.GetBoolean() == true))
                await Task.Delay(20, timeout.Token);
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await host.Screen.InvokeAsync(() =>
            {
                Observer.AsyncSession.Changed += () =>
                {
                    if (Observer.AsyncSession.Results.Count != 0) changed.TrySetResult();
                };
                Assert.Empty(Observer.AsyncSession.Search("new"));
            });
            await changed.Task.WaitAsync(timeout.Token);
            await host.Screen.InvokeAsync(() =>
            {
                Assert.Equal("probe:new", Assert.Single(Observer.AsyncSession.Results).Title);
                host.Manager.Unload("probe");
                Assert.Equal(0, Observer.Bar.Order);
                Assert.Null(Observer.Messages.Get(new("reply", BusShape.Any)));
            });
        }
    }
}
