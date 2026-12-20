using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using WindowsTaskbarFramework.Core;

internal sealed class Catalog(PluginRuntime runtime, Action<string, Exception> report)
{
    private const string Settings = "core.plugins";
    private sealed record Entry(string Id, string Path);
    private sealed record Startup(Entry[] Plugins, string[] Disabled);
    private readonly Dictionary<string, PluginRegistration> modules = new(StringComparer.OrdinalIgnoreCase);
    private Startup startup = new([], []);

    internal async Task ReadAsync()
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

    internal async Task RestoreAsync()
    {
        foreach (var entry in startup.Plugins)
        {
            try { await EnableAsync(entry.Path, entry.Id); }
            catch (Exception e) { report(entry.Id, e); }
        }
    }

    private async Task<string> EnableAsync(string path, string? expected = null)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an absolute local DLL path.");
        if (!modules.TryGetValue(path, out var registration))
        {
            if (!File.Exists(path)) throw new FileNotFoundException("Plugin not found.", path);
            var context = new PluginAssembly(path);
            try
            {
                var assembly = context.LoadFromAssemblyPath(path);
                var module = assembly.GetExportedTypes().Single(t => !t.IsAbstract && typeof(IPluginModule).IsAssignableFrom(t));
                registration = ((IPluginModule)Activator.CreateInstance(module)!).Register();
                ArgumentException.ThrowIfNullOrWhiteSpace(registration.Id);
                if (registration.Id.StartsWith("core.", StringComparison.OrdinalIgnoreCase) ||
                    modules.Values.Any(p => p.Id == registration.Id))
                    throw new InvalidOperationException($"Reserved or duplicate ID: {registration.Id}");
                modules.Add(path, registration);
            }
            catch { context.Unload(); throw; }
        }
        if (expected != null && registration.Id != expected)
            throw new InvalidOperationException($"Expected {expected}, found {registration.Id}.");
        try { await runtime.EnableAsync(registration); }
        catch
        {
            await runtime.DisableAsync(registration.Id);
            throw;
        }
        return registration.Id;
    }

    internal async Task RegisterAsync(string path)
    {
        path = Path.GetFullPath(path);
        var id = await EnableAsync(path);
        if (startup.Plugins.Any(e => e.Id == id && StringComparer.OrdinalIgnoreCase.Equals(e.Path, path))) return;
        var next = startup with { Plugins = [.. startup.Plugins.Where(e => e.Id != id), new(id, path)] };
        try { await SaveAsync(next); }
        catch { await runtime.DisableAsync(id); throw; }
    }

    internal async Task DisableAsync(string id)
    {
        if (Engine.BuiltInPlugins.Any(p => p.Id == id))
        {
            await SaveAsync(startup with { Disabled = startup.Disabled.Append(id).Distinct().ToArray() });
            await runtime.DisableAsync(id);
            return;
        }
        if (!startup.Plugins.Any(e => e.Id == id)) throw new KeyNotFoundException(id);
        await SaveAsync(startup with { Plugins = startup.Plugins.Where(e => e.Id != id).ToArray() });
        if (modules.Values.Any(p => p.Id == id)) await runtime.DisableAsync(id);
    }

    internal async Task EnableBuiltInAsync(string id)
    {
        var plugin = Engine.BuiltInPlugins.Single(p => p.Id == id);
        await runtime.EnableAsync(plugin);
        await SaveAsync(startup with { Disabled = startup.Disabled.Where(name => name != id).ToArray() });
    }

    private async Task SaveAsync(Startup next)
    {
        await LocalSettings.WriteAsync(Settings, next);
        startup = next;
    }

    // Plugins get independent dependency graphs, sharing the host's public contracts.
    private sealed class PluginAssembly(string path) : AssemblyLoadContext(isCollectible: true)
    {
        private readonly AssemblyDependencyResolver resolver = new(path);
        protected override Assembly? Load(AssemblyName name)
        {
            var contract = typeof(IPluginModule).Assembly;
            if (name.Name == contract.GetName().Name) return contract;
            return resolver.ResolveAssemblyToPath(name) is { } file ? LoadFromAssemblyPath(file) : null;
        }
        protected override nint LoadUnmanagedDll(string name) =>
            resolver.ResolveUnmanagedDllToPath(name) is { } file ? LoadUnmanagedDllFromPath(file) : 0;
    }
}
