using WindowsTweakingFramework.Hosting;
using System.Buffers;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Windows;

internal sealed partial class Catalog : IAsyncDisposable, IPluginManagement
{
    private readonly PluginRuntime runtime;
    private readonly LocalSettingsStore store;
    private readonly Action<string, Exception> report;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool stopped;
    public event Action? Changed;

    private readonly Func<bool, Task>? changeStartup;
    private readonly Func<bool> startupEnabled;
    private readonly Func<string, Task<string>>? request;
    private readonly PluginStore installed;
    private readonly Func<string, CancellationToken, Task<string>>? install;
    private Task<string> Request(string command) => request?.Invoke(command) ??
        throw new InvalidOperationException("Supervisor unavailable.");

    public Task<MarketplacePage> SearchMarketplaceAsync(string filter, int page, CancellationToken token) =>
        MarketplaceClient.Required.SearchAsync(filter, page, installed, token);

    // Installation re-enters the catalog via ActivateAsync. Do not hold gate here.
    public async Task InstallAsync(MarketplaceItem item, CancellationToken token)
    {
        if (install == null) throw new InvalidOperationException("Supervisor unavailable.");
        await install($"{item.Id}:{item.Version}", token).ConfigureAwait(false);
    }

    private readonly SemaphoreSlim startupGate = new(1, 1);
    public bool StartWithWindows => startupEnabled();
    public bool AutomaticUpdates => OperatingSystem.IsWindows() && WindowsStartup.AutomaticUpdates;
    public CliStatus Cli => OperatingSystem.IsWindows() ? CliInstallation.Status : CliStatus.Missing;
    public async Task<string> AddCliAsync(CancellationToken token)
    {
        string result = await Request("cli-add").ConfigureAwait(false);
        while (result == "busy")
        {
            await Task.Delay(500, token).ConfigureAwait(false);
            result = await Request("cli-result").ConfigureAwait(false);
        }
        return result;
    }
    public async Task CheckForUpdatesAsync(CancellationToken token)
    {
        await Request("check-update").ConfigureAwait(false);
        while (await Request("update-status").ConfigureAwait(false) == "busy")
            await Task.Delay(500, token).ConfigureAwait(false);
    }
    public async Task SetAutomaticUpdatesAsync(bool enabled)
    {
        await Request(enabled ? "updates-on" : "updates-off").ConfigureAwait(false);
        Changed?.Invoke();
    }

    internal Catalog(Action<string, Exception> report, LocalSettingsStore? store = null,
        Func<bool, Task>? changeStartup = null, Func<bool>? startupEnabled = null,
        Func<string, Task<string>>? request = null, Func<string, CancellationToken, Task<string>>? install = null,
        PluginStore? installed = null)
    {
        this.changeStartup = changeStartup;
        this.startupEnabled = startupEnabled ?? (() => changeStartup != null && WindowsStartup.Enabled);
        this.store = store ?? LocalSettings.Store;
        this.request = request;
        this.install = install;
        this.installed = installed ?? PluginStore.Default;
        this.report = report;
        runtime = new PluginRuntime(Failed);
        runtime.Changed += () => Changed?.Invoke();
    }

    public async Task SetStartWithWindowsAsync(bool enabled)
    {
        if (changeStartup == null) throw new InvalidOperationException("Startup settings unavailable.");
        await startupGate.WaitAsync().ConfigureAwait(false);
        try { await changeStartup(enabled).ConfigureAwait(false); }
        finally
        {
            startupGate.Release();
            Changed?.Invoke();
        }
    }

    internal async Task<WindowsHost> StartAsync()
    {
        await gate.WaitAsync();
        try
        {
            await ReadAsync();
            var host = await WindowsHost.StartAsync(AttachAsync);
            await RestoreAsync();
            return host;
        }
        finally { gate.Release(); }
    }

    internal Task AttachAsync(ScreenThread screen)
    {
        screen.PluginManagement = this;
        return runtime.AttachAsync(screen);
    }

    internal async Task SerializeAsync(Func<Task> action)
    {
        await gate.WaitAsync();
        try { if (!stopped) await action(); }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await SerializeAsync(() =>
        {
            stopped = true;
            foreach (var module in modules.Values)
            {
                module.Expiry?.Dispose();
                module.Watch?.Dispose();
            }
            return Task.CompletedTask;
        });
    }

