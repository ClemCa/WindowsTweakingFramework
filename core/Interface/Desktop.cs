namespace WindowsTaskbarFramework.Core.Interface;

/// <summary>
/// Scoped to the calling plugin. New registrations belong to that plugin,
/// even when it contributes to another plugin's bar or region.
/// </summary>
public interface IDesktop
{
    IReadOnlyList<IBar> Bars { get; }

    IBar CreateBar(string id, Edge edge, float thickness, string? monitorId = null);
    IBar GetBar(string id);
}
