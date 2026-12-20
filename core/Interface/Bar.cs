using WindowsTaskbarFramework.Core.Drawing.Components;
using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core.Interface;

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
    /// <summary>Null follows the Windows taskbar preference.</summary>
    bool? AutoHide { get; set; }
    Orientation Orientation { get; }
    /// <summary>Opt in after this bar is visible. One guard covers the entire session.</summary>
    Task<Renderer.ExplorerTaskbar> ReplaceExplorerAsync(CancellationToken token = default);

    IReadOnlyList<IRegion> Regions { get; }

    /// <summary>Use Fill for equal shares, Flex for weighted shares, or a fixed length.</summary>
    IRegion CreateRegion(string id, Length size);
    IRegion GetRegion(string id);
}
