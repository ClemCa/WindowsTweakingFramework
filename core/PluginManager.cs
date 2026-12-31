namespace WindowsTweakingFramework;

internal enum PluginState { Disabled, Starting, Enabled, Failed }
internal enum CliStatus { Missing, Available, OnPath }
internal sealed record PluginStatus(string Id, string Name, PluginState State)
{
    internal bool Enabled => State == PluginState.Enabled;
}

internal sealed record MarketplaceItem(string Id, string Name, string Version, bool Desktop, string Description,
    double Rating, long RatingCount, string? InstalledVersion, bool SameRelease,
    bool SwitchProvider = false, string? LocalId = null, bool LocalBuild = false)
{
    internal bool HasUpdate => InstalledVersion != null && !SameRelease &&
        System.Version.Parse(InstalledVersion) < System.Version.Parse(Version);
}
internal sealed record MarketplacePage(IReadOnlyList<MarketplaceItem> Items, int Page, int Total, bool HasNext);

internal interface IPluginManagement
{
    event Action Changed;
    bool StartWithWindows { get; }
    Task SetStartWithWindowsAsync(bool enabled);
    bool AutomaticUpdates { get; }
    Task SetAutomaticUpdatesAsync(bool enabled);
    Task CheckForUpdatesAsync(CancellationToken token);
    CliStatus Cli { get; }
    Task<string> AddCliAsync(CancellationToken token);
    Task<IReadOnlyList<PluginStatus>> ListAsync();
    Task SetEnabledAsync(string id, bool enabled);
    Task<MarketplacePage> SearchMarketplaceAsync(string filter, int page, CancellationToken token);
    Task InstallAsync(MarketplaceItem item, CancellationToken token);
}

/// <summary>Plugin-facing controls for plugins already registered by the host.</summary>
public interface IPluginManager
{
    IReadOnlyList<PluginMetadata> Registered { get; }
    IReadOnlyList<PluginMetadata> Loaded { get; }
    PluginMetadata? Find(string id);
    PluginMetadata Get(string id);
    bool IsRegistered(string id);
    bool IsLoaded(string id);

    /// <summary>Create and initialize a registered plugin. Returns false if unknown or already loaded.</summary>
    bool Load(string id);

    /// <summary>Dispose the instance and remove its desktop contributions. Returns false if absent.</summary>
    bool Unload(string id);
}

/// <summary>All lifecycle calls run synchronously on the owning screen.</summary>
internal sealed class PluginManager(ScreenThread screen, Action<string, Exception> report, Action? changed = null) : IPluginManager
{
    // The catalog reads these snapshots without waiting for the screen pump.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> initialization = new();
    internal Task? Initialization(string id) => initialization.GetValueOrDefault(id);
    private readonly Desktop desktop = new(report);
    private readonly Dictionary<string, PluginRegistration> registered = [];
    private readonly Dictionary<string, Plugin> instances = [];
    private readonly HashSet<string> changing = [];
    private bool stopping;
    public IReadOnlyList<PluginMetadata> Registered
    {
        get { Verify(); return registered.Values.Select(r => r.Metadata).ToArray(); }
    }
    public IReadOnlyList<PluginMetadata> Loaded
    {
        get { Verify(); return instances.Values.Select(p => p.Metadata).ToArray(); }
    }
    public PluginMetadata? Find(string id) { Verify(); return registered.GetValueOrDefault(id)?.Metadata; }
    public PluginMetadata Get(string id) => Find(id) ?? throw new KeyNotFoundException(id);
    public bool IsRegistered(string id) => Find(id) != null;
    public bool IsLoaded(string id) { Verify(); return instances.ContainsKey(id); }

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
        if (stopping || !registered.TryGetValue(id, out var registration) || instances.ContainsKey(id) || !changing.Add(id))
            return false;
        try
        {
            var plugin = registration.Create();
            try
            {
                plugin.Attach(screen, registration, desktop, this);
                plugin.Initialize();
                instances.Add(id, plugin);
                var ready = plugin.Initialization;
                initialization[id] = ready;
                if (!ready.IsCompleted) _ = ready.ContinueWith(_ => changed?.Invoke(), TaskScheduler.Default);
                changed?.Invoke();
                return true;
            }
            catch
            {
                try { Stop(plugin); }
                catch (Exception error) { report(id, error); }
                throw;
            }
        }
        finally { changing.Remove(id); }
    }

    public bool Unload(string id)
    {
        Verify();
        if (!instances.Remove(id, out var plugin)) return false;
        initialization.TryRemove(id, out _);
        changed?.Invoke();
        changing.Add(id);
        try
        {
            Stop(plugin);
            return true;
        }
        finally { changing.Remove(id); }
    }

    private static void Stop(Plugin plugin)
    {
        try { plugin.Stop(); }
        finally { plugin.Dispose(); }
    }

    internal void Shutdown()
    {
        stopping = true;
        foreach (var id in instances.Keys.Reverse().ToArray())
        {
            try { Unload(id); }
            catch (Exception error) { report(id, error); }
        }
    }
}
