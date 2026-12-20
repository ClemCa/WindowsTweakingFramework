using System.Collections.Concurrent;
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Interface;
using WindowsTaskbarFramework.Core.Renderer;
using WindowsTaskbarFramework.Core.Windows;

namespace WindowsTaskbarFramework.Core;

/// <summary>
/// Serial owner of one screen's plugin instances, layout, input and drawing commands.
/// Queue synchronous callbacks; await them from outside the worker.
/// </summary>
public sealed partial class ScreenThread : IAsyncDisposable
{
    private readonly ConcurrentQueue<Action> queue = new();
    private readonly AutoResetEvent wake = new(false);
    internal readonly List<BarWindow> Windows = [];
    internal readonly Dictionary<Edge, AppBar> Reservations = [];
    internal readonly Dictionary<Edge, int> PinnedDepth = [];
    internal ExplorerEdge? Explorer;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, (IPlugin Plugin, PluginContext Context)> plugins = [];
    private readonly Thread thread;
    private volatile bool closing;
    private nint menuOwner;
    private MonitorRoles? finalRoles;

    internal ScreenThread(MonitorContext monitor)
    {
        Monitor = monitor;
        thread = new Thread(Run) { IsBackground = true, Name = $"Taskbar: {monitor.Id}" };
        lock (monitor.Gate)
        {
            if (monitor.Worker != null)
                throw new InvalidOperationException("This monitor already has a worker.");
            thread.Start();
            monitor.Worker = this;
        }
    }

    public MonitorContext Monitor { get; }
    public DisplayInfo? Display { get; private set; }
    public bool IsFullscreen { get; private set; }
    public IReadOnlyList<ApplicationWindow> Applications { get; private set; } = [];
    public nint ForegroundWindow { get; private set; }
    public event Action? DesktopChanged;
    public event Action? Stopping;
    internal Action<string, Exception>? ReportFailure { get; set; }

    private sealed record Snapshot(DisplayInfo Display, bool Fullscreen,
        IReadOnlyList<ApplicationWindow> Applications, nint Foreground);
    private Snapshot? published, pendingDesktop;

    // Keep only the newest snapshot while a screen is busy (for example in a modal menu).
    internal void PublishDesktop(DisplayInfo display, bool fullscreen,
        IReadOnlyList<ApplicationWindow> applications, nint foreground)
    {
        lock (Monitor.Gate)
        {
            if (closing || (published is { } last && last.Display == display && last.Fullscreen == fullscreen &&
                last.Applications == applications && last.Foreground == foreground)) return;
            bool queued = pendingDesktop != null;
            pendingDesktop = published = new(display, fullscreen, applications, foreground);
            if (!queued) Enqueue(ApplyDesktop);
        }
    }

    private void ApplyDesktop()
    {
        Snapshot next;
        lock (Monitor.Gate)
        {
            next = pendingDesktop!;
            pendingDesktop = null;
        }
        UpdateDesktop(next.Display, next.Fullscreen, next.Applications, next.Foreground);
    }

    internal void UpdateDesktop(DisplayInfo display, bool fullscreen,
        IReadOnlyList<ApplicationWindow> applications, nint foreground)
    {
        if (Display == display && IsFullscreen == fullscreen &&
            Applications == applications && ForegroundWindow == foreground) return;
        if (Display != display || IsFullscreen != fullscreen)
        {
            Display = display;
            IsFullscreen = fullscreen;
            Engine.Instance.SetScreen(display.Id, display.Width / display.Scale, display.Height / display.Scale, display.Scale);
            foreach (var window in Windows) window.SchedulePosition();
        }
        Applications = applications;
        ForegroundWindow = foreground;
        DesktopChanged?.Invoke();
    }
    public bool CheckAccess() => Thread.CurrentThread == thread;
    public event Action? MonitorRolesChanged;

    public Task InvokeAsync(Action action) => InvokeAsync(() => { action(); return true; });

    public Task<T> InvokeAsync<T>(Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (Monitor.Gate)
        {
            if (closing) return Task.FromException<T>(new ObjectDisposedException(nameof(ScreenThread)));
            Enqueue(() =>
            {
                try { result.SetResult(action()); }
                catch (OperationCanceledException e) { result.SetCanceled(e.CancellationToken); }
                catch (Exception e) { result.SetException(e); }
            });
        }
        return result.Task;
    }

