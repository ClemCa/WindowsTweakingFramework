using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core.Interface;

/// <summary>
/// Shared handle for a bar, region or item. IDs are stable within the parent.
/// The host removes a plugin's registrations when it unloads.
/// </summary>
public interface IRegistration
{
    string Id { get; }
    IPlugin Owner { get; }

    /// <summary>Current allocation in the screen → bar → region → item hierarchy.</summary>
    DrawChain Chain { get; }

    // Reads participate in drawing bindings. Lower orders come first.
    int Order { get; set; }
    bool Visible { get; set; }

    /// <summary>Optional additional filter, evaluated before allocating space on a monitor.</summary>
    Func<MonitorContext, bool>? VisibleWhen { get; set; }

    /// <summary>Hosts skip the entire subtree when false. Recheck on MonitorRolesChanged.</summary>
    bool IsVisibleOn(MonitorContext monitor) => Visible && (VisibleWhen?.Invoke(monitor) ?? true);

    void Remove();
}
