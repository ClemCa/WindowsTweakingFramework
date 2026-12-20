using System.Diagnostics;

namespace WindowsTaskbarFramework.Core.Renderer;

/// <summary>One session covers all monitors. Dispose before closing the replacement window.</summary>
public sealed class ExplorerTaskbar : IAsyncDisposable
{
    private readonly EventWaitHandle stop;
    private readonly Process guard;
    private int disposed;
    private static int originalAutoHide = -1;
    private static int replaced;
    public static bool IsReplaced => Volatile.Read(ref replaced) != 0;
    internal static event Action? Changed;

    // The guard temporarily forces auto-hide for Explorer, including on other monitors.
    internal static bool AutoHide => Volatile.Read(ref originalAutoHide) switch
    {
        -1 => AppBar.ReadAutoHide(),
        var value => value != 0
    };

    private ExplorerTaskbar(EventWaitHandle stop, Process guard)
    {
        this.stop = stop;
        this.guard = guard;
        Volatile.Write(ref replaced, 1);
        Changed?.Invoke();
        Exited = WaitForRestoration(guard);
    }

    private static async Task WaitForRestoration(Process guard)
    {
        try { await guard.WaitForExitAsync().ConfigureAwait(false); }
        finally
        {
            if (Interlocked.Exchange(ref replaced, 0) != 0) Changed?.Invoke();
            Volatile.Write(ref originalAutoHide, -1);
        }
    }

    private static async Task CleanupFailedStart(Process guard, EventWaitHandle stop)
    {
        using (guard)
        using (stop)
            await WaitForRestoration(guard).ConfigureAwait(false);
    }

    /// <summary>Completes when the guard exits, including emergency restoration.</summary>
    public Task Exited { get; }

    /// <summary>Call once after the first successful frame. Never block the window thread waiting for startup.</summary>
    public static async Task<ExplorerTaskbar> HideAsync(BarWindow replacement, CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        token.ThrowIfCancellationRequested();
        var id = Guid.NewGuid().ToString("N");
        var stop = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\WTF.Stop." + id);
        var guard = new Process
        {
            StartInfo = new(Path.Combine(AppContext.BaseDirectory, "TaskbarGuard.exe"))
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                ArgumentList = { "--guard", Environment.ProcessId.ToString(), replacement.Handle.ToString(), id }
            }
        };
        bool acquired = false, started = false;
        try
        {
            acquired = Interlocked.CompareExchange(ref originalAutoHide, AppBar.ReadAutoHide() ? 1 : 0, -1) == -1;
            if (!acquired) throw new InvalidOperationException("Explorer suppression is already active.");
            started = guard.Start();
            if (await guard.StandardOutput.ReadLineAsync(token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false) != "ready")
                throw new InvalidOperationException("Explorer taskbar suppression failed. Check the visible replacement window and recovery hotkey.");
            return new(stop, guard);
        }
        catch
        {
            stop.Set();
            // Preserve the startup timeout even if Explorer is unresponsive.
            if (started) _ = CleanupFailedStart(guard, stop);
            else
            {
                if (acquired) Volatile.Write(ref originalAutoHide, -1);
                stop.Dispose();
                guard.Dispose();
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
            guard.Dispose();
            stop.Dispose();
        }
    }
}
