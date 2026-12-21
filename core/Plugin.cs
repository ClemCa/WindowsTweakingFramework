namespace WindowsTaskbarFramework;

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PluginAttribute(string id) : Attribute
{
    public string Id { get; } = id;
    public string? Name { get; init; }
    public string? Author { get; init; }
    public string? Description { get; init; }
    public string? Website { get; init; }
    public string? Version { get; init; }
}

/// <summary>One instance per screen. Use the host services from Initialize onward.</summary>
public abstract partial class Plugin : IDisposable
{
    public PluginMetadata Metadata { get; private set; } = null!;
    public string Id => Metadata.Id;
    protected IPluginManager Plugins { get; private set; } = null!;
    protected IDesktop Desktop { get; private set; } = null!;

    public abstract void Initialize();
    public virtual void Dispose() { }
}

public sealed record PluginMetadata(string Id, string Name, string? Author,
    string? Description, string? Version, string? Website);
