namespace WindowsTweakingFramework.Hosting;

/// <summary>One shared catalog, with separate instances and desktops on each attached screen.</summary>
internal sealed class PluginRuntime(Action<string, Exception> report)
{
    private readonly Dictionary<ScreenThread, PluginManager> screens = [];
    private readonly Dictionary<string, PluginRegistration> catalog = Engine.BuiltInPlugins.ToDictionary(p => p.Id);
    private readonly HashSet<string> enabled = Engine.BuiltInPlugins.Where(p => p.EnabledByDefault).Select(p => p.Id).ToHashSet();
    internal event Action? Changed;

    internal PluginRegistration? Registration(string id)
    {
        lock (screens) return catalog.GetValueOrDefault(id);
    }

    // Installers must not retire the previous release until asynchronous
    // external plugin initialization has succeeded on every attached display.
    internal Task InitializedAsync(string id)
    {
        lock (screens)
            return Task.WhenAll(screens.Values.Select(manager => manager.Initialization(id)
                ?? throw new InvalidOperationException($"Plugin {id} failed to start.")));
    }

    internal PluginState State(string id)
    {
        lock (screens)
        {
            if (!enabled.Contains(id)) return PluginState.Failed;
            var state = PluginState.Enabled;
            foreach (var manager in screens.Values)
            {
                var ready = manager.Initialization(id);
                if (ready == null || ready.IsCanceled || ready.IsFaulted) return PluginState.Failed;
                if (!ready.IsCompletedSuccessfully) state = PluginState.Starting;
            }
            return state;
        }
    }

    public Task AttachAsync(ScreenThread screen) => screen.InvokeAsync(() =>
    {
        var manager = new PluginManager(screen, report, () => Changed?.Invoke());
        screen.ReportFailure = report;
        PluginRegistration[] startup;
        lock (screens)
        {
            screens.Add(screen, manager);
            screen.Stopping += () =>
            {
                lock (screens) screens.Remove(screen);
                Changed?.Invoke();
            };
            screen.Stopping += manager.Shutdown;
            foreach (var registration in catalog.Values) manager.Register(registration);
            startup = catalog.Values.Where(p => enabled.Contains(p.Id)).ToArray();
        }
        foreach (var plugin in startup)
        {
            try { manager.Load(plugin.Id); }
            catch (Exception e) { report(plugin.Id, e); }
        }
        Changed?.Invoke();
    });

    // The launcher serializes changes. Queue them under the same lock as hotplug snapshots,
    // but never wait for a screen while holding the lock.
    public Task EnableAsync(PluginRegistration registration)
    {
        lock (screens)
        {
            if (catalog.TryGetValue(registration.Id, out var existing) && !ReferenceEquals(existing, registration))
                throw new InvalidOperationException($"Plugin ID already registered: {registration.Id}");
            catalog[registration.Id] = registration;
            enabled.Add(registration.Id);
            return Task.WhenAll(screens.Select(pair => Apply(pair.Key, () =>
            {
                pair.Value.Register(registration);
                pair.Value.Load(registration.Id);
            })));
        }
    }

    public Task DisableAsync(string id)
    {
        lock (screens)
        {
            if (!catalog.ContainsKey(id)) throw new KeyNotFoundException(id);
            enabled.Remove(id);
            bool builtin = Engine.BuiltInPlugins.Any(p => p.Id == id);
            if (!builtin) catalog.Remove(id);
            return Task.WhenAll(screens.Select(pair => Apply(pair.Key, () =>
            {
                if (builtin) pair.Value.Unload(id);
                else pair.Value.Unregister(id);
            })));
        }
    }

    private static async Task Apply(ScreenThread screen, Action action)
    {
        bool started = false;
        try { await screen.InvokeAsync(() => { started = true; action(); }).ConfigureAwait(false); }
        catch (ObjectDisposedException) when (!started) { } // Display detached before delivery.
    }
}
