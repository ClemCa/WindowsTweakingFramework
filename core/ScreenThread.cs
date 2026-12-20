using System.Collections.Concurrent;
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Interface;
using WindowsTaskbarFramework.Core.Renderer;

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
    internal readonly HashSet<Edge> Revealed = [];
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, (IPlugin Plugin, PluginContext Context)> plugins = [];
    private readonly Thread thread;
    private volatile bool closing;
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
        Func<PluginContext, IDesktop> desktop, IPluginManager manager) => InvokeAsync(() =>
    {
        if (plugins.ContainsKey(registration.Id)) return false;
        var context = new PluginContext(this, registration);
        IPlugin? plugin = null;
        try
        {
            plugin = registration.Create(desktop(context), manager);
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
    });

    public Task<bool> UnloadAsync(string id) => InvokeAsync(() => Unload(id));

    private bool Unload(string id)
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
                catch (Exception e) { errors.Add(e); }
            }
            if (closing && queue.IsEmpty) break;
            if (!queue.IsEmpty) continue;
            if (windows) NativeWindow.Wait(wake);
            else wake.WaitOne();
        }
        foreach (var window in Windows.ToArray())
        {
            try { window.Dispose(); }
            catch (Exception e) { errors.Add(e); }
        }
        foreach (var id in plugins.Keys.Reverse().ToArray())
        {
            try { Unload(id); }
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
            wake.Set();
        }
        return new(stopped.Task);
    }
}
