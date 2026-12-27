namespace WindowsTweakingFramework;

public enum Edge { Top, Right, Bottom, Left }

/// <summary>
/// Fixed bars stack first, followed by auto-hiding bars. Order applies within each group.
/// Thickness is in device-independent pixels, perpendicular to the edge.
/// </summary>
public interface IBar : IRegistration
{
    string MonitorId { get; set; }
    Edge Edge { get; set; }
    float Thickness { get; set; }
    Color Background { get; set; }
    /// <summary>Menu to show on right-click when the item under the pointer has no context action.</summary>
    string? ContextMenuId { get; set; }
    /// <summary>Null follows the Windows taskbar preference.</summary>
    bool? AutoHide { get; set; }
    Orientation Orientation { get; }
    /// <summary>Reserve the shortcut only while this bar is hovered or focused and has no popup.</summary>
    IDisposable Hotkey(Key key, Action press, Modifiers modifiers = Modifiers.None);
    /// <summary>Observe key up/down while the bar itself has keyboard focus.</summary>
    IDisposable Listen(Action<KeyEvent> listener);
    /// <summary>Opt in after this bar is visible. One guard covers the entire session.</summary>
    Task<Rendering.ExplorerTaskbar> ReplaceExplorerAsync(CancellationToken token = default);

    IReadOnlyList<IRegion> Regions { get; }

    /// <summary>Use Fill for equal shares, Flex for weighted shares, or a fixed length.</summary>
    IRegion Region(string id, Length size);
    /// <summary>Return the current region or null if absent.</summary>
    IRegion? FindRegion(string id);
    /// <summary>Require an existing region. Throws if absent.</summary>
    IRegion GetRegion(string id);
}
