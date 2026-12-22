using System.Diagnostics;
using WindowsTaskbarFramework.Drawing;
using WindowsTaskbarFramework.Hosting;
using WindowsTaskbarFramework.Rendering;
using Xunit.Abstractions;

namespace WindowsTaskbarFramework.Tests;

public class RenderingTests(ITestOutputHelper output)
{
    [Fact]
    public async Task SettingsContrastRepaintsRetainedControlsAndRestoresPluginColors()
    {
        await using var host = new ScreenFixture();
        await host.Screen.InvokeAsync(() =>
        {
            var root = Engine.Instance.GetScreen(host.Screen.Monitor.Id);
            using var widget = new Widget(_ => UI.Row(
                UI.Button(UI.Text("Reset"), () => { }), UI.Icon("test"), UI.ProgressBar(.5f)).Size(UI.Fill),
                (_, _) => new Size(50, 20));
            DrawCommand[] Record(SettingsContrast? palette) =>
                widget.Record(root, Orientation.Horizontal, palette).SelectMany(b => b.Commands).ToArray();
            var normal = Record(null);
            foreach (var (bg, fg) in new[] { (Colors.Black, Colors.White), (Colors.White, Colors.Black) })
            {
                var commands = Record(new(bg, fg, fg, bg));
                Assert.Equal(fg, commands.OfType<DrawText>().Single().Color.Color);
                Assert.Equal(fg, commands.OfType<DrawIcon>().Single().Tint);
                var rectangles = commands.OfType<DrawRectangle>().ToArray();
                Assert.Equal(bg, rectangles[0].Fill?.Color);
                Assert.Equal(fg, rectangles[0].Stroke?.Color);
                Assert.Equal(fg, rectangles[1].Fill?.Color);
            }
            Assert.Equal(normal, Record(null));
        });
    }

    [Fact]
    public async Task AccessibilityUsesRenderedLabelsWithoutCallingPluginTextAgain()
    {
        await using var host = new ScreenFixture();
        await host.Screen.InvokeAsync(() =>
        {
            int calls = 0;
            var root = Engine.Instance.GetScreen(host.Screen.Monitor.Id);
            using var widget = new Widget(_ => UI.Row(
                UI.Text("Status"),
                UI.Button(UI.Text(() => { calls++; return "Run"; }), () => { }),
                UI.Button(UI.Text("×"), () => { }).Label("Remove")).Size(UI.Fill),
                (_, _) => new Size(50, 20));
            widget.Render(root);
            int rendered = calls;
            Assert.Equal(["Status", "Run", "Remove"], widget.AccessibleElements().Select(e => e.Name));
            Assert.Equal(rendered, calls);
        });
    }

    [Fact]
    public async Task ThrowingHoverExitStillReleasesSignalBindings()
    {
        await using var host = new ScreenFixture();
        await host.Screen.InvokeAsync(() =>
        {
            var signal = new Signal<string>("Ready");
            var root = Engine.Instance.GetScreen(host.Screen.Monitor.Id);
            var reference = DisposeHovered(root, signal);
            GC.Collect();
            Assert.False(reference.IsAlive);
            GC.KeepAlive(signal);
        });
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference DisposeHovered(DrawChain root, Signal<string> signal)
    {
        var widget = new Widget(_ => UI.Button(UI.Text(() => signal.Value), () => { },
            onHover: active =>
            {
                if (!active) throw new InvalidOperationException("Exit failed");
            }).Size(UI.Fill), (_, _) => new Size(32, 16));
        widget.Render(root);
        widget.PointerMove((5, 5));
        Assert.Throws<InvalidOperationException>(widget.Dispose);
        Assert.Empty(widget.FocusableButtons());
        return new(widget);
    }

    [Fact]
    public async Task HiddenWindowReleasesNativeResourcesWithoutReservingSpace()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return;
        await using var host = new ScreenFixture();
        await host.Screen.InvokeAsync(() =>
        {
            using (var window = new BarWindow(host.Screen, 0, 0, Edge.Bottom, 40, autoHide: false))
            {
                Assert.NotEqual(0, window.Handle);
                Assert.Single(host.Screen.Windows);
                window.Resize(Edge.Left, 32);
                Assert.Empty(host.Screen.Reservations);
            }
            Assert.Empty(host.Screen.Windows);
            Assert.Empty(host.Screen.Reservations);
        });
    }

