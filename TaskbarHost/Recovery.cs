using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework;

internal sealed class CrashWindow
{
    internal const int Limit = 5;
    private readonly Queue<long> failures = [];

    internal int Record() => Record(Environment.TickCount64);

    internal int Record(long now)
    {
        while (failures.TryPeek(out long oldest) && now - oldest >= 60_000) failures.Dequeue();
        failures.Enqueue(now);
        return failures.Count;
    }
}

internal sealed partial class Catalog
{
    private readonly Dictionary<string, CrashWindow> crashes = [];
    private readonly HashSet<PluginRegistration> pending = [];

    // Screen callbacks must return before we can unload their owner. Never block a screen here.
    private void Background(string id, Func<Task> action) => _ = Task.Run(async () =>
    {
        try { await SerializeAsync(action); }
        catch (Exception e) { report(id, e); }
    });

    private void Failed(string id, Exception error)
    {
        var failed = runtime.Registration(id);
        report(id, error);
        if (failed == null) return;
        var thread = Thread.CurrentThread.Name ?? $"thread {Environment.CurrentManagedThreadId}";
        lock (pending)
            if (!pending.Add(failed)) return;
        Background(id, async () =>
        {
            bool released = false;
            try
            {
                var builtin = Engine.BuiltInPlugins.FirstOrDefault(p => p.Id == id && IsEnabled(p));
                var module = modules.Values.FirstOrDefault(m => m.Expiry == null && m.Registration.Id == id);
                var registration = module?.Registration ?? builtin;
                // A failed update can have rolled back while this callback was
                // waiting for the installer. Never restart its replacement.
                if (!ReferenceEquals(registration, failed)) return;
                if (registration.Debug)
                    Program.Log(id, $"Debug: {registration.Directory}, {thread}, method {error.TargetSite}, HRESULT 0x{error.HResult:X8}");

                if (!crashes.TryGetValue(id, out var window)) crashes[id] = window = new();
                if (window.Record() >= CrashWindow.Limit)
                {
                    await DisableAsync(id);
                    Program.Log(id, "Disabled after 5 failures within 60 seconds.");
                    return;
                }

                Program.Log(id, "Restarting plugin.");
                try { await runtime.DisableAsync(id); }
                catch (Exception e) { report(id, e); }
                lock (pending) pending.Remove(failed);
                released = true;
                try { await runtime.EnableAsync(registration); }
                catch (Exception e) { Failed(id, e); }
            }
            finally { if (!released) lock (pending) pending.Remove(failed); }
        });
    }
}
