using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework.Rendering;
using WindowsTweakingFramework.Drawing;

namespace WindowsTweakingFramework.Tests;

public class PluginSurfaceTests
{
    [Fact]
    public void StartClockKeepsItsAllocationAcrossSecondTicks()
    {
        var monitor = new MonitorContext(new(null, null, null), "display");
        using var renderer = new BarRenderer(0, new(monitor, 1, 1, 1), software: true);
        var start = new DateTime(2026, 12, 26, 4, 44, 0);
        var now = UI.Signal(start);
        var node = BuiltIn.StartClockPlugin.Display(now);
        using var widget = Widget.ForIcon(_ => node, renderer.MeasureText);
        var space = new DrawChain(monitor, 800, 600, 1.5f);
        var initial = widget.MeasureNatural(space);
        var canvas = new DrawChain(monitor, initial.Width, initial.Height, space.Scale);
        for (int i = 0; i < 60; i++)
        {
            now.Value = start.AddSeconds(i);
            Assert.True(widget.NeedsRender);
            Assert.Equal(initial, widget.MeasureNatural(space));
            var text = widget.Record(canvas, Orientation.Horizontal)
                .SelectMany(b => b.Commands).OfType<DrawText>().Single();
            Assert.Equal(now.Value.ToString("T"), text.Text);
            Assert.Equal(Chrome.Semibold, text.Typeface);
            Assert.Equal(Alignment.Center, text.Alignment);
            var width = renderer.MeasureText(text.Text, text.FontSize, text.Typeface).Width.Value;
            Assert.True(width <= initial.Width - 20 + .01f);
        }
    }

    [Plugin("test.surface")]
    public sealed class Probe : Plugin
    {
        internal static Probe Current = null!;
        internal int Calls;
        public override void Initialize()
        {
            Current = this;
            Menu("tools", () => [new("Build", "Tool", () => Calls++, "B") { Id = "build" }]);
            StartMenu(UI.Text("Tools"));
        }
    }

    [Fact]
    public async Task MenuPreservesPresentationAndInvalidatesCachedActions()
    {
        await using var host = new ScreenFixture(typeof(Probe));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("test.surface");
            Assert.Empty(host.Screen.GetMenuEntries("start"));
            var item = Assert.Single(host.Screen.GetMenuEntries("tools"));
            Assert.Equal(("Tool", "B", "build"), (item.Category, item.Glyph, item.Id));
            item.Run();
            host.Manager.Unload("test.surface");
            item.Run();
            Assert.Equal(1, Probe.Current.Calls);
        });
    }

    [Fact]
    public async Task PerDisplaySignalQueuesEditsIncludingExplicitFallback()
    {
        string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        try
        {
            await using var host = new ScreenFixture(typeof(Probe));
            string key = $"height/{host.Screen.Monitor.Id}";
            var store = new LocalSettingsStore(folder);
            var reader = new PluginConfig("test.surface", default, store);
            await reader.WriteAsync(key, 99);
            TaskCompletionSource saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Signal<int> signal = null!;
            await host.Screen.InvokeAsync(() =>
            {
                host.Manager.Load("test.surface");
                var plugin = Probe.Current;
                var config = new PluginConfig(plugin.Id, plugin.Stopping, store) { Owner = plugin };
                signal = config.PerMonitor.Signal("height", 0, error =>
                {
                    if (error != null) saved.TrySetException(error);
                    else if (signal?.Value == 0) saved.TrySetResult();
                });
                signal.Value = 12;
                signal.Value = 36;
                signal.Value = 0;
            });
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, await reader.ReadAsync(key, -1));
            await host.Screen.InvokeAsync(() => Assert.Equal(0, signal.Value));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }

    [Fact]
    public void NaturalSizeTracksSignalChangesWithoutFixedDimensions()
    {
        var text = UI.Signal("A");
        var node = UI.Text(() => text.Value).Padding(5);
        using var widget = Widget.ForIcon(_ => node, (s, _) => new Size(s.Length * 10, 20));
        var monitor = new MonitorContext(new(null, null, null), "display");
        var space = new DrawChain(monitor, 800, 600, 1.5f);
        Assert.Equal(new PixelSize(20, 30), widget.MeasureNatural(space));
        widget.Record(new(monitor, 20, 30, 1.5f), Orientation.Horizontal);
        text.Value = "ABCDE";
        Assert.True(widget.NeedsRender);
        Assert.Equal(new PixelSize(60, 30), widget.MeasureNatural(space));
    }

    [Fact]
    public void CrowdedStartUsesFreeSpaceAndNeverCoversAnotherPanel()
    {
        NativeWindow.WindowRect start = new(0, 0, 500, 300);
        var layout = new StartLayout(new(0, 0, 800, 300), start, 8);
        layout.Exclude(start);
        Assert.Equal(new NativeWindow.WindowRect(508, 0, 800, 300),
            layout.Place(StartAnchor.Above, 400, 400));
        Assert.Null(layout.Place(StartAnchor.Right, 30, 30));
    }

    [Plugin("test.clock")]
    public sealed class ClockProbe : Plugin
    {
        internal static CancellationToken Active, Default;
        internal static int Calls;
        internal static IDisposable Timer = null!;
        public override void Initialize()
        {
            Calls = 0;
            var now = Clock(seconds: 1);
            Assert.Equal(DateTimeKind.Local, now.Value.Kind);
            Timer = Clock.Every(minutes: 5, async token =>
            {
                Active = token;
                Calls++;
                await Task.Delay(Timeout.Infinite, token);
            });
#pragma warning disable WTF001 // Exercise the intentionally warned default.
            Clock.Every(token => { Default = token; return Task.CompletedTask; });
#pragma warning restore WTF001
        }
    }

    [Fact]
    public async Task ClockWorkStartsImmediatelyAndCancelsOnDisposeOrUnload()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), ClockExtensions.Period(null, null, null, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClockExtensions.Period(null, 0, null, null));
        await using var host = new ScreenFixture(typeof(ClockProbe));
        await host.Screen.InvokeAsync(() =>
        {
            host.Manager.Load("test.clock");
            Assert.Equal(1, ClockProbe.Calls);
            Assert.False(ClockProbe.Active.IsCancellationRequested);
            ClockProbe.Timer.Dispose();
            Assert.True(ClockProbe.Active.IsCancellationRequested);
            Assert.False(ClockProbe.Default.IsCancellationRequested);
            host.Manager.Unload("test.clock");
            Assert.True(ClockProbe.Default.IsCancellationRequested);
        });
    }

    [Fact]
    public void StartFollowsItsOwnDisplayAndScalesAboveTheMenu()
    {
        NativeWindow.WindowRect start = new(-1260, 200, -660, 1000);
        var layout = new StartLayout(new(-1920, 0, 0, 1080), start, 9);
        layout.Exclude(start);
        Assert.Equal(new NativeWindow.WindowRect(-1050, 131, -870, 191),
            layout.Place(StartAnchor.Above, 180, 60));
        Assert.Equal(new NativeWindow.WindowRect(-1050, 62, -870, 122),
            layout.Place(StartAnchor.Above, 180, 60));
        Assert.Equal(new NativeWindow.WindowRect(-1920, 0, -1800, 40),
            layout.Place(StartAnchor.ScreenTopLeft, 120, 40));
        Assert.False(Engine.BuiltInPlugins.Single(p => p.Id == "core.start-clock").EnabledByDefault);
    }
}
