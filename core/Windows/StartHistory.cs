using System.Text.Json;

namespace WindowsTweakingFramework.Windows;

// Keep a floor for each pin. Windows may report the same launch on a later refresh.
internal sealed class StartHistory(LocalSettingsStore store)
{
    private const string Key = "start-history";
    private readonly Lock gate = new();
    private readonly Dictionary<string, Entry> history = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> pinned = new(StringComparer.OrdinalIgnoreCase);
    private Task? load;
    internal Task Saved { get; private set; } = Task.CompletedTask;
    private readonly record struct Entry(uint PinCount, long Time);

    internal async Task<IReadOnlyList<StartUsage>> MergeAsync(IReadOnlyList<StartUsage> usage)
    {
        Task ready;
        lock (gate) ready = load ??= LoadAsync();
        await ready.ConfigureAwait(false);
        lock (gate)
        {
            pinned.Clear();
            List<StartUsage> merged = [];
            foreach (var item in usage)
            {
                string path = item.Link.Path;
                if (!pinned.Add(path)) continue;
                var previous = history.GetValueOrDefault(path);
                // Older saved Count values included app-wide activity. A local timestamp
                // still proves at least one successful launch of this exact pin.
                uint floor = previous.Time > 0 ? Math.Max(1u, previous.PinCount) : previous.PinCount;
                var current = new Entry(Math.Max(floor, item.Launches), previous.Time);
                history[path] = current;
                merged.Add(new(item.Link, current.PinCount, Math.Max(previous.Time, item.LastLaunchFileTime)));
            }
            return merged;
        }
    }

    internal bool Record(string path)
    {
        lock (gate)
        {
            if (!pinned.Contains(path)) return false;
            uint count = history[path].PinCount;
            history[path] = new(count == uint.MaxValue ? count : count + 1, DateTime.UtcNow.ToFileTimeUtc());
            var snapshot = history.Where(p => p.Value.Time > 0 && pinned.Contains(p.Key)).ToDictionary();
            Saved = SaveAsync(Saved, snapshot);
            return true;
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            var saved = await store.ReadAsync<Dictionary<string, Entry>>(Key, []).ConfigureAwait(false);
            lock (gate) foreach (var pair in saved) history[pair.Key] = pair.Value;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private async Task SaveAsync(Task previous, Dictionary<string, Entry> snapshot)
    {
        await previous.ConfigureAwait(false);
        try { await store.WriteAsync(Key, snapshot).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
