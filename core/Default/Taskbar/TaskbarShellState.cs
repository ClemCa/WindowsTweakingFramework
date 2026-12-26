using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using WindowsTaskbarFramework.Rendering;
using WindowsTaskbarFramework.Windows;

namespace WindowsTaskbarFramework.BuiltIn;

// All taskbars use the same shell data. Stop watching when the last bar unloads.
internal static class TaskbarShellState
{
    internal sealed record Snapshot(ShellLink[] Frequent, ShellLink[] Pinned, ShellLink[] Recent);

    private static readonly Lock Gate = new();
    private static Watcher? watcher;
    private static int subscribers;

    internal static async IAsyncEnumerable<Snapshot> WatchAsync([EnumeratorCancellation] CancellationToken token)
    {
        Watcher active;
        lock (Gate)
        {
            active = watcher ??= new();
            subscribers++;
        }
        try
        {
            Snapshot? previous = null;
            while (!token.IsCancellationRequested)
            {
                var (snapshot, changed) = active.Read();
                if (snapshot != null && snapshot != previous)
                {
                    previous = snapshot;
                    yield return snapshot;
                }
                else await changed.WaitAsync(token).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (Gate)
            {
                if (--subscribers == 0)
                {
                    watcher!.Stop();
                    watcher = null;
                }
            }
        }
    }

    private sealed class Watcher
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task run;
        private readonly Lock snapshotGate = new();
        private TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Snapshot? current;
        private Exception? fault;

        internal Watcher() => run = Task.Run(() => RunAsync(stop.Token));

        internal (Snapshot? Value, Task Changed) Read()
        {
            lock (snapshotGate)
            {
                if (fault != null) ExceptionDispatchInfo.Throw(fault);
                return (current, changed.Task);
            }
        }

        internal void Stop()
        {
            stop.Cancel();
            if (run.IsCompleted) stop.Dispose();
            else _ = run.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
        }

        private async Task RunAsync(CancellationToken token)
        {
            try
            {
                while (true)
                {
                    using var cycle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    TaskCompletionSource replacementChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    void OnReplacementChanged() => replacementChanged.TrySetResult();
                    var shellChanged = ShellLinks.WaitForChangeAsync(cycle.Token);
                    ExplorerTaskbar.Changed += OnReplacementChanged;
                    try
                    {
                        var usage = await ShellLinks.StartUsageAsync(token).ConfigureAwait(false);
                        var snapshot = new Snapshot(
                            usage.OrderByDescending(p => p.Launches).ThenByDescending(p => p.LastLaunchFileTime)
                                .Take(5).Select(p => p.Link).ToArray(),
                            ExplorerTaskbar.IsReplaced ? ShellLinks.TaskbarPins().ToArray() : [],
                            usage.Where(p => p.LastLaunchFileTime > 0).OrderByDescending(p => p.LastLaunchFileTime)
                                .Take(3).Select(p => p.Link).ToArray());
                        lock (snapshotGate)
                        {
                            if (current == null || !current.Frequent.SequenceEqual(snapshot.Frequent) ||
                                !current.Pinned.SequenceEqual(snapshot.Pinned) || !current.Recent.SequenceEqual(snapshot.Recent))
                            {
                                current = snapshot;
                                changed.SetResult();
                                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            }
                        }
                        var refresh = await Task.WhenAny(shellChanged, replacementChanged.Task).ConfigureAwait(false);
                        await refresh.ConfigureAwait(false);
                    }
                    finally
                    {
                        ExplorerTaskbar.Changed -= OnReplacementChanged;
                        cycle.Cancel();
                    }
                    await Task.Delay(350, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                lock (snapshotGate)
                {
                    fault = error;
                    changed.TrySetResult();
                }
            }
        }
    }
}