    internal void PostRoles(MonitorRoles roles)
    {
        // Called under Monitor.Gate. Preserve the latest snapshot during shutdown.
        if (closing)
        {
            finalRoles = roles;
            return;
        }
        Enqueue(() =>
        {
            Monitor.Apply(roles);
            MonitorRolesChanged?.Invoke();
        });
    }

    /// <summary>Supply a screen-local desktop and manager. The factory runs on the worker.</summary>
    public Task<bool> LoadAsync(PluginRegistration registration,
        Func<PluginContext, IDesktop> desktop, IPluginManager manager) =>
        InvokeAsync(() => Load(registration, desktop, manager));

    internal bool Load(PluginRegistration registration, Func<PluginContext, IDesktop> desktop, IPluginManager manager)
    {
        if (plugins.ContainsKey(registration.Id)) return false;
        var context = new PluginContext(this, registration);
        IPlugin? plugin = null;
        try
        {
            plugin = registration.Create(desktop(context), manager);
            context.Instance = plugin;
            if (plugin.Id != registration.Id)
                throw new InvalidOperationException($"Factory returned the wrong plugin for {registration.Id}.");
            plugin.Initialize(context);
            plugins.Add(registration.Id, (plugin, context));
            return true;
        }
        catch
        {
            try { context.Stop(); }
            finally { plugin?.Dispose(); }
            throw;
        }
    }

    public Task<bool> UnloadAsync(string id) => InvokeAsync(() => Unload(id));

    internal bool Unload(string id)
    {
        if (!plugins.Remove(id, out var item)) return false;
        try { item.Context.Stop(); }
        finally { item.Plugin.Dispose(); }
        return true;
    }

    internal void PostWindowAction(Action action)
    {
        lock (Monitor.Gate)
            if (!closing) Enqueue(action);
    }

    internal void OpenMenu(nint owner, Action open)
    {
        lock (Monitor.Gate)
        {
            if (closing || menuOwner != 0) return;
            menuOwner = owner;
        }
        try { open(); }
        finally { lock (Monitor.Gate) menuOwner = 0; }
    }

    private void Enqueue(Action action)
    {
        queue.Enqueue(action);
        wake.Set();
    }

    private void Run()
    {
        List<Exception> errors = [];
        bool windows = OperatingSystem.IsWindows();
        if (windows) NativeWindow.EnablePerMonitorDpi();
        while (true)
        {
            // Bound both sides so continuous input or queued plugin work cannot starve the other.
            if (windows) NativeWindow.Pump();
            for (int i = 0; i < 64 && queue.TryDequeue(out var action); i++)
            {
                try { action(); }
                catch (Exception e)
                {
                    if (ReportFailure != null) ReportFailure(Monitor.Id, e);
                    else errors.Add(e);
                }
            }
            if (closing && queue.IsEmpty) break;
            if (!queue.IsEmpty) continue;
            if (windows) NativeWindow.Wait(wake);
            else wake.WaitOne();
        }
        if (Stopping is { } stopping)
            foreach (Action cleanup in stopping.GetInvocationList())
            {
                try { cleanup(); }
                catch (Exception e) { errors.Add(e); }
            }
        foreach (var id in plugins.Keys.Reverse().ToArray())
        {
            try { Unload(id); }
            catch (Exception e)
            {
                if (ReportFailure != null) ReportFailure(id, e);
                else errors.Add(e);
            }
        }
        foreach (var window in Windows.ToArray())
        {
            try { window.Dispose(); }
            catch (Exception e) { errors.Add(e); }
        }
        lock (Monitor.Gate) wake.Dispose();
        while (true)
        {
            MonitorRoles next;
            lock (Monitor.Gate)
            {
                if (finalRoles == null)
                {
                    Monitor.Worker = null;
                    break;
                }
                next = finalRoles;
                finalRoles = null;
            }
            try { Monitor.Apply(next); }
            catch (Exception e) { errors.Add(e); }
        }
        if (errors.Count == 0) stopped.SetResult();
        else stopped.SetException(errors);
    }

    public ValueTask DisposeAsync()
    {
        lock (Monitor.Gate)
        {
            if (closing) return new(stopped.Task);
            closing = true;
            if (menuOwner != 0) NativeWindow.CancelMenu(menuOwner);
            wake.Set();
        }
        return new(stopped.Task);
    }
}
