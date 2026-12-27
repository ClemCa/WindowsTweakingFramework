using System.Collections.Concurrent;
using WindowsTweakingFramework.Rendering;
using WindowsTweakingFramework.Windows;

namespace WindowsTweakingFramework.Hosting;

/// <summary>
/// Serial executor for one screen's layout, input and drawing commands.
/// Queue synchronous callbacks; await them from outside the worker.
/// </summary>
internal sealed partial class ScreenThread : IAsyncDisposable
{
    internal readonly SettingsRegistry Settings = new();
    internal ThemeRegistry Themes => field ??= new();
    private readonly ConcurrentQueue<Action> queue = new();
    private readonly AutoResetEvent wake = new(false);
    internal readonly List<BarWindow> Windows = [];
    internal readonly Dictionary<Edge, AppBar> Reservations = [];
    internal readonly Dictionary<Edge, int> PinnedDepth = [];
    internal ExplorerEdge? Explorer;
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal ContributionRegistry Contributions { get; } = new();
    internal List<PluginBus.Entry> BusEntries { get; } = [];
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
    internal Rendering.StartMenuSurface StartSurface => field ??= new(this);
    public event Action? Stopping;
    internal Action<string, Exception>? ReportFailure { get; set; }
    internal IPluginManagement? PluginManagement { get; set; }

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

    // On resume Windows may report the same geometry even though shell state changed.
    internal void RefreshShell()
    {
        Explorer?.Rediscover();
        foreach (var window in Windows) window.SchedulePosition();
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

    private sealed class ScreenContext(ScreenThread screen) : SynchronizationContext
    {
        public override SynchronizationContext CreateCopy() => this;
        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (screen.Monitor.Gate)
            {
                if (!screen.closing)
                {
                    screen.Enqueue(() => d(state));
                    return;
                }
            }
            // Let pending tasks finish cancellation and finally blocks after screen shutdown.
            base.Post(d, state);
        }

        public override void Send(SendOrPostCallback d, object? state)
        {
            if (screen.CheckAccess()) d(state);
            else throw new NotSupportedException("Use asynchronous screen dispatch.");
        }
    }

    private void Run()
    {
        SynchronizationContext.SetSynchronizationContext(new ScreenContext(this));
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
