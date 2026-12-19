using System.Collections.Concurrent;
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Interface;

namespace WindowsTaskbarFramework.Core;

/// <summary>
/// Serial owner of one screen's plugin instances, layout, input and drawing commands.
/// Queue synchronous callbacks; await them from outside the worker. Native presentation
/// and the window message pump remain with the host.
/// </summary>
public sealed class ScreenThread : IAsyncDisposable
{
    private readonly BlockingCollection<Action> queue = new();
    private readonly TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Dictionary<string, (IPlugin Plugin, PluginContext Context)> plugins = [];
    private readonly Thread thread;
    private bool closing;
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
            queue.Add(() =>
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
        queue.Add(() =>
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

    private void Run()
    {
        List<Exception> errors = [];
        foreach (var action in queue.GetConsumingEnumerable())
        {
            try { action(); }
            catch (Exception e) { errors.Add(e); }
        }
        foreach (var id in plugins.Keys.Reverse().ToArray())
        {
            try { Unload(id); }
            catch (Exception e) { errors.Add(e); }
        }
        queue.Dispose();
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
            if (!closing) queue.CompleteAdding();
            closing = true;
        }
        return new(stopped.Task);
    }
}
