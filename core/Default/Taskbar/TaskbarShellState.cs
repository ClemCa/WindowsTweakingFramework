using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using WindowsTweakingFramework.Rendering;
using WindowsTweakingFramework.Windows;

namespace WindowsTweakingFramework.BuiltIn;

// All taskbars use the same shell data. Stop watching when the last bar unloads.
internal static class TaskbarShellState
{
    internal sealed record Snapshot(ShellLink[] Frequent, ShellLink[] Pinned, ShellLink[] Recent,
        IReadOnlyList<StartUsage> Usage);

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
                        var apps = await ShellLinks.StartAsync(token).ConfigureAwait(false);
                        var snapshot = new Snapshot(
                            apps.Popular.Concat(apps.Pinned).DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
                                .ToArray(),
                            ExplorerTaskbar.IsReplaced ? ShellLinks.TaskbarPins().ToArray() : [],
                            apps.Recent.Take(3).ToArray(), apps.Usage);
                        lock (snapshotGate)
                        {
                            if (current == null || !current.Frequent.SequenceEqual(snapshot.Frequent) ||
                                 !current.Pinned.SequenceEqual(snapshot.Pinned) || !current.Recent.SequenceEqual(snapshot.Recent) ||
                                 !current.Usage.SequenceEqual(snapshot.Usage))
                            {
                                current = snapshot;
                                changed.SetResult();
                                changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                            }
                        }
                        // Explorer can still be initializing at sign-in, before a layout is available.
                        var refresh = apps.Pinned.Count == 0
                            ? await Task.WhenAny(shellChanged, replacementChanged.Task, Task.Delay(30000, cycle.Token)).ConfigureAwait(false)
                            : await Task.WhenAny(shellChanged, replacementChanged.Task).ConfigureAwait(false);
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
