using WindowsTaskbarFramework.Core.Interface;

namespace WindowsTaskbarFramework.Core;

/// <summary>Kept after unload so a later load can create a fresh instance.</summary>
public sealed record PluginRegistration(
    string Id,
    Func<IDesktop, IPluginManager, IPlugin> Create,
    bool AutoLoad = false)
{
    public PluginData Shared { get; } = new();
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
