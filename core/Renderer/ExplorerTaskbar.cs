using System.Diagnostics;

namespace WindowsTaskbarFramework.Core.Renderer;

/// <summary>One session covers all monitors. Dispose before closing the replacement window.</summary>
public sealed class ExplorerTaskbar : IAsyncDisposable
{
    private readonly EventWaitHandle stop;
    private readonly Process guard;
    private int disposed;

    private ExplorerTaskbar(EventWaitHandle stop, Process guard)
    {
        this.stop = stop;
        this.guard = guard;
        Exited = guard.WaitForExitAsync();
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
        try
        {
            guard.Start();
            if (await guard.StandardOutput.ReadLineAsync(token).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(8), token).ConfigureAwait(false) != "ready")
                throw new InvalidOperationException("Explorer taskbar suppression failed. Check the visible replacement window and recovery hotkey.");
            return new(stop, guard);
        }
        catch
        {
            stop.Set();
            stop.Dispose();
            guard.Dispose();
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
