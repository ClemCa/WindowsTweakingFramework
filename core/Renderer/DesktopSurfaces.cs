using System.ComponentModel;
using System.Runtime.InteropServices;
using WindowsTweakingFramework.Windows;

namespace WindowsTweakingFramework.Rendering;

internal sealed class DesktopSurfaces : IDisposable
{
    private PaletteWindow? palette;
    private AppMenuWindow? tray;
    private readonly List<Layer> backdrops = [];
    private readonly List<Layer> layers = [];
    private CancellationTokenSource? expiry;

    internal void ShowTray(string title, IReadOnlyList<MenuEntry> entries, int x, int y)
    {
        tray?.Dispose();
        if (entries.Count == 0) return;
        var context = SynchronizationContext.Current ?? throw new InvalidOperationException("Requires a UI thread.");
        var displays = DesktopNative.Displays();
        var display = displays.FirstOrDefault(pair =>
        {
            var d = pair.Value;
            return x >= d.X && x < d.X + d.Width && y >= d.Y && y < d.Y + d.Height;
        });
        if (display.Key == 0) display = displays.First(pair => pair.Value.Primary);
        var popup = new AppMenuWindow(Monitor(displays, display.Value), action => context.Post(_ => action(), null),
            null, AppMenuWindow.Launcher(entries, title), _ => tray = null, Console.Error.WriteLine, launcher: true);
        tray = popup;
        try { popup.Open(0, Edge.Bottom, x, y, false, display.Key, display.Value.Scale); }
        catch { popup.Dispose(); throw; }
    }

    internal void TogglePalette(Func<string, IReadOnlyList<MenuEntry>> search, PaletteTheme theme)
    {
        if (palette != null) { palette.Dispose(); return; }
        var context = SynchronizationContext.Current ?? throw new InvalidOperationException("Requires a UI thread.");
        var displays = DesktopNative.Displays();
        var main = displays.First(d => d.Value.Primary);
        var popup = new PaletteWindow(Monitor(displays, main.Value), action => context.Post(_ => action(), null),
            null, theme, search, null, null, () =>
            {
                palette = null;
                foreach (var layer in backdrops) layer.Dispose();
                backdrops.Clear();
            }, Console.Error.WriteLine);
        palette = popup;
        try
        {
            popup.Open(0, display: main.Key, displayScale: main.Value.Scale);
            if (palette != popup) return;
            if (theme.Custom is { Backdrop.A: > 0 } style && SettingsContrast.Read() == null)
                foreach (var display in displays.Values.Where(d => !d.Primary))
                    DrawLayer(Monitor(displays, display), display, c => c.Fill(style.Backdrop), backdrops);
        }
        catch { popup.Dispose(); throw; }
    }

    private static MonitorContext Monitor(Dictionary<nint, DisplayInfo> displays, DisplayInfo display) =>
        new(new(displays.Values.First(d => d.Primary).Id,
            displays.GetValueOrDefault(DesktopNative.MonitorFromWindow(DesktopNative.GetForegroundWindow(), 0))?.Id,
            displays.GetValueOrDefault(DesktopNative.PointerMonitor())?.Id), display.Id);

    internal void ShowOverlay(Action<DrawContext, int, int> draw, TimeSpan duration)
    {
        var displays = DesktopNative.Displays();
        ShowOverlay(draw, duration, displays.Values.Select(d => (Monitor(displays, d), d)));
    }

    internal void ShowOverlay(Action<DrawContext, int, int> draw, TimeSpan duration,
        IEnumerable<(MonitorContext Monitor, DisplayInfo Display)> targets)
    {
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(duration, TimeSpan.FromMilliseconds(int.MaxValue));
        HideOverlay();
        try
        {
            foreach (var (monitor, display) in targets)
                DrawLayer(monitor, display, c => draw(c, display.X, display.Y), layers);
            expiry = new();
            _ = Expire(expiry.Token);
        }
        catch { HideOverlay(); throw; }

        async Task Expire(CancellationToken token)
        {
            try { await Task.Delay(duration, token); }
            catch (OperationCanceledException) { return; }
            if (!token.IsCancellationRequested) HideOverlay();
        }
    }

    private static void DrawLayer(MonitorContext monitor, DisplayInfo display,
        Action<DrawContext> draw, List<Layer> target)
    {
        var chain = new DrawChain(monitor, display.Width / display.Scale,
            display.Height / display.Scale, display.Scale);
        var area = new DrawContext(chain);
        draw(area);
        var batch = area.Finish();
        if (batch.Commands.Count != 0) target.Add(new Layer(display, chain, batch));
    }

    internal void HideOverlay()
    {
        expiry?.Cancel();
        expiry?.Dispose();
        expiry = null;
        foreach (var layer in layers) layer.Dispose();
        layers.Clear();
    }

    public void Dispose()
    {
        tray?.Dispose();
        palette?.Dispose();
        HideOverlay();
    }

    private sealed class Layer : IDisposable
    {
        private readonly nint handle;
        private readonly BarRenderer? renderer;

        internal Layer(DisplayInfo display, DrawChain chain, DrawBatch batch)
        {
            // Layered + transparent passes mouse input through to other processes.
            const uint styles = 0x08000000 | 0x200000 | 0x80000 | 0x80 | 0x20 | 8;
            handle = NativeWindow.CreateWindowExW(styles, "STATIC", "", 0x80000000,
                display.X, display.Y, display.Width, display.Height, 0, 0, 0, 0);
            if (handle == 0) throw new Win32Exception();
            try
            {
                if (!SetLayeredWindowAttributes(handle, 0, 255, 2)) throw new Win32Exception();
                renderer = new(handle, chain);
                renderer.Render(chain, [batch]);
                NativeWindow.ShowWindow(handle, 4);
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            renderer?.Dispose();
            NativeWindow.DestroyWindow(handle);
        }

        [DllImport("user32", SetLastError = true)]
        private static extern bool SetLayeredWindowAttributes(nint handle, uint key, byte opacity, uint flags);
    }
}
