using System.Collections.Concurrent;
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Interface;
using WindowsTaskbarFramework.Core.Windows;

namespace WindowsTaskbarFramework.Core;

/// <summary>One lifetime per plugin instance on one screen. Keep local state in instance fields.</summary>
internal sealed partial class PluginContext
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly ScreenThread screen;

    internal PluginContext(ScreenThread screen, PluginRegistration registration, Plugin instance)
    {
        Instance = instance;
        this.screen = screen;
        Id = registration.Id;
        Shared = registration.Shared;
        PluginDirectory = registration.Directory ?? AppContext.BaseDirectory;
        IsDebug = registration.Debug;
        Stopping = lifetime.Token;
        screen.DesktopChanged += PublishDesktop;
        Renderer.ExplorerTaskbar.Changed += OnReplacementChanged;
    }

    public string Id { get; }
    public string PluginDirectory { get; }
    public bool IsDebug { get; }
    internal ScreenThread Screen => screen;
    internal Plugin Instance { get; }
    internal Action? Cleanup { get; set; }
    public MonitorContext Monitor => screen.Monitor;
    public IReadOnlyList<ApplicationWindow> Applications => screen.Applications;
    public nint ForegroundWindow => screen.ForegroundWindow;
    public event Action? DesktopChanged;
    public bool TaskbarReplaced => Renderer.ExplorerTaskbar.IsReplaced;
    public IReadOnlyList<LauncherEntry> GetStartMenuEntries(string id = IStartMenu.DefaultId) =>
        screen.GetStartMenuEntries(id);
    private void OnReplacementChanged() => _ = PostAsync(PublishDesktop);
    private void PublishDesktop()
    {
        try { DesktopChanged?.Invoke(); }
        catch (Exception e) when (screen.ReportFailure != null) { screen.ReportFailure(Id, e); }
    }

    public PluginData Shared { get; }
    public CancellationToken Stopping { get; }

    /// <summary>Join or create a screen-local menu. Entries are evaluated when it opens.</summary>
    public IStartMenu StartMenu(Func<IReadOnlyList<LauncherEntry>> entries,
        string id = IStartMenu.DefaultId, int order = 0)
    {
        Stopping.ThrowIfCancellationRequested();
        return screen.AddStartMenu(this, id, order, entries);
    }

    /// <summary>Take over presentation when a plugin opens this menu on this screen.</summary>
    public IStartMenu StandaloneMenu(string id, Action<IMenuHost> open, int order = 0)
    {
        Stopping.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(open);
        return screen.AddStartMenu(this, id, order, static () => [], open);
    }

    /// <summary>Compute off the screen thread, then apply the result to local signals.</summary>
    public async Task RunAsync<T>(Func<CancellationToken, Task<T>> compute, Action<T> apply)
    {
        T result;
        try { result = await Task.Run(() => compute(Stopping), Stopping).ConfigureAwait(false); }
        catch (Exception e) when (!Stopping.IsCancellationRequested && screen.ReportFailure != null)
        {
            screen.ReportFailure(Id, e);
            throw;
        }
        await PostAsync(() => apply(result)).ConfigureAwait(false);
    }

    /// <summary>Run synchronous work on this screen. Pending results are discarded after unload.</summary>
    public Task PostAsync(Action apply) => Stopping.IsCancellationRequested
        ? Task.FromCanceled(Stopping)
        : screen.InvokeAsync(() =>
        {
            Stopping.ThrowIfCancellationRequested();
            try { apply(); }
            catch (Exception e) when (screen.ReportFailure != null)
            {
                screen.ReportFailure(Id, e);
                throw;
            }
        });

    internal void Stop()
    {
        screen.DesktopChanged -= PublishDesktop;
        Renderer.ExplorerTaskbar.Changed -= OnReplacementChanged;
        DesktopChanged = null;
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

    public T Read<T>(T initial) where T : notnull =>
        values.TryGetValue(typeof(T), out var value) ? (T)value : initial;

    public T Update<T>(T initial, Func<T, T> update) where T : notnull =>
        (T)values.AddOrUpdate(typeof(T), _ => update(initial), (_, old) => update((T)old));
}
