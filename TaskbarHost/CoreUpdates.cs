using System.Diagnostics;

[System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
internal sealed class CoreUpdates(Guid? trial)
{
    internal readonly TaskCompletionSource<string> Restart = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool TrialReady { get; private set; }
    private bool started;
    private int checking;
    internal bool Checking => Volatile.Read(ref checking) != 0;
    private static bool skipStartupCheck;

    internal void Ready(CancellationToken token)
    {
        if (started) return;
        started = true;
        _ = ScheduleAsync(token);
    }

    private async Task ScheduleAsync(CancellationToken token)
    {
        try
        {
            if (trial is { } id)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), token);
                using var ready = EventWaitHandle.OpenExisting(EventName(id));
                ready.Set();
                TrialReady = true;
            }
            using var timer = new PeriodicTimer(TimeSpan.FromDays(1));
            do
            {
                if (!skipStartupCheck && WindowsStartup.AutomaticUpdates) Check(false, token);
                skipStartupCheck = false;
            } while (await timer.WaitForNextTickAsync(token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e) { Program.Log("updates", e.Message); }
    }

    internal void Check(bool manual, CancellationToken token)
    {
        if (!started || Restart.Task.IsCompleted || Interlocked.Exchange(ref checking, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            bool accepted = false;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var release = await CoreRelease.LatestAsync(timeout.Token);
                token.ThrowIfCancellationRequested();
                if (release == null)
                {
                    if (manual) UpdateDialog.Notify("No newer version is available.", token);
                    return;
                }
                timeout.CancelAfter(Timeout.Infinite);
                if (!UpdateDialog.Confirm(release, token)) return;
                accepted = true;
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                string? folder = await UpdateDialog.DownloadAsync(release, timeout);
                if (folder == null) return;
                token.ThrowIfCancellationRequested();
                Restart.TrySetResult(folder);
            }
            catch (Exception e)
            {
                if (token.IsCancellationRequested) return;
                Program.Log("updates", e.ToString());
                if (manual || accepted)
                    UpdateDialog.Notify(accepted ? "The update could not be installed. Your current build is unchanged."
                        : "Could not check for updates. Please try again later.", token);
            }
            finally { Volatile.Write(ref checking, 0); }
        });
    }

    private static string EventName(Guid id) => $@"Local\WindowsTweakingFramework.ready.{id:N}";

    // Keep the old supervisor alive until the candidate owns the launcher pipe and has restored plugins.
    internal static async Task<bool> TryActivateAsync(string folder)
    {
        Process? child = null;
        try
        {
            var id = Guid.NewGuid();
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, EventName(id));
            child = Process.Start(new ProcessStartInfo(Path.Combine(folder, "TaskbarHost.exe"), $"--watch {id:N}")
                { UseShellExecute = false, WorkingDirectory = folder })!;
            var exit = child.WaitForExitAsync();
            var elapsed = Stopwatch.StartNew();
            while (!ready.WaitOne(0))
            {
                if (exit.IsCompleted || elapsed.Elapsed > TimeSpan.FromSeconds(60))
                    throw new IOException("Updated host did not start.");
                await Task.WhenAny(exit, Task.Delay(100));
            }
            if (exit.IsCompleted)
                throw new IOException("Updated host exited during startup.");
            WindowsStartup.Activate(folder);
            try { CliInstallation.RefreshBundle(folder); }
            catch (Exception e) { Program.Log("cli", e.Message); }
            return true;
        }
        catch (Exception e)
        {
            Program.Log("updates", e.ToString());
            if (child is { HasExited: false })
            {
                // Closing the supervisor's job terminates only its restricted runtime.
                try { child.Kill(); } catch (InvalidOperationException) { }
                await child.WaitForExitAsync();
            }
            skipStartupCheck = true;
            _ = Task.Run(() => UpdateDialog.Notify("The new version could not start. Restoring the previous version."));
            return false;
        }
        finally { child?.Dispose(); }
    }
}
