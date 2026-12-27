using System.Diagnostics;

namespace WindowsTweakingFramework.Rendering;

/// <summary>One session covers all monitors. Dispose before closing the replacement window.</summary>
public sealed class ExplorerTaskbar : IAsyncDisposable
{
    internal const int HoldVisible = -2, ReleaseVisible = -3; // Shell channel commands
    private readonly EventWaitHandle stop;
    internal static Func<nint, string, Task<Task>>? StartGuard;
    private int disposed;
    private static int originalAutoHide = -1;
    private static int replaced;
    public static bool IsReplaced => Volatile.Read(ref replaced) != 0;
    internal static event Action? Changed;

    internal static void RequestVisibilityHold(nint window, bool hold)
    {
        try { AppBar.Broker?.Invoke(window, Edge.Bottom, hold ? HoldVisible : ReleaseVisible); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    // The guard temporarily forces auto-hide for Explorer, including on other monitors.
    internal static bool AutoHide => Volatile.Read(ref originalAutoHide) switch
    {
        -1 => AppBar.ReadAutoHide(),
        var value => value != 0
    };

    private ExplorerTaskbar(EventWaitHandle stop, Task guard)
    {
        this.stop = stop;
        Volatile.Write(ref replaced, 1);
        Changed?.Invoke();
        Exited = WaitForRestoration(guard);
    }

    private static async Task WaitForRestoration(Task guard)
    {
        try { await guard.ConfigureAwait(false); }
        finally
        {
            if (Interlocked.Exchange(ref replaced, 0) != 0) Changed?.Invoke();
            Volatile.Write(ref originalAutoHide, -1);
        }
    }

    private static async Task CleanupFailedStart(Task<Task> starting, EventWaitHandle stop)
    {
        using (stop)
        {
            try { await starting.Unwrap().ConfigureAwait(false); }
            catch { /* The caller receives the startup error. */ }
            finally { Volatile.Write(ref originalAutoHide, -1); }
        }
    }

    internal static async Task<Task> LaunchGuardAsync(int pid, nint window, string id)
    {
        var guard = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "TaskbarGuard.exe"))
        {
            UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
            ArgumentList = { "--guard", pid.ToString(), window.ToString(), id }
        })!;
        try
        {
            if (await guard.StandardOutput.ReadLineAsync().ConfigureAwait(false) != "ready")
                throw new InvalidOperationException("Explorer taskbar suppression failed. Check the visible replacement window and recovery hotkey.");
            return Observe(guard);
        }
        catch { guard.Dispose(); throw; }

        static async Task Observe(Process process)
        {
            using (process) await process.WaitForExitAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Completes when the guard exits, including emergency restoration.</summary>
    public Task Exited { get; }

    /// <summary>Call once after the first successful frame. Never block the window thread waiting for startup.</summary>
    internal static async Task<ExplorerTaskbar> HideAsync(BarWindow replacement, CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N");
        var stop = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\WTF.Stop." + id);
        Task<Task>? starting = null;
        bool acquired = false;
        try
        {
            acquired = Interlocked.CompareExchange(ref originalAutoHide, AppBar.ReadAutoHide() ? 1 : 0, -1) == -1;
            if (!acquired) throw new InvalidOperationException("Explorer suppression is already active.");
            starting = StartGuard?.Invoke(replacement.Handle, id) ?? LaunchGuardAsync(Environment.ProcessId, replacement.Handle, id);
            var guard = await starting.WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false);
            return new(stop, guard);
        }
        catch
        {
            stop.Set();
            // Preserve the startup timeout even if Explorer is unresponsive.
            if (starting != null) _ = CleanupFailedStart(starting, stop);
            else
            {
                if (acquired) Volatile.Write(ref originalAutoHide, -1);
                stop.Dispose();
            }
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        stop.Set();
        try { await Exited.ConfigureAwait(false); }
        finally
        {
            stop.Dispose();
        }
    }
}
