using WindowsTaskbarFramework.Hosting;
using WindowsTaskbarFramework.Drawing;
using WindowsTaskbarFramework.Queries;
using TemporaryDirectory = WindowsTaskbarFramework.Tests.ModuleTests.TemporaryDirectory;

namespace WindowsTaskbarFramework.Tests;

public class BindingTests
{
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
                Assert.Equal(42, Observer.Bar.Order);
                var reply = Observer.Messages.Get(new("reply", BusShape.Any))!.Value;
                Assert.Equal("probe", reply.GetProperty("owner").GetString());
                Assert.Equal("nested", reply.GetProperty("payload")[0].GetString());
                var preview = Assert.Single(Observer.Session.Search("preview"));
                Assert.Equal("preview", preview.Title);
                var area = new DrawContext(Engine.Instance.GetScreen(host.Screen.Monitor.Id));
                preview.Render(area);
                var pixels = Assert.IsType<DrawPixels>(Assert.Single(area.Finish().Commands));
                Assert.Equal(new Color(1, 2, 3), pixels.Pixels.Span[0]);
                Assert.Empty(Observer.AsyncSession.Search("old"));
            });
            using var timeout = new CancellationTokenSource(5000);
            while (!await host.Screen.InvokeAsync(() =>
                Observer.Messages.Get(new("ready", BusShape.Integer))?.GetInt32() == 7 &&
                Observer.Messages.Get(new("computed", BusShape.Integer))?.GetInt32() == 9 &&
                Observer.Messages.Get(new("failure", BusShape.String))?.GetString()?.Contains("lookup failed") == true &&
                Observer.Messages.Get(new("started", BusShape.Boolean))?.GetBoolean() == true))
                await Task.Delay(20, timeout.Token);
            var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await host.Screen.InvokeAsync(() =>
            {
                Observer.AsyncSession.Changed += () => changed.TrySetResult();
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
