using WindowsTweakingFramework.Rendering;

namespace WindowsTweakingFramework;

public abstract partial class Plugin
{
    /// <summary>Contribute one notification icon on the primary display for this scope.</summary>
    protected void TrayIcon(string tooltip, string? icon, Func<IReadOnlyList<LauncherEntry>> menu, Action? click = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tooltip);
        ArgumentNullException.ThrowIfNull(menu);
        var scope = CaptureScope();
        TrayMenu? tray = null;
        DesktopChanged += Refresh;
        scope.Cleanup.Add(Remove);
        Refresh();

        void Remove()
        {
            tray?.Dispose();
            tray = null;
        }
        void Refresh()
        {
            if (Screen.Display?.Primary != true) Remove();
            else tray ??= new(Screen, Entries, tooltip, icon == null ? null : Path.GetFullPath(icon, PluginDirectory),
                click == null ? null : () => Invoke(click), framework: this is BuiltIn.ManagePluginsPlugin);
        }
        void Invoke(Action action)
        {
            if (scope.Closed || Stopping.IsCancellationRequested) return;
            using var restore = scope.Enter();
            try { action(); }
            catch (Exception e) when (Screen.ReportFailure != null) { Screen.ReportFailure(Id, e); }
        }
        IReadOnlyList<LauncherEntry> Entries()
        {
            LauncherEntry[] items = [];
            Invoke(() => items = menu().Select(e => new LauncherEntry(e.Label, () => Invoke(e.Launch))).ToArray());
            return items;
        }
    }
}
