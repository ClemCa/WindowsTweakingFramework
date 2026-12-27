using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace WindowsTweakingFramework;

/// <summary>JSON preferences shared by all instances of this plugin. Keys are data, never paths.</summary>
public sealed class PluginConfig
{
    private const string Document = "plugin-config";
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private readonly LocalSettingsStore store;
    private readonly string id;
    private readonly CancellationToken stopping;
    internal Plugin Owner { get; init; } = null!;
    public MonitorPreferences PerMonitor => field ??= new(this);

    public sealed class MonitorPreferences
    {
        private readonly PluginConfig config;
        internal MonitorPreferences(PluginConfig config) => this.config = config;

        public Signal<T> Signal<T>(string key, T fallback) => Signal(key, fallback, null);
        public Signal<T> Signal<T>(string key, T fallback, Action<Exception?>? status)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(key);
            return config.Signal($"{key}/{config.Owner.Monitor.Id}", fallback, status);
        }
    }

    /// <summary>Restore asynchronously. An explicit assignment always wins, even before restore finishes.</summary>
    public Signal<T> Signal<T>(string key, T fallback) => Signal(key, fallback, null);
    public Signal<T> Signal<T>(string key, T fallback, Action<Exception?>? status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ContributionRegistry.VerifyThread(Owner);
        stopping.ThrowIfCancellationRequested();
        var scope = Owner.CaptureScope();
        var signal = new Signal<T>(fallback);
        Task writes = Task.CompletedTask;
        long revision = 0;
        signal.Edited = value => writes = Save(writes, value, ++revision);
        scope.Cleanup.Add(() => signal.Edited = null);
        _ = Restore();
        return signal;

        void Apply(long version, Action action)
        {
            if (scope.Closed || stopping.IsCancellationRequested || version != revision) return;
            using var restore = scope.Enter();
            try { action(); }
            catch (Exception e) when (Owner.Screen.ReportFailure != null) { Owner.Screen.ReportFailure(id, e); }
        }

        async Task Restore()
        {
            T saved;
            try { saved = await ReadAsync(key, fallback); }
            catch (Exception e) { Apply(0, () => status?.Invoke(e)); return; }
            Apply(0, () =>
            {
                signal.Restore(saved);
                if (revision == 0) status?.Invoke(null);
            });
        }

        async Task Save(Task previous, T value, long version)
        {
            await previous;
            Exception? error = null;
            try { await WriteAsync(key, value); }
            catch (Exception e) { error = e; }
            Apply(version, () => status?.Invoke(error));
        }
    }
    // Keep metadata for collectible plugin types out of the default serializer cache.
    private readonly JsonSerializerOptions options = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };

    internal PluginConfig(string id, CancellationToken stopping, LocalSettingsStore? store = null)
    {
        this.id = id;
        this.stopping = stopping;
        this.store = store ?? LocalSettings.Store;
    }

    public async Task<T> ReadAsync<T>(string key, T fallback, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        var data = await LoadAsync(linked.Token).ConfigureAwait(false);
        return data.TryGetValue(id, out var values) && values.TryGetValue(key, out var value)
            ? value.Deserialize<T>(options)! : fallback;
    }

    public Task WriteAsync<T>(string key, T value, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        stopping.ThrowIfCancellationRequested();
        token.ThrowIfCancellationRequested();
        return UpdateAsync(key, JsonSerializer.SerializeToElement(value, options), token);
    }

    public Task RemoveAsync(string key, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return UpdateAsync(key, null, token);
    }

    private async Task<Dictionary<string, Dictionary<string, JsonElement>>> LoadAsync(CancellationToken token)
    {
        var data = await store.ReadAsync<Dictionary<string, Dictionary<string, JsonElement>>>(Document, new(), token)
            .ConfigureAwait(false);
        if (data.Values.Any(values => values == null)) throw new JsonException("Invalid preference namespace.");
        return data;
    }

    private async Task UpdateAsync(string key, JsonElement? value, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, stopping);
        token = linked.Token;
        await Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // A second Windows session for this account can share the same profile.
            Directory.CreateDirectory(store.DirectoryPath);
            using var lease = await LockAsync(token).ConfigureAwait(false);
            var data = await LoadAsync(token).ConfigureAwait(false);
            if (!data.TryGetValue(id, out var values)) data[id] = values = new();
            if (value.HasValue) values[key] = value.Value;
            else if (!values.Remove(key)) return;
            if (values.Count == 0) data.Remove(id);
            await store.WriteAsync(Document, data, token).ConfigureAwait(false);
        }
        finally { Gate.Release(); }
    }

    private async Task<FileStream> LockAsync(CancellationToken token)
    {
        string path = Path.Combine(store.DirectoryPath, "plugin-config.lock");
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None); }
            catch (IOException e) when ((e.HResult & 0xffff) == 32 && attempt < 100)
            { await Task.Delay(20, token).ConfigureAwait(false); }
        }
    }
}
