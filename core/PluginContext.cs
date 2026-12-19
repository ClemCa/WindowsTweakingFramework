using System.Collections.Concurrent;
using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core;

/// <summary>One lifetime per plugin instance on one screen. Keep local state in instance fields.</summary>
public sealed class PluginContext
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly ScreenThread screen;

    internal PluginContext(ScreenThread screen, PluginRegistration registration)
    {
        this.screen = screen;
        Id = registration.Id;
        Shared = registration.Shared;
        Stopping = lifetime.Token;
    }

    public string Id { get; }
    public MonitorContext Monitor => screen.Monitor;
    public PluginData Shared { get; }
    public CancellationToken Stopping { get; }

    /// <summary>Compute off the screen thread, then apply the result to local signals.</summary>
    public async Task RunAsync<T>(Func<CancellationToken, Task<T>> compute, Action<T> apply)
    {
        var result = await Task.Run(() => compute(Stopping), Stopping).ConfigureAwait(false);
        await PostAsync(() => apply(result)).ConfigureAwait(false);
    }

    /// <summary>Run synchronous work on this screen. Pending results are discarded after unload.</summary>
    public Task PostAsync(Action apply) => Stopping.IsCancellationRequested
        ? Task.FromCanceled(Stopping)
        : screen.InvokeAsync(() =>
        {
            Stopping.ThrowIfCancellationRequested();
            apply();
        });

    internal void Stop()
    {
        try { lifetime.Cancel(); }
        finally { lifetime.Dispose(); }
    }
}

/// <summary>
/// Shared by instances of one registration. Use immutable snapshots, one per type.
/// Update callbacks must be pure: competing writes can cause retries.
/// </summary>
public sealed class PluginData
{
    private readonly ConcurrentDictionary<Type, object> values = new();

    public T Read<T>(T initial) where T : notnull =>
        values.TryGetValue(typeof(T), out var value) ? (T)value : initial;

    public T Update<T>(T initial, Func<T, T> update) where T : notnull =>
        (T)values.AddOrUpdate(typeof(T), _ => update(initial), (_, old) => update((T)old));
}
