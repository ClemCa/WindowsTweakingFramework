using WindowsTweakingFramework.Windows;
using WindowsTweakingFramework.Rendering;
using System.Runtime.InteropServices;

namespace WindowsTweakingFramework.Hosting;

/// <summary>One desktop observer per interactive Windows session. Never hides Explorer.</summary>
internal sealed class WindowsHost : IAsyncDisposable
{
    private readonly Func<ScreenThread, Task> initialize;
    private readonly AutoResetEvent wake = new(false);
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, ScreenThread> workers = [];
    private readonly NativeWindow.Procedure procedure;
    private readonly DesktopNative.WinEvent observer;
    private readonly List<nint> hooks = [];
    private Dictionary<nint, DisplayInfo> displays = [];
    private IReadOnlyList<ApplicationWindow> applications = [];
    private Dictionary<nint, int> applicationIndices = [];
    private int applicationScans;
    private readonly HashSet<nint> changedTitles = [];
    private volatile IReadOnlyList<ScreenThread> screens = [];
    private nint foreground, pointer;
    private volatile bool stopping;
    private bool closed;
    private bool topology = true, desktop = true, cursor = true, geometry, resumed;
    private bool Pending => topology || desktop || cursor || geometry || changedTitles.Count != 0;

    private WindowsHost(Func<ScreenThread, Task> initialize)
    {
        this.initialize = initialize;
        procedure = Message;
        observer = Observe;
    }

    public IReadOnlyList<ScreenThread> Screens => screens;
    internal int ApplicationScans => Volatile.Read(ref applicationScans);
    public Task Completion => finished.Task;

    /// <summary>Called once per attached display. Use screen.InvokeAsync or PluginRuntime.AttachAsync for screen-owned work.</summary>
    public static async Task<WindowsHost> StartAsync(Func<ScreenThread, Task> initialize,
        CancellationToken stopping = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        ArgumentNullException.ThrowIfNull(initialize);
        stopping.ThrowIfCancellationRequested();
        var host = new WindowsHost(initialize);
        new Thread(() => host.Run(stopping)) { IsBackground = true, Name = "Taskbar: desktop" }.Start();
        await host.ready.Task.ConfigureAwait(false);
        return host;
    }

    public void Stop()
    {
        lock (wake)
        {
            if (stopping) return;
            stopping = true;
            wake.Set();
        }
    }

    public ValueTask DisposeAsync()
    {
        Stop();
        return new(Completion);
    }

    private void Run(CancellationToken token)
    {
        List<Exception> errors = [];
        nint window = 0;
        Mutex? session = null;
        bool owner = false;
        try
        {
            session = new Mutex(false, @"Local\WindowsTweakingFramework.Desktop");
            try { owner = session.WaitOne(0); }
            catch (AbandonedMutexException) { owner = true; }
            if (!owner) throw new InvalidOperationException("A WindowsHost already owns this session.");
            using var registration = token.Register(Stop);
            NativeWindow.EnablePerMonitorDpi();
            window = NativeWindow.Create(0, 0, procedure);
            Hook(3, 3); // EVENT_SYSTEM_FOREGROUND
            Hook(0x16, 0x17); // minimize start/end
            Hook(0x8000, 0x8003); // create, destroy, show, hide
            Hook(0x800B, 0x800C); // location and name
            Hook(0x8017, 0x8018); // cloak/uncloak
            while (!stopping)
            {
                NativeWindow.Pump();
                if (stopping) break;
                if (Pending) Refresh();
                if (!stopping) ready.TrySetResult();
                if (!stopping && !Pending) NativeWindow.Wait(wake);
            }
        }
        catch (Exception error) { errors.Add(error); }
        finally
        {
            Stop();
            foreach (var hook in hooks) DesktopNative.UnhookWinEvent(hook);
            if (window != 0) NativeWindow.DestroyWindow(window);
            screens = [];
            foreach (var worker in workers.Values)
            {
                try { Retire(worker); }
                catch (Exception error) { errors.Add(error); }
            }
            if (owner)
            {
                try { Engine.Instance.SetMonitorRoles(new(null, null, null)); }
                catch (Exception error) { errors.Add(error); }
                session!.ReleaseMutex();
            }
            session?.Dispose();
            lock (wake)
            {
                closed = true;
                wake.Dispose();
            }
            if (errors.Count == 0)
            {
                finished.SetResult();
                ready.TrySetCanceled(token);
            }
            else
            {
                if (ready.TrySetException(errors)) finished.SetResult();
                else finished.SetException(errors);
            }
        }
    }

    // Keep servicing broadcasts while a worker creates HWNDs or negotiates with Explorer.
    private void Await(Task task)
    {
        if (!task.IsCompleted)
        {
            task.ConfigureAwait(false).GetAwaiter().OnCompleted(() =>
            {
                lock (wake)
                    if (!closed) wake.Set();
            });
            while (!task.IsCompleted)
            {
                NativeWindow.Pump();
                if (!task.IsCompleted) NativeWindow.Wait(wake);
            }
        }
        task.GetAwaiter().GetResult();
    }

    private void Retire(ScreenThread worker)
    {
        try { Await(worker.DisposeAsync().AsTask()); }
        finally { Engine.Instance.ForgetScreen(worker.Monitor); }
    }