    private const string Settings = "core.plugins";
    // LocalLow may select an installed ID and disable it. Only the protected
    // installation record can name a build. Debug paths are session-only.
    private sealed record Entry(string Id, bool Disabled = false)
    {
        [System.Text.Json.Serialization.JsonPropertyName("Build")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public Guid? PreviousBuild { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("Path")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? PreviousPath { get; init; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? Copy { get; init; }
        [System.Text.Json.Serialization.JsonPropertyName("Debug")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool WasDebug { get; init; }
        internal bool Previous => !WasDebug && (PreviousBuild != null || PreviousPath != null);
        internal string Path { get; init; } = "";
        internal string? Name { get; init; }
        internal bool Debug { get; init; }
        internal bool Desktop { get; init; }
        internal Guid Build { get; init; }
    }
    private Entry Installed(InstalledPlugin plugin) => new(plugin.Id)
    {
        Path = installed.Entry(plugin), Name = plugin.Name, Build = plugin.Build, Desktop = plugin.Desktop
    };
    private sealed record Startup(Entry[] Plugins, string[] Disabled, string[]? Enabled = null);
    private sealed class Module(PluginAssembly? context, PluginRegistration registration)
    {
        internal PluginAssembly? Context => context;
        internal PluginRegistration Registration => registration;
        internal Timer? Expiry;
        internal BuildWatch? Watch;
    }
    private readonly Dictionary<string, Module> modules = new(StringComparer.OrdinalIgnoreCase);
    private Startup startup = new([], []);

    internal async Task ReadAsync()
    {
        try
        {
            var state = await store.ReadAsync(Settings, startup);
            if (state.Plugins == null || state.Disabled == null ||
                state.Plugins.Any(e => e == null || string.IsNullOrWhiteSpace(e.Id)) ||
                state.Plugins.DistinctBy(e => e.Id).Count() != state.Plugins.Length)
                throw new JsonException("Invalid startup catalog.");
            for (int i = 0; i < state.Plugins.Length; ++i)
            {
                var entry = state.Plugins[i];
                try
                {
                    if (installed.Current(entry.Id) is { } current)
                        state.Plugins[i] = Installed(current) with { Disabled = entry.Disabled };
                }
                catch (Exception e) { report(entry.Id, e); }
            }
            startup = state;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            report(Settings, e);
        }
        foreach (var builtin in Engine.BuiltInPlugins)
        {
            bool enabled = IsEnabled(builtin);
            if (enabled == builtin.EnabledByDefault) continue;
            if (enabled) await runtime.EnableAsync(builtin);
            else await runtime.DisableAsync(builtin.Id);
        }
    }

    private bool IsEnabled(PluginRegistration builtin) => !startup.Disabled.Contains(builtin.Id) &&
        (builtin.EnabledByDefault || startup.Enabled?.Contains(builtin.Id) == true);

    internal async Task RestoreAsync()
    {
        foreach (var entry in startup.Plugins)
        {
            if (entry.Disabled || entry.Previous && request != null) continue;
            try
            {
                var plugin = installed.Require(entry.Id, entry.Build);
                if (plugin.Desktop)
                {
                    await StartDesktopAsync(entry);
                    continue;
                }
                if (modules.ContainsKey(entry.Path)) throw new InvalidDataException("Duplicate startup path.");
                var module = await PrepareAsync(entry.Path, entry.Id, plugin);
                modules.Add(entry.Path, module);
                try { await runtime.EnableAsync(module.Registration); }
                catch (Exception e) { Failed(entry.Id, e); }
            }
            catch (Exception e) { report(entry.Id, e); }
        }
    }

    // Prompt after the runtime is ready, so waiting for consent cannot time out
    // a framework update. Declining preserves the option to retry via Enable.
    internal Task ReviewPreviousAsync() => SerializeAsync(async () =>
    {
        foreach (var entry in startup.Plugins.Where(e => e.Previous && !e.Disabled).ToArray())
        {
            try { await ReviewAsync(entry); }
            catch (Exception e) { report(entry.Id, e); }
        }
    });

    private async Task ReviewAsync(Entry entry)
    {
        string command = entry.PreviousBuild != null ? $"review:{entry.Id}:{entry.PreviousBuild:N}" :
            "display-review:" + JsonSerializer.Serialize(await PreviousDisplay.DescribeAsync(entry.Id, entry.Copy ?? entry.PreviousPath!));
        if (await Request(command) == "declined")
        {
            await DisableAsync(entry.Id);
            return;
        }
        var plugin = installed.Current(entry.Id) ?? throw new UnauthorizedAccessException("No approved installation.");
        await ActivateAsync(entry.Id, plugin.Build);
    }

    private static PluginRegistration Discover(Assembly assembly)
    {
        var entries = assembly.GetExportedTypes().Where(t => t.IsDefined(typeof(PluginAttribute), false)).ToArray();
        if (entries.Length != 1)
            throw new InvalidOperationException("Export exactly one public [Plugin] class per DLL.");
        return new(entries[0]);
    }

    internal static void ValidateEntry(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\") ||
            Path.GetExtension(path).ToLowerInvariant() is not (".dll" or ".exe" or ".js" or ".mjs" or ".cjs" or ".ts"))
            throw new ArgumentException("Expected an absolute local DLL, EXE, JavaScript or TypeScript path.");
        if (!File.Exists(path)) throw new FileNotFoundException("Plugin not found.", path);
    }

    private async Task<Module> PrepareAsync(string path, string? expected, InstalledPlugin? plugin = null)
    {
        bool debug = plugin == null;
        ValidateEntry(path);
        using var locked = plugin == null ? null : installed.Open(plugin);
        var context = path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? new PluginAssembly(path, debug) : null;
        try
        {
            var registration = context == null ? await ExternalPlugin.ReadAsync(path) : Discover(context.ReadAssembly(path));
            registration.Directory = Path.GetDirectoryName(path);
            registration.Debug = debug;
            if (expected != null && registration.Id != expected)
                throw new InvalidOperationException($"Expected {expected}, found {registration.Id}.");
            if (plugin != null && (plugin.Desktop || plugin.DisplaySource == null && registration.Metadata.Name != plugin.Name ||
                registration.Metadata.ApiVersion != plugin.Api))
                throw new InvalidDataException("Display plugin description disagrees with its signed release.");
            if (registration.Id.StartsWith("core.", StringComparison.OrdinalIgnoreCase) || debug &&
                (installed.Current(registration.Id) != null ||
                    modules.Any(p => p.Value.Expiry == null && !modules.Comparer.Equals(p.Key, path) &&
                        p.Value.Registration.Id == registration.Id)))
                throw new InvalidOperationException($"Reserved or duplicate ID: {registration.Id}");
            var prepared = new Module(context, registration);
            if (debug) prepared.Watch = new BuildWatch(path, () => Reload(path, prepared));
            return prepared;
        }
        catch { context?.Unload(); throw; }
    }

    private async Task<string> EnableDebugAsync(string path, string? expected = null)
    {
        modules.TryGetValue(path, out var old);
        if (old != null && expected != null && old.Registration.Id != expected)
            throw new InvalidOperationException($"Expected {expected}, found {old.Registration.Id}.");
        var next = await PrepareAsync(path, old?.Registration.Id ?? expected);
        bool running = old != null && old.Expiry == null;
        bool activating = false;
        try
        {
            if (running) await runtime.DisableAsync(old!.Registration.Id);
            activating = true;
            await runtime.EnableAsync(next.Registration);
        }
        catch
        {
            next.Watch?.Dispose();
            if (activating)
            {
                try { await runtime.DisableAsync(next.Registration.Id); }
                catch (Exception e) { report(next.Registration.Id, e); }
            }
            next.Context?.Unload();
            if (running)
            {
                try { await runtime.EnableAsync(old!.Registration); }
                catch (Exception e) { Failed(old!.Registration.Id, e); }
            }
            throw;
        }
        modules[path] = next;
        old?.Watch?.Dispose();
        old?.Expiry?.Dispose();
        old?.Context?.Unload();
        return next.Registration.Id;
    }

    private async Task DeactivateAsync(string path)
    {
        if (!modules.TryGetValue(path, out var module) || module.Expiry != null) return;
        module.Watch?.Dispose();
        module.Watch = null;

        try { await runtime.DisableAsync(module.Registration.Id); }
        finally { ScheduleUnload(path, module); }
    }

    private void ScheduleUnload(string path, Module module)
    {
        Timer? timer = null;
        timer = new Timer(_ => Background(module.Registration.Id, () =>
        {
            if (module.Expiry == timer && modules.GetValueOrDefault(path) == module)
            {
                modules.Remove(path);
                timer!.Dispose();
                module.Context?.Unload();
            }
            return Task.CompletedTask;
        }), null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
        module.Expiry = timer;
    }

    internal async Task DebugAsync(string path)
    {
        path = Path.GetFullPath(path);
        string id = await EnableDebugAsync(path);
        crashes.Remove(id);
        var entry = new Entry(id) { Path = path, Debug = true, Name = modules[path].Registration.Metadata.Name };
        if (startup.Plugins.Any(e => e.Id == id && e.Debug && !e.Disabled &&
            modules.Comparer.Equals(e.Path, path))) return;
        var next = startup with { Plugins = [.. startup.Plugins.Where(e => e.Id != id), entry] };
        try { await SaveAsync(next); }
        catch { await DeactivateAsync(path); throw; }

        foreach (var (previous, module) in modules.Where(p => p.Value.Expiry != null &&
                     p.Value.Registration.Id == id).ToArray())
        {
            modules.Remove(previous);
            module.Expiry!.Dispose();
            module.Context?.Unload();
        }
    }

    internal async Task DisableAsync(string id)
    {
        // Stop the plugin even when settings storage is unavailable. Keep the
        // session decision so a later catalog write can persist it as well.
        Task stop;
        if (Engine.BuiltInPlugins.Any(p => p.Id == id))
        {
            startup = startup with
            {
                Disabled = [.. startup.Disabled.Append(id).Distinct()],
                Enabled = [.. (startup.Enabled ?? []).Where(name => name != id)]
            };
            stop = runtime.DisableAsync(id);
        }
        else
        {
            var entry = startup.Plugins.FirstOrDefault(e => e.Id == id) ?? throw new KeyNotFoundException(id);
            var name = modules.GetValueOrDefault(entry.Path)?.Registration.Metadata.Name ?? entry.Name;
            startup = startup with
            {
                Plugins = [.. startup.Plugins.Select(e => e == entry ? entry with { Disabled = true, Name = name } : e)]
            };
            stop = entry.Desktop ? StopDesktopAsync(entry) : DeactivateAsync(entry.Path);
        }
        try { await stop; }
        finally
        {
            // A plugin can throw from Dispose. Still remove it from startup.
            Changed?.Invoke();
            try { await SaveAsync(startup); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                throw new IOException($"Disabled {id} for this session, but could not save the change: {e.Message}", e);
            }
        }
    }

    internal async Task EnableBuiltInAsync(string id)
    {
        var plugin = Engine.BuiltInPlugins.Single(p => p.Id == id);
        bool wasEnabled = IsEnabled(plugin);
        try
        {
            await runtime.EnableAsync(plugin);
            await SaveAsync(startup with
            {
                Disabled = [.. startup.Disabled.Where(name => name != id)],
                Enabled = plugin.EnabledByDefault ? startup.Enabled : [.. (startup.Enabled ?? []).Append(id).Distinct()]
            });
        }
        catch
        {
            if (!wasEnabled) await runtime.DisableAsync(id);
            throw;
        }
        crashes.Remove(id);
    }

    async Task<IReadOnlyList<PluginStatus>> IPluginManagement.ListAsync()
    {
        IReadOnlyList<PluginStatus> result = [];
        await SerializeAsync(async () =>
        {
            List<PluginStatus> desktop = [];
            foreach (var e in startup.Plugins.Where(e => e.Desktop))
            {
                var state = e.Disabled ? PluginState.Disabled :
                    await Request($"status:{e.Id}:{e.Build:N}") == "running" ? PluginState.Enabled : PluginState.Failed;
                desktop.Add(new(e.Id, e.Name ?? e.Id, state));
            }
            result = [
                .. Engine.BuiltInPlugins.Select(p => new PluginStatus(p.Id, p.Metadata.Name,
                    IsEnabled(p) ? runtime.State(p.Id) : PluginState.Disabled)),
                .. desktop,
                .. startup.Plugins.Where(e => !e.Desktop).Select(e => new PluginStatus(e.Id,
                    modules.GetValueOrDefault(e.Path)?.Registration.Metadata.Name ?? e.Name ?? e.Id,
                    State(e)))
            ];
        });
        return result;
    }

    private PluginState State(Entry entry)
    {
        if (entry.Disabled) return PluginState.Disabled;
        if (!modules.TryGetValue(entry.Path, out var module) || module.Expiry != null ||
            module.Registration.Id != entry.Id) return PluginState.Failed;
        return runtime.State(entry.Id);
    }

    Task IPluginManagement.SetEnabledAsync(string id, bool enabled) => SerializeAsync(async () =>
    {
        if (!enabled) await DisableAsync(id);
        else if (Engine.BuiltInPlugins.Any(p => p.Id == id)) await EnableBuiltInAsync(id);
        else
        {
            var entry = startup.Plugins.First(e => e.Id == id);
            if (!entry.Debug)
            {
                if (entry.Previous && request != null) { await ReviewAsync(entry); return; }
                var plugin = installed.Current(id) ?? throw new UnauthorizedAccessException("Register a signed release first.");
                await ActivateAsync(id, plugin.Build);
                return;
            }
            if (State(entry) is PluginState.Disabled or PluginState.Failed)
            {
                await EnableDebugAsync(entry.Path, entry.Id);
                try
                {
                    var active = entry with { Disabled = false, Name = modules[entry.Path].Registration.Metadata.Name };
                    await SaveAsync(startup with { Plugins = [.. startup.Plugins.Select(e => e == entry ? active : e)] });
                }
                catch { await DeactivateAsync(entry.Path); throw; }
                crashes.Remove(id);
            }
        }
    });

    private Task StartDesktopAsync(Entry entry) => Request($"start:{entry.Id}:{entry.Build:N}");

    private Task StopDesktopAsync(Entry entry) => Request($"stop:{entry.Id}:{entry.Build:N}");

    internal async Task ActivateAsync(string id, Guid build)
    {
        var plugin = installed.Require(id, build);
        var entry = Installed(plugin);
        var old = startup.Plugins.SingleOrDefault(e => e.Id == (plugin.Replaces ?? id));
        if (old is { Debug: true, Disabled: false })
            throw new InvalidOperationException("Disable the debugging session before installing a signed release.");
        var previous = old == null ? null : modules.GetValueOrDefault(old.Path);
        bool running = previous is { Expiry: null };
        bool replaceDesktop = old is { Desktop: true, Disabled: false } && old.Build != build;
        var next = plugin.Desktop ? null : await PrepareAsync(entry.Path, id, plugin);
        bool starting = false;
        try
        {
            if (replaceDesktop) await StopDesktopAsync(old!);
            if (running) await runtime.DisableAsync(old!.Id);
            starting = true;
            if (next == null) await StartDesktopAsync(entry);
            else
            {
                await runtime.EnableAsync(next.Registration);
                await runtime.InitializedAsync(id).WaitAsync(TimeSpan.FromSeconds(15));
            }
            await SaveAsync(startup with { Plugins = [.. startup.Plugins.Where(e => e != old && e.Id != id), entry] });
        }
        catch
        {
            if (starting)
            {
                try
                {
                    if (next == null) await StopDesktopAsync(entry);
                    else await runtime.DisableAsync(id);
                }
                catch (Exception e) { report(id, e); }
            }
            next?.Context?.Unload();
            try
            {
                if (replaceDesktop) await StartDesktopAsync(old!);
                if (running) await runtime.EnableAsync(previous!.Registration);
            }
            catch (Exception e) { report(id, e); }
            throw;
        }
        if (previous != null)
        {
            modules.Remove(old!.Path);
            previous.Expiry?.Dispose();
            previous.Watch?.Dispose();
            previous.Context?.Unload();
        }
        if (next != null) modules[entry.Path] = next;
        crashes.Remove(id);
        Changed?.Invoke();
    }

    private async Task SaveAsync(Startup next)
    {
        await store.WriteAsync(Settings, next with { Plugins = [.. next.Plugins.Where(e => !e.Debug)] });
        startup = next;
    }

    // Plugins get independent dependency graphs, sharing the host's public contracts.
    internal sealed class PluginAssembly(string path, bool debug) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(path);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Size, DateTime Modified)> files =
            new(StringComparer.OrdinalIgnoreCase);
        internal bool IsCurrent => files.All(pair => new FileInfo(pair.Key) is { Exists: true } file &&
            pair.Value == (file.Length, file.LastWriteTimeUtc));
        internal Assembly ReadAssembly(string file)
        {
            using var dll = File.OpenRead(file);
            files[file] = (dll.Length, File.GetLastWriteTimeUtc(file));
            var symbols = Path.ChangeExtension(file, ".pdb");
            using var pdb = debug && File.Exists(symbols) ? File.OpenRead(symbols) : null;
            // LoadFromStream can read an exposed MemoryStream buffer directly. Reuse
            // that buffer instead of allocating another DLL-sized array on every reload.
            int length = checked((int)dll.Length);
            byte[] buffer = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                dll.ReadExactly(buffer.AsSpan(0, length));
                using var image = new MemoryStream(buffer, 0, length, writable: false, publiclyVisible: true);
                return LoadFromStream(image, pdb);
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        protected override Assembly? Load(AssemblyName name)
        {
            var contract = typeof(Plugin).Assembly;
            if (name.Name == contract.GetName().Name) return contract;
            return resolver.ResolveAssemblyToPath(name) is { } file ? ReadAssembly(file) : null;
        }
        protected override nint LoadUnmanagedDll(string name) =>
            resolver.ResolveUnmanagedDllToPath(name) is { } file ? LoadUnmanagedDllFromPath(file) : 0;
    }
}
