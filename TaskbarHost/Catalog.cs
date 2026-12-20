using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using WindowsTaskbarFramework.Core;
using WindowsTaskbarFramework.Core.Windows;

internal sealed partial class Catalog : IAsyncDisposable
{
    private readonly PluginRuntime runtime;
    private readonly Action<string, Exception> report;
    private readonly SemaphoreSlim gate = new(1, 1);
    private bool stopped;

    internal Catalog(Action<string, Exception> report)
    {
        this.report = report;
        runtime = new PluginRuntime(Failed);
    }

    internal async Task<WindowsHost> StartAsync()
    {
        await gate.WaitAsync();
        try
        {
            await ReadAsync();
            var host = await WindowsHost.StartAsync(runtime.AttachAsync);
            await RestoreAsync();
            return host;
        }
        finally { gate.Release(); }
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
    private sealed record Entry(string Id, string Path, bool Debug = false);
    private sealed record Startup(Entry[] Plugins, string[] Disabled);
    private sealed class Module(PluginAssembly context, PluginRegistration registration)
    {
        internal PluginAssembly Context => context;
        internal PluginRegistration Registration => registration;
        internal Timer? Expiry;
        internal BuildWatch? Watch;
    }
    private readonly Dictionary<string, Module> modules = new(StringComparer.OrdinalIgnoreCase);
    private Startup startup = new([], []);

    private async Task ReadAsync()
    {
        try
        {
            var state = await LocalSettings.ReadAsync(Settings, startup);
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
            if (startup.Disabled.Contains(builtin.Id)) await runtime.DisableAsync(builtin.Id);
    }

    private async Task RestoreAsync()
    {
        foreach (var entry in startup.Plugins)
        {
            try
            {
                if (modules.ContainsKey(entry.Path)) throw new InvalidDataException("Duplicate startup path.");
                var module = Prepare(entry.Path, entry.Debug, entry.Id);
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

    private Module Prepare(string path, bool debug, string? expected)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an absolute local DLL path.");
        if (!File.Exists(path)) throw new FileNotFoundException("Plugin not found.", path);
        var context = new PluginAssembly(path, debug);
        try
        {
            var assembly = context.ReadAssembly(path);
            var registration = Discover(assembly);
            registration.Directory = Path.GetDirectoryName(path);
            registration.Debug = debug;
            if (expected != null && registration.Id != expected)
                throw new InvalidOperationException($"Expected {expected}, found {registration.Id}.");
            if (registration.Id.StartsWith("core.", StringComparison.OrdinalIgnoreCase) ||
                modules.Any(p => !modules.Comparer.Equals(p.Key, path) && p.Value.Registration.Id == registration.Id))
                throw new InvalidOperationException($"Reserved or duplicate ID: {registration.Id}");
            var prepared = new Module(context, registration);
            if (debug) prepared.Watch = new BuildWatch(path, () => Reload(path, prepared));
            return prepared;
        }
        catch { context.Unload(); throw; }
    }

    private async Task<string> EnableAsync(string path, bool debug, string? expected = null)
    {
        modules.TryGetValue(path, out var old);
        if (old != null && expected != null && old.Registration.Id != expected)
            throw new InvalidOperationException($"Expected {expected}, found {old.Registration.Id}.");
        if (old != null && !debug && !old.Registration.Debug)
        {
            old.Expiry?.Dispose();
            old.Expiry = null;
            try { await runtime.EnableAsync(old.Registration); }
            catch { await DeactivateAsync(path); throw; }
            return old.Registration.Id;
        }

        // Validate the new build before touching the running one.
        var next = Prepare(path, debug, old?.Registration.Id ?? expected);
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
            next.Context.Unload();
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
        old?.Context.Unload();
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
                module.Context.Unload();
            }
            return Task.CompletedTask;
        }), null, TimeSpan.FromMinutes(5), Timeout.InfiniteTimeSpan);
        module.Expiry = timer;
    }

    internal async Task RegisterAsync(string path, bool debug = false)
    {
        path = Path.GetFullPath(path);
        var id = await EnableAsync(path, debug);
        crashes.Remove(id);
        if (startup.Plugins.Any(e => e.Id == id && e.Debug == debug && modules.Comparer.Equals(e.Path, path))) return;
        var next = startup with { Plugins = [.. startup.Plugins.Where(e => e.Id != id), new(id, path, debug)] };
        try { await SaveAsync(next); }
        catch { await DeactivateAsync(path); throw; }
    }

    internal async Task DisableAsync(string id)
    {
        if (Engine.BuiltInPlugins.Any(p => p.Id == id))
        {
            await SaveAsync(startup with { Disabled = startup.Disabled.Append(id).Distinct().ToArray() });
            await runtime.DisableAsync(id);
            return;
        }
        var entry = startup.Plugins.FirstOrDefault(e => e.Id == id) ?? throw new KeyNotFoundException(id);
        await SaveAsync(startup with { Plugins = startup.Plugins.Where(e => e.Id != id).ToArray() });
        await DeactivateAsync(entry.Path);
    }

    internal async Task EnableBuiltInAsync(string id)
    {
        var plugin = Engine.BuiltInPlugins.Single(p => p.Id == id);
        await runtime.EnableAsync(plugin);
        crashes.Remove(id);
        await SaveAsync(startup with { Disabled = startup.Disabled.Where(name => name != id).ToArray() });
    }

    private async Task SaveAsync(Startup next)
    {
        await LocalSettings.WriteAsync(Settings, next);
        startup = next;
    }

    // Plugins get independent dependency graphs, sharing the host's public contracts.
    private sealed class PluginAssembly(string path, bool debug) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(path);
        internal Assembly ReadAssembly(string file)
        {
            if (!debug) return LoadFromAssemblyPath(file);
            using var dll = File.OpenRead(file);
            var symbols = Path.ChangeExtension(file, ".pdb");
            using var pdb = File.Exists(symbols) ? File.OpenRead(symbols) : null;
            return LoadFromStream(dll, pdb);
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