    private void Refresh()
    {
        bool changed = topology, scan = desktop || changed, moved = geometry, refreshShell = resumed;
        topology = desktop = cursor = geometry = resumed = false;
        if (changed) displays = DesktopNative.Displays();
        var engine = Engine.Instance;
        var active = DesktopNative.GetForegroundWindow();
        pointer = DesktopNative.PointerMonitor();
        var main = displays.Values.FirstOrDefault(d => d.Primary);
        var focused = displays.GetValueOrDefault(DesktopNative.MonitorFromWindow(active, 0));
        var perceived = displays.GetValueOrDefault(pointer);
        var roles = engine.MonitorRoles;
        if (roles.Main != main?.Id || roles.Active != focused?.Id || roles.Perceived != perceived?.Id)
            engine.SetMonitorRoles(new(main?.Id, focused?.Id, perceived?.Id));
        if (!scan && !moved && active == foreground && changedTitles.Count == 0) return;
        var previousApplications = applications;
        if (!scan && active == foreground) scan = !UpdateTitles();
        changedTitles.Clear();
        if (!scan && !moved && active == foreground && previousApplications == applications) return;
        if (scan || active != foreground)
        {
            var next = DesktopNative.Applications(displays);
            Interlocked.Increment(ref applicationScans);
            if (!applications.SequenceEqual(next))
            {
                applications = next;
                applicationIndices = new(next.Count);
                for (int i = 0; i < next.Count; i++) applicationIndices.Add(next[i].Handle, i);
            }
        }
        foreground = active;
        if (!changed)
        {
            foreach (var display in displays.Values)
                workers[display.Id].PublishDesktop(display, DesktopNative.Fullscreen(active, display), applications, active);
            return;
        }
        foreach (var id in DetachedScreens(workers.Keys, displays.Values))
        {
            workers.Remove(id, out var worker);
            Retire(worker!);
        }
        foreach (var display in displays.Values)
        {
            if (stopping) return;
            bool full = DesktopNative.Fullscreen(active, display);
            if (workers.TryGetValue(display.Id, out var worker))
            {
                worker.PublishDesktop(display, full, applications, active);
                if (refreshShell) worker.PostWindowAction(worker.RefreshShell);
                continue;
            }
            engine.SetScreen(display.Id, display.Width / display.Scale, display.Height / display.Scale, display.Scale);
            worker = engine.StartScreenThread(display.Id);
            workers.Add(display.Id, worker);
            Await(worker.InvokeAsync(() => worker.UpdateDesktop(display, full, applications, active)));
            Await(initialize(worker));
        }
        screens = Array.AsReadOnly(workers.Values.ToArray());
    }

    private bool UpdateTitles()
    {
        ApplicationWindow[]? updated = null;
        foreach (var hwnd in changedTitles)
        {
            int index = applicationIndices[hwnd];
            var application = applications[index];
            if (DesktopNative.ApplicationTitle(hwnd) is not { } title) return false;
            if (title == application.Title) continue;
            updated ??= applications.ToArray();
            updated[index] = application with { Title = title };
        }
        if (updated != null) applications = Array.AsReadOnly(updated);
        return true;
    }

    internal static string[] DetachedScreens(IEnumerable<string> active, IEnumerable<DisplayInfo> attached) =>
        active.Except(attached.Select(d => d.Id), StringComparer.Ordinal).ToArray();

    internal static bool IsResume(nuint notification) => notification is 6 or 7 or 18;

    private void Hook(uint first, uint last)
    {
        var hook = DesktopNative.SetWinEventHook(first, last, 0, observer, 0, 0, 0);
        if (hook == 0) throw new InvalidOperationException($"Could not observe Windows event {first:X}.");
        hooks.Add(hook);
    }

    private void Observe(nint hook, uint type, nint hwnd, int obj, int child, uint thread, uint time)
    {
        if (obj == -9) // OBJID_CURSOR
        {
            if (DesktopNative.PointerMonitor() != pointer) cursor = true;
            return;
        }
        if (type >= 0x8000 && (obj != 0 || child != 0 || hwnd == 0)) return;
        if (type == 3)
        {
            geometry = true;
            return;
        }
        if (type == 0x800B && hwnd == foreground) geometry = true;
        if (desktop) return;
        if (!applicationIndices.TryGetValue(hwnd, out int index))
        {
            // Destroy/hide/cloak cannot remove a window we weren't tracking.
            if (type is not (0x8001 or 0x8003 or 0x800B or 0x8017) && DesktopNative.MayAddApplication(hwnd)) desktop = true;
            return;
        }
        if (type == 0x800B)
        {
            var monitor = DesktopNative.MonitorFromWindow(hwnd, 2);
            if (applications[index].MonitorId != displays.GetValueOrDefault(monitor)?.Id) desktop = true;
            return;
        }
        if (type == 0x800C) changedTitles.Add(hwnd);
        else desktop = true;
    }

    private nint Message(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data)
    {
        switch (message)
        {
            case 0x007E: // WM_DISPLAYCHANGE
            case 0x02E0: // WM_DPICHANGED
            case 0x001A: // WM_SETTINGCHANGE
                topology = true;
                break;
            case 0x0218 when IsResume(w): // WM_POWERBROADCAST
                topology = desktop = resumed = true;
                break;
            case 0x0010: // WM_CLOSE
            case 0x0016 when w != 0: // WM_ENDSESSION
                Stop();
                return 0;
        }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }
}
