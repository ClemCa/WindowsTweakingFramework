using WindowsTaskbarFramework.Core.Default;
using WindowsTaskbarFramework.Core.Default.Taskbar;
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Interface;

namespace WindowsTaskbarFramework.Core;

public class Engine
{
    public static Engine Instance { get; } = new();
    
    // One monitor-local root per screen. Rebuild its descendants after a size or DPI change.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DrawChain> screens = [];

    private volatile MonitorRoles roles = new(null, null, null);
    public MonitorRoles MonitorRoles => roles;
    public event Action? MonitorRolesChanged;

    /// <summary>Publish on the host thread. Each worker applies changes between frames.</summary>
    public void SetMonitorRoles(MonitorRoles roles)
    {
        ArgumentNullException.ThrowIfNull(roles);
        if (roles == this.roles) return;
        this.roles = roles;
        foreach (var screen in screens.Values)
            screen.Monitor.Publish(roles);
        MonitorRolesChanged?.Invoke();
    }

    public DrawChain SetScreen(string monitorId, float width, float height, float scale = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(monitorId);
        var monitor = screens.TryGetValue(monitorId, out var existing)
            ? existing.Monitor : new MonitorContext(roles, monitorId);
        return screens[monitorId] = new DrawChain(monitor, width, height, scale);
    }

    public DrawChain GetScreen(string monitorId) => screens[monitorId];

    internal void ForgetScreen(MonitorContext monitor)
    {
        if (screens.TryGetValue(monitor.Id, out var root) && root.Monitor == monitor)
            screens.TryRemove(new KeyValuePair<string, DrawChain>(monitor.Id, root));
    }

    /// <summary>Call on the host after SetScreen, before creating this monitor's widgets.</summary>
    public ScreenThread StartScreenThread(string monitorId) => new(GetScreen(monitorId).Monitor);

    /// <summary>Offset is the total thickness of preceding bars on this edge, in logical pixels.</summary>
    public DrawChain CreateBarChain(string monitorId, Edge edge, float thickness, float offset = 0) =>
        CreateBarChain(GetScreen(monitorId), edge, thickness, offset);

    internal static DrawChain CreateBarChain(DrawChain screen, Edge edge, float thickness, float offset)
    {
        if (!float.IsFinite(offset) || offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        var (w, h) = screen.GetSize();
        return screen.Child(edge switch
        {
            Edge.Top => new Rect(0, offset, w, thickness),
            Edge.Bottom => new Rect(0, h - offset - thickness, w, thickness),
            Edge.Left => new Rect(offset, 0, thickness, h),
            Edge.Right => new Rect(w - offset - thickness, 0, thickness, h),
            _ => throw new ArgumentOutOfRangeException(nameof(edge))
        });
    }

    #region Plugin Management
    // Register built-ins before loading startup plugins, so replacements can unload them by ID.
    public static IReadOnlyList<PluginRegistration> BuiltInPlugins { get; } =
    [
        new(TaskbarPlugin.PluginId, (desktop, _) => new TaskbarPlugin(desktop), AutoLoad: true),
        new(StartMenuPlugin.PluginId, (_, _) => new StartMenuPlugin(), AutoLoad: true)
    ];

    private readonly List<IPlugin> _plugins = new List<IPlugin>();
    public IReadOnlyList<IPlugin> Plugins => _plugins.AsReadOnly();

    public static void RegisterPlugin(IPlugin plugin)
    {
        if (!Instance._plugins.Contains(plugin))
        {
            plugin.OnEnabled += () => Instance._plugins.Add(plugin);
            plugin.OnDisabled += () => Instance._plugins.Remove(plugin);
            plugin.Initialize();
        }
    }
    #endregion Plugin Management
}
