namespace WindowsTaskbarFramework;

/// <summary>One approved instance per desktop, running on its own STA thread and message loop.</summary>
public abstract class DesktopPlugin : IDisposable
{
    private Action<string, string?, Func<IReadOnlyList<LauncherEntry>>, Action?> addTray = null!;
    public string Id { get; private set; } = null!;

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
