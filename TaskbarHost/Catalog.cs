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
    private Task<string> Request(string command) => request?.Invoke(command) ??
        throw new InvalidOperationException("Supervisor unavailable.");
    private async Task<string> CopyAsync(string path) => PluginCopy.Create(request == null
        ? Path.Combine(store.DirectoryPath, "Plugins", Guid.NewGuid().ToString("N"))
        : await Request("allocate"), path);
    private readonly SemaphoreSlim startupGate = new(1, 1);
    public bool StartWithWindows => startupEnabled();
    public bool AutomaticUpdates => OperatingSystem.IsWindows() && WindowsStartup.AutomaticUpdates;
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
        Func<string, Task<string>>? request = null)
    {
        this.changeStartup = changeStartup;
        this.startupEnabled = startupEnabled ?? (() => changeStartup != null && WindowsStartup.Enabled);
        this.store = store ?? LocalSettings.Store;
        this.request = request;
        this.report = report;
        runtime = new PluginRuntime(Failed);
        runtime.Changed += () => Changed?.Invoke();
    }

    public async Task SetStartWithWindowsAsync(bool enabled)
    {
        if (changeStartup == null) throw new InvalidOperationException("Startup settings unavailable.");
        await startupGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await changeStartup(enabled).ConfigureAwait(false);
            if (StartWithWindows) await SerializeAsync(CopyExistingAsync).ConfigureAwait(false);
        }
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
    private sealed record Entry(string Id, string Path, bool Debug = false, bool Disabled = false,
        string? Name = null, string? Copy = null, Guid? Build = null);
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
                state.Plugins.Any(e => e == null || string.IsNullOrWhiteSpace(e.Id) || string.IsNullOrWhiteSpace(e.Path)))
                throw new JsonException("Invalid startup catalog.");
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
        if (StartWithWindows)
        {
            try { await CopyExistingAsync(); }
            catch (Exception e) { report("startup", e); }
        }
        foreach (var entry in startup.Plugins)
        {
            if (entry.Disabled) continue;
            try
            {
                if (entry.Build is Guid build)
                {
                    await StartDesktopAsync(entry);
                    continue;
                }
                if (modules.ContainsKey(entry.Path)) throw new InvalidDataException("Duplicate startup path.");
                var module = await PrepareAsync(entry.Path, entry.Debug, entry.Id, entry.Copy);
                modules.Add(entry.Path, module);
                try { await runtime.EnableAsync(module.Registration); }
                catch (Exception e) { Failed(entry.Id, e); }
            }
            catch (Exception e) { report(entry.Id, e); }
        }
    }

    private static PluginRegistration Discover(Assembly assembly)
    {
        var entries = assembly.GetExportedTypes().Where(t => t.IsDefined(typeof(PluginAttribute), false)).ToArray();
        if (entries.Length != 1)
            throw new InvalidOperationException("Export exactly one public [Plugin] class per DLL.");
        return new(entries[0]);
    }

    private async Task<Module> PrepareAsync(string key, bool debug, string? expected, string? copy = null)
    {
        string path = debug ? key : copy ?? key;
        PluginCopy.ValidateEntry(path);
        var context = path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? new PluginAssembly(path, debug) : null;
        try
        {
            var registration = context == null ? await ExternalPlugin.ReadAsync(path) : Discover(context.ReadAssembly(path));
            registration.Directory = Path.GetDirectoryName(path);
            registration.Debug = debug;
            if (expected != null && registration.Id != expected)
                throw new InvalidOperationException($"Expected {expected}, found {registration.Id}.");
            if (registration.Id.StartsWith("core.", StringComparison.OrdinalIgnoreCase) ||
                startup.Plugins.Any(e => e.Build != null && e.Id == registration.Id) ||
                modules.Any(p => p.Value.Expiry == null && !modules.Comparer.Equals(p.Key, key) &&
                    p.Value.Registration.Id == registration.Id))
                throw new InvalidOperationException($"Reserved or duplicate ID: {registration.Id}");
            var prepared = new Module(context, registration);
            if (debug) prepared.Watch = new BuildWatch(path, () => Reload(path, prepared));
            return prepared;
        }
        catch { context?.Unload(); throw; }
    }

    private async Task<string> EnableAsync(string path, bool debug, string? expected = null, string? copy = null)
    {
        modules.TryGetValue(path, out var old);
        if (old != null && expected != null && old.Registration.Id != expected)
            throw new InvalidOperationException($"Expected {expected}, found {old.Registration.Id}.");
        if (old != null && expected != null && !debug && !old.Registration.Debug && old.Context?.IsCurrent == true)
        {
            old.Expiry?.Dispose();
            old.Expiry = null;
            try { await runtime.EnableAsync(old.Registration); }
            catch { await DeactivateAsync(path); throw; }
            return old.Registration.Id;
        }

        var next = await PrepareAsync(path, debug, old?.Registration.Id ?? expected, copy);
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

    private async Task CopyExistingAsync()
    {
        List<Entry> entries = [];
        bool failed = false;
        foreach (var entry in startup.Plugins)
        {
            var next = entry;
            if (!entry.Debug && entry.Build == null && entry.Copy == null && File.Exists(entry.Path))
            {
                try { next = entry with { Copy = await CopyAsync(entry.Path) }; }
                catch (Exception e) { report(entry.Id, e); failed = true; }
            }
            entries.Add(next);
        }
        if (!entries.SequenceEqual(startup.Plugins)) await SaveAsync(startup with { Plugins = [.. entries] });
        if (failed) throw new IOException("Some plugins still use original files. See host.log.");
    }

    internal async Task RegisterAsync(string path, bool debug = false)
    {
        path = Path.GetFullPath(path);
        if (Guid.TryParseExact(Path.GetFileName(Path.GetDirectoryName(path)), "N", out var build) &&
            path.Equals(DesktopBuild.PathFor(build, path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)),
                StringComparison.OrdinalIgnoreCase))
        {
            if (debug) throw new InvalidOperationException("Desktop plugins require registration.");
            await RegisterDesktopAsync(path, build);
            return;
        }
        string? copy = !debug && StartWithWindows ? await CopyAsync(path) : null;
        string id;
        try { id = await EnableAsync(path, debug, copy: copy); }
        catch
        {
            if (copy != null) PluginCopy.Discard(copy);
            throw;
        }
        crashes.Remove(id);
        var entry = new Entry(id, path, debug, Name: modules[path].Registration.Metadata.Name, Copy: copy);
        if (startup.Plugins.Any(e => e.Id == id && e.Debug == debug && !e.Disabled && e.Copy == copy &&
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
            stop = entry.Build != null ? StopDesktopAsync(entry) : DeactivateAsync(entry.Path);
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
            foreach (var e in startup.Plugins.Where(e => e.Build != null))
            {
                var state = e.Disabled ? PluginState.Disabled :
                    await Request($"status:{e.Build:N}") == "running" ? PluginState.Enabled : PluginState.Failed;
                desktop.Add(new(e.Id, e.Name ?? e.Id, state));
            }
            result = [
                .. Engine.BuiltInPlugins.Select(p => new PluginStatus(p.Id, p.Metadata.Name,
                    IsEnabled(p) ? runtime.State(p.Id) : PluginState.Disabled)),
                .. desktop,
                .. startup.Plugins.Where(e => e.Build == null).Select(e => new PluginStatus(e.Id,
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
            if (entry.Build is Guid build)
            {
                await RegisterDesktopAsync(entry.Path, build);
                return;
            }
            if (State(entry) is PluginState.Disabled or PluginState.Failed)
            {
                await EnableAsync(entry.Path, entry.Debug, entry.Id, entry.Copy);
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

    private async Task StartDesktopAsync(Entry entry)
    {
        var build = entry.Build!.Value;
        var plugin = DesktopBuild.Read(build);
        if (plugin.Id != entry.Id) throw new InvalidDataException("Desktop plugin ID mismatch.");
        await Request($"start:{build:N}");
    }

    private Task StopDesktopAsync(Entry entry) => Request($"stop:{entry.Build:N}");

    private async Task RegisterDesktopAsync(string path, Guid build)
    {
        var plugin = DesktopBuild.Read(build);
        if (!path.Equals(DesktopBuild.PathFor(build, plugin.Executable), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid desktop plugin location.");
        var old = startup.Plugins.FirstOrDefault(e => e.Id == plugin.Id);
        if (old is { Build: null }) throw new InvalidOperationException("Duplicate plugin ID.");
        bool replace = old is { Disabled: false } && old.Build != build;
        if (replace) await StopDesktopAsync(old!);
        var entry = new Entry(plugin.Id, path, Name: plugin.Name, Build: build);
        try
        {
            await StartDesktopAsync(entry);
            await SaveAsync(startup with { Plugins = [.. startup.Plugins.Where(e => e != old), entry] });
        }
        catch
        {
            await StopDesktopAsync(entry);
            if (replace)
            {
                try { await StartDesktopAsync(old!); }
                catch (Exception e) { report(plugin.Id, e); }
            }
            throw;
        }
        Changed?.Invoke();
    }

    private async Task SaveAsync(Startup next)
    {
        await store.WriteAsync(Settings, next);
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
