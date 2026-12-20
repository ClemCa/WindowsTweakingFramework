using System.Reflection;

namespace WindowsTaskbarFramework.Core;

/// <summary>Validated once per plugin type, shared by all screen instances.</summary>
public sealed class PluginRegistration
{
    private readonly Type type;

    public PluginRegistration(Type type)
    {
        if (!typeof(Plugin).IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters ||
            type.GetConstructor(Type.EmptyTypes) == null)
            throw new InvalidOperationException($"{type.Name} must be a concrete Plugin with a public parameterless constructor.");
        Metadata = type.GetCustomAttribute<PluginAttribute>()
            ?? throw new InvalidOperationException($"{type.Name} needs a [Plugin] attribute.");
        ArgumentException.ThrowIfNullOrWhiteSpace(Metadata.Id);
        this.type = type;
    }

    public PluginAttribute Metadata { get; }
    public string Id => Metadata.Id;
    internal Plugin Create() => (Plugin)Activator.CreateInstance(type)!;
    public PluginData Shared { get; } = new();
    internal string? Directory { get; set; }
    internal bool Debug { get; set; }
}

/// <summary>Plugin-facing controls for plugins already registered by the host.</summary>
public interface IPluginManager
{
    IReadOnlyCollection<string> RegisteredIds { get; }
    IReadOnlyCollection<string> LoadedIds { get; }

    /// <summary>Create and initialize a registered plugin. Returns false if unknown or already loaded.</summary>
    bool Load(string id);

    /// <summary>Dispose the instance and remove its desktop contributions. Returns false if absent.</summary>
    bool Unload(string id);
}

/// <summary>All lifecycle calls run synchronously on the owning screen.</summary>
internal sealed class PluginManager(ScreenThread screen, Action<string, Exception> report) : IPluginManager
{
    private readonly Desktop desktop = new(report);
    private readonly Dictionary<string, PluginRegistration> registered = [];
    private readonly HashSet<string> loaded = [], changing = [];
    public IReadOnlyCollection<string> RegisteredIds => registered.Keys.ToArray();
    public IReadOnlyCollection<string> LoadedIds => loaded.ToArray();

    internal void Register(PluginRegistration registration) => registered.TryAdd(registration.Id, registration);

    internal void Unregister(string id)
    {
        registered.Remove(id);
        Unload(id);
    }

    private void Verify()
    {
        if (!screen.CheckAccess()) throw new InvalidOperationException("Use the owning screen thread.");
    }

    public bool Load(string id)
    {
        Verify();
        if (!registered.TryGetValue(id, out var registration) || loaded.Contains(id) || !changing.Add(id))
            return false;
        try
        {
            if (!screen.Load(registration, desktop.Open, this)) return false;
            return loaded.Add(id);
        }
        finally { changing.Remove(id); }
    }

    public bool Unload(string id)
    {
        Verify();
        if (!loaded.Contains(id) || !changing.Add(id)) return false;
        try
        {
            loaded.Remove(id);
            return screen.Unload(id);
        }
        finally { changing.Remove(id); }
    }
}
