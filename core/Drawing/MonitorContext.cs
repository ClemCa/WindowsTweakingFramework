namespace WindowsTaskbarFramework.Core.Drawing;

/// <summary>Host-reported monitor IDs. A null role matches no monitor.</summary>
public sealed record MonitorRoles(string? Main, string? Active, string? Perceived);

/// <summary>Shared by every allocation on this monitor, including after a resize.</summary>
public sealed class MonitorContext
{
    private readonly Dependency main = new(), active = new(), perceived = new();
    private volatile MonitorRoles roles;
    internal readonly Lock Gate = new();
    internal volatile ScreenThread? Worker;

    internal MonitorContext(MonitorRoles roles, string id) => (this.roles, Id) = (roles, id);

    public string Id { get; }
    /// <summary>The primary display.</summary>
    public bool IsMain => Matches(main, roles.Main);
    /// <summary>The display containing the foreground window.</summary>
    public bool IsActive => Matches(active, roles.Active);
    /// <summary>The display containing the mouse pointer.</summary>
    public bool IsPerceived => Matches(perceived, roles.Perceived);

    private bool Matches(Dependency source, string? id)
    {
        Dependency.Read(source);
        return Id == id;
    }

    internal void Publish(MonitorRoles next)
    {
        lock (Gate)
        {
            if (Worker is { } worker)
            {
                worker.PostRoles(next);
                return;
            }
        }
        Apply(next);
    }

    internal void Apply(MonitorRoles next)
    {
        var previous = roles;
        roles = next;
        if ((previous.Main == Id) != (next.Main == Id)) main.Notify();
        if ((previous.Active == Id) != (next.Active == Id)) active.Notify();
        if ((previous.Perceived == Id) != (next.Perceived == Id)) perceived.Notify();
    }
}