    private sealed class SoakFactAttribute : FactAttribute
    {
        public SoakFactAttribute()
        {
            if (!OperatingSystem.IsWindows() ||
                !int.TryParse(Environment.GetEnvironmentVariable("WTF_SOAK_SECONDS"), out int seconds) || seconds <= 0)
                Skip = "Set WTF_SOAK_SECONDS to a positive duration on Windows.";
        }
    }

    [SoakFact]
    public async Task SustainedSoftwareRendering()
    {
        int seconds = int.Parse(Environment.GetEnvironmentVariable("WTF_SOAK_SECONDS")!);
        await using var host = new ScreenFixture();
        await host.Screen.InvokeAsync(() =>
        {
            var root = Engine.Instance.GetScreen(host.Screen.Monitor.Id);
            var bar = Engine.CreateBarChain(root, Edge.Top, 40, 0);
            using var renderer = new BarRenderer(0, bar, software: true);
            using var process = Process.GetCurrentProcess();
            DrawBatch[] batches = new DrawBatch[1];
            void Update(int frame)
            {
                var context = new DrawContext(bar);
                context.Fill(Colors.Black);
                context.Text($"Frame {frame}", 16, Colors.White);
                batches[0] = context.Finish();
            }
            Update(0);
            for (int i = 0; i < 60; i++) renderer.Render(bar, batches);
            long memory = process.PrivateMemorySize64;
            int handles = process.HandleCount;
            var cpu = process.TotalProcessorTime;
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            var timer = Stopwatch.StartNew();
            int frames = 0, sample = 10;
            while (timer.Elapsed.TotalSeconds < seconds)
            {
                if (frames % 60 == 0) Update(frames);
                renderer.Render(bar, batches);
                frames++;
                if (timer.Elapsed.TotalSeconds >= sample)
                {
                    Report();
                    sample += 10;
                }
                double delay = frames * 1000d / 60 - timer.Elapsed.TotalMilliseconds;
                if (delay >= 1) Thread.Sleep((int)delay);
            }
            Report();
            void Report()
            {
                process.Refresh();
                double elapsed = timer.Elapsed.TotalSeconds;
                double growth = (process.PrivateMemorySize64 - memory) / 1048576d;
                int delta = process.HandleCount - handles;
                output.WriteLine($"{elapsed:F1}s: {frames / elapsed:F1} fps, " +
                    $"{(process.TotalProcessorTime - cpu).TotalSeconds / elapsed:P1} of one CPU, " +
                    $"{growth:F2} MiB private delta, {delta} handle delta, " +
                    $"{(GC.GetAllocatedBytesForCurrentThread() - allocated) / (double)frames:F1} B/frame");
                if (growth > 32 || delta > 32) output.WriteLine("WARNING: check sustained resource growth.");
            }
        });
    }

    [Fact]
    public async Task RenderRepeatedFramesOffscreen()
    {
        if (!OperatingSystem.IsWindows()) return;
        await using var host = new ScreenFixture();
        await host.Screen.InvokeAsync(() =>
        {
            var root = Engine.Instance.GetScreen(host.Screen.Monitor.Id);
            var bar = Engine.CreateBarChain(root, Edge.Top, 40, 0);
            using var renderer = new BarRenderer(0, bar, software: true);
            var context = new DrawContext(bar);
            context.Fill(Colors.Black);
            context.Text("Taskbar", 16, Colors.White);
            DrawBatch[] batches = [context.Finish()];
            for (int i = 0; i < 10; i++) renderer.Render(bar, batches);
            long start = GC.GetAllocatedBytesForCurrentThread();
            long time = Stopwatch.GetTimestamp();
            for (int i = 0; i < 100; i++) renderer.Render(bar, batches);
            double ms = Stopwatch.GetElapsedTime(time).TotalMilliseconds / 100;
            double bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / 100d;
            output.WriteLine($"Software render: {bytes:F1} B/frame, {ms:F3} ms/frame");
            if (bytes > 0) output.WriteLine("WARNING: repeated frames exceeded the zero-allocation baseline.");
        });
    }
}
