namespace WindowsTaskbarFramework.Core.Interface;

/// <summary>
/// Scoped to the calling plugin. New registrations belong to that plugin,
/// even when it contributes to another plugin's bar or region.
/// </summary>
public interface IDesktop
{
    IReadOnlyList<IBar> Bars { get; }

    IBar Bar(string id, Edge edge, float thickness, string? monitorId = null);
    /// <summary>Return the current bar or null if absent.</summary>
    IBar? FindBar(string id);
    /// <summary>Require an existing bar. Throws if absent.</summary>
    IBar GetBar(string id);
}
