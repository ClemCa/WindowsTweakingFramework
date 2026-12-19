using WindowsTaskbarFramework.Core.Drawing.Components;

namespace WindowsTaskbarFramework.Core.Interface;

public enum Edge { Top, Right, Bottom, Left }

/// <summary>
/// Bars on the same monitor edge stack inward in order, starting at the screen edge.
/// Thickness is in device-independent pixels, perpendicular to the edge.
/// </summary>
public interface IBar : IRegistration
{
    string MonitorId { get; set; }
    Edge Edge { get; set; }
    float Thickness { get; set; }
    Orientation Orientation { get; }

    IReadOnlyList<IRegion> Regions { get; }

    /// <summary>Use Fill for equal shares, Flex for weighted shares, or a fixed length.</summary>
    IRegion CreateRegion(string id, Length size);
    IRegion GetRegion(string id);
}
