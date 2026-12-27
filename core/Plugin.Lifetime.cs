using System.Collections.Concurrent;
using System.Text.Json;
using WindowsTweakingFramework.Windows;

namespace WindowsTweakingFramework;

/// <summary>One lifetime per plugin instance on one screen. Keep local state in instance fields.</summary>
public abstract partial class Plugin
{
    private readonly CancellationTokenSource lifetime = new();
    private ScreenThread screen = null!;

    internal void Attach(ScreenThread screen, PluginRegistration registration, Desktop desktop, IPluginManager manager)
    {
        this.screen = screen;
        Metadata = registration.Metadata;
        Plugins = manager;
        Desktop = desktop.Open(this);
        Bus = new(this);
        Shared = registration.Shared;
        PluginDirectory = registration.Directory ?? AppContext.BaseDirectory;
        IsDebug = registration.Debug;
        Stopping = lifetime.Token;
        Config = new PluginConfig(Id, Stopping);
        screen.DesktopChanged += PublishDesktop;
        Rendering.ExplorerTaskbar.Changed += OnReplacementChanged;
    }

    protected string PluginDirectory { get; private set; } = null!;
    protected bool IsDebug { get; private set; }
    internal ScreenThread Screen => screen;
    internal virtual Task Initialization => Task.CompletedTask;
    internal Action? Cleanup { get; set; }
    internal HashSet<Action> CurrentCleanup => WindowsTweakingFramework.Desktop.CurrentCleanup(Desktop);
    internal Desktop.CallbackScope CaptureScope() => new(Desktop);
    protected internal MonitorContext Monitor => screen.Monitor;
    protected IReadOnlyList<ApplicationWindow> Applications
    {
        get { ContributionRegistry.VerifyThread(this); return screen.Applications; }
    }
    protected nint ForegroundWindow
    {
        get { ContributionRegistry.VerifyThread(this); return screen.ForegroundWindow; }
    }
    private (Desktop.CallbackScope Scope, Action Handler, Action Remove)[] desktopHandlers = [];
    protected event Action? DesktopChanged
    {
        add
        {
            if (value == null) return;
            var scope = CaptureScope();
            void Remove()
            {
                desktopHandlers = desktopHandlers.Where(h => h.Remove != Remove).ToArray();
                scope.Cleanup.Remove(Remove);
            }
            desktopHandlers = [.. desktopHandlers, (scope, value, Remove)];
            scope.Cleanup.Add(Remove);
        }
        remove
        {
            ContributionRegistry.VerifyThread(this);
            for (int i = desktopHandlers.Length - 1; i >= 0; i--)
                if (desktopHandlers[i].Handler == value)
                {
                    desktopHandlers[i].Remove();
                    break;
                }
        }
    }
    protected bool TaskbarReplaced => Rendering.ExplorerTaskbar.IsReplaced;
    protected IReadOnlyList<LauncherEntry> GetStartMenuEntries(string id = IStartMenu.DefaultId) =>
        screen.GetStartMenuEntries(id);
    private void OnReplacementChanged() => _ = PostAsync(PublishDesktop);
    private void PublishDesktop()
    {
        try
        {
            foreach (var (scope, handler, _) in desktopHandlers)
            {
                if (scope.Closed || Stopping.IsCancellationRequested) continue;
                using var restore = scope.Enter();
                handler();
            }
        }
        catch (Exception e) when (screen.ReportFailure != null) { screen.ReportFailure(Id, e); }
    }

    protected PluginData Shared { get; private set; } = null!;
    protected PluginBus Bus { get; private set; } = null!;
    protected PluginConfig Config { get; private set; } = null!;
    protected internal CancellationToken Stopping { get; private set; }

    /// <summary>Join or create a screen-local menu. Entries are evaluated when it opens.</summary>
    protected IStartMenu StartMenu(Func<IReadOnlyList<LauncherEntry>> entries,
        string id = IStartMenu.DefaultId, int order = 0)
    {
        Stopping.ThrowIfCancellationRequested();
        return screen.AddStartMenu(this, id, order, entries);
    }

    /// <summary>Take over presentation when a plugin opens this menu on this screen.</summary>
    protected IStartMenu StandaloneMenu(string id, Action<IMenuHost> open, int order = 0)
    {
        Stopping.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(open);
        return screen.AddStartMenu(this, id, order, static () => [], open);
    }

    /// <summary>Compute off the screen thread, then apply the result to local signals.</summary>
    protected Task RunAsync<T>(Func<CancellationToken, Task<T>> compute, Action<T> apply) =>
        RunAsync(compute, apply, Stopping);

    internal async Task RunAsync<T>(Func<CancellationToken, Task<T>> compute, Action<T> apply, CancellationToken token)
    {
        T result;
        try { result = await Task.Run(() => compute(token), token).ConfigureAwait(false); }
        catch (Exception e) when (!token.IsCancellationRequested && screen.ReportFailure != null)
        {
            screen.ReportFailure(Id, e);
            throw;
        }
        token.ThrowIfCancellationRequested();
        await PostAsync(() => { if (!token.IsCancellationRequested) apply(result); }).ConfigureAwait(false);
    }

    /// <summary>Run synchronous work on this screen. Pending results are discarded after unload.</summary>
    protected Task PostAsync(Action apply)
    {
        if (Stopping.IsCancellationRequested) return Task.FromCanceled(Stopping);
        var scope = new Desktop.CallbackScope(Desktop, posting: true);
        return screen.InvokeAsync(() =>
        {
            Stopping.ThrowIfCancellationRequested();
            if (scope.Closed) throw new OperationCanceledException("The desktop attachment has ended.");
            using var restore = scope.Enter();
            try { apply(); }
            catch (Exception e) when (screen.ReportFailure != null)
            {
                screen.ReportFailure(Id, e);
                throw;
            }
        });
    }

    internal void Stop()
    {
        screen.DesktopChanged -= PublishDesktop;
        Rendering.ExplorerTaskbar.Changed -= OnReplacementChanged;
        desktopHandlers = [];
        try { lifetime.Cancel(); }
        finally
        {
            screen.Contributions.Remove(this);
            screen.RemoveStartMenus(this);
            lifetime.Dispose();
            Cleanup?.Invoke();
        }
    }
}

/// <summary>
/// Shared by instances of one registration. Use immutable snapshots, one per type.
/// Update callbacks must be pure: competing writes can cause retries.
/// </summary>
public sealed class PluginData
{
    private readonly ConcurrentDictionary<Type, object> values = new();

    internal async Task<JsonElement> UpdateJsonAsync(JsonElement initial, Func<JsonElement, Task<JsonElement>> update)
    {
        var key = typeof(JsonElement);
        while (true)
        {
            bool exists = values.TryGetValue(key, out var current);
            var next = await update(exists ? (JsonElement)current! : initial);
            if (exists ? values.TryUpdate(key, next, current!) : values.TryAdd(key, next)) return next;
        }
    }

    public T Read<T>(T initial) where T : notnull =>
        values.TryGetValue(typeof(T), out var value) ? (T)value : initial;

    public T Update<T>(T initial, Func<T, T> update) where T : notnull =>
        (T)values.AddOrUpdate(typeof(T), _ => update(initial), (_, old) => update((T)old));
}
