using WindowsTweakingFramework.Windows;

namespace WindowsTweakingFramework;

/// <summary>One approved instance per desktop, running on its own STA thread and message loop.</summary>
public abstract class DesktopPlugin : IDisposable
{
    private Action<string, string?, Func<IReadOnlyList<LauncherEntry>>, Action?> addTray = null!;
    public string Id { get; private set; } = null!;
    protected KeyboardBindings Keyboard { get; } = new();
    internal KeyboardBindings Input => Keyboard;
    internal Rendering.DesktopSurfaces Surfaces { get; } = new();
    protected IReadOnlyList<ApplicationWindow> Applications => DesktopNative.Applications(DesktopNative.Displays());
    protected IReadOnlyList<DesktopDisplay> Displays => DesktopNative.Displays().Values
        .Select(d => new DesktopDisplay(d.Id, d.X, d.Y, d.Width, d.Height, d.Scale, d.Primary)).ToArray();
    protected nint ForegroundWindow => DesktopNative.GetForegroundWindow();

    protected void TogglePalette(Func<string, IReadOnlyList<PaletteEntry>> search, PaletteTheme? theme = null)
        => Surfaces.TogglePalette(search, theme ?? PaletteTheme.Default);

    /// <summary>Draw a temporary click-through layer per display. Origins are physical desktop pixels.</summary>
    protected void ShowOverlay(Action<DrawContext, int, int> draw, TimeSpan duration)
        => Surfaces.ShowOverlay(draw, duration);

    protected void HideOverlay() => Surfaces.HideOverlay();

    internal void Attach(string id, Action<string, string?, Func<IReadOnlyList<LauncherEntry>>, Action?> trayIcon)
    {
        Id = id;
        addTray = trayIcon;
    }

    public abstract void Initialize();
    public virtual void Dispose() { }

    /// <summary>Use an embedded PNG resource. The menu is evaluated each time it opens.</summary>
    protected void TrayIcon(string tooltip, string? icon, Func<IReadOnlyList<LauncherEntry>> menu, Action? click = null)
        => addTray(tooltip, icon, menu, click);

    protected void Disable() => _ = Hosting.PluginLauncher.DisableAsync(Id);
}
