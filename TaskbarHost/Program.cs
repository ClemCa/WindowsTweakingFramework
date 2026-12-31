using WindowsTweakingFramework.Hosting;
using System.IO.Pipes;
using System.Diagnostics;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Windows;

internal static class Program
{
    private static readonly object LogGate = new();

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) throw new PlatformNotSupportedException();
            if (args is not ["--runtime", _]) RuntimeProcess.VerifySupervisor();
            switch (args)
            {
                case ["--runtime", var channel] when Guid.TryParseExact(channel, "N", out _):
                    RuntimeProcess.VerifyRuntime();
                    using (var broker = await GuardChannel.AcceptAsync(channel))
                    using (var shell = await ShellChannel.AcceptAsync(channel))
                    {
                        WindowsTweakingFramework.Rendering.AppBar.Broker = shell.Request;
                        WindowsTweakingFramework.Rendering.TrayMenu.Broker = shell.Tray;
                        KeyboardBindings.ActionsBroker = shell.ActionsKey;
                        WindowsTweakingFramework.Rendering.ExplorerTaskbar.StartGuard = broker.StartAsync;
                        using var startup = await GuardChannel.AcceptAsync("startup." + channel);
                        using var startUsage = await GuardChannel.AcceptAsync(StartAppBroker.UsageChannel(channel));
                        using var startLaunch = await GuardChannel.AcceptAsync(StartAppBroker.LaunchChannel(channel));
                        var startApps = new StartAppBroker(startUsage, startLaunch);
                        ShellLinks.UsageBroker = startApps.ReadUsageAsync;
                        ShellLinks.AppAction = startApps.Invoke;
                        using var update = await GuardChannel.AcceptAsync("update." + channel);
                        using var marketplace = await GuardChannel.AcceptAsync("marketplace." + channel);
                        await ServeAsync(startup.RequestAsync, update, marketplace);
                    }
                    break;
                case ["--watch"]:
                    if (WindowsStartup.NewerHost() is { } newer)
                    {
                        using var child = Process.Start(new ProcessStartInfo(newer, "--watch") { UseShellExecute = false });
                    }
                    else await SuperviseAsync(null);
                    break;
                case ["--watch", var id] when Guid.TryParseExact(id, "N", out var trial):
                    await SuperviseAsync(trial);
                    break;
                case ["startup", "on"]: WindowsStartup.Set(true, confirm: false); break;
                case ["startup", "off"]: WindowsStartup.Set(false, confirm: false); break;
                case []: await PluginLauncher.StartAsync(); break;
                case ["register", var path]:
                    await PluginInstaller.Default.RegisterAsync(path);
                    break;
                case ["debug-desktop", var path]:
                    await PluginInstaller.Default.DebugDesktopAsync(path, DesktopBuild.RunDebugAsync);
                    break;
                case ["debug", var path]: await PluginLauncher.DebugAsync(path); break;
                case ["disable", var id]: await PluginLauncher.DisableAsync(id); break;
                case ["enable", var id]: await PluginLauncher.EnableBuiltInAsync(id); break;
                case ["stop"]: await PluginLauncher.StopAsync(); break;
                default: throw new ArgumentException("Expected register <path>, debug <path>, debug-desktop <path>, disable <id>, enable <built-in>, startup on|off, stop or no arguments.");
            }
            return 0;
        }
        catch (Exception e)
        {
            Report("host", e);
            if (args is ["register" or "debug-desktop", _] && e is not OperationCanceledException)
                new HostDialog("Plugin installation failed", e.Message, "Close").Show();
            return 1;
        }
    }

    private static void Report(string id, Exception error)
        => Log(id, error.ToString());

    internal static void Log(string id, string message)
    {
        try
        {
            lock (LogGate)
            {
                var folder = Directory.CreateDirectory(LocalSettings.DirectoryPath);
                var path = Path.Combine(folder.FullName, "host.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Move(path, path + ".old", true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} [{id}] {message}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    private static async Task SuperviseAsync(Guid? trial)
    {
        var crashes = new CrashWindow();
        while (true)
        {
            var channel = Guid.NewGuid().ToString("N");
            using var server = RuntimeProcess.Start(Path.Combine(AppContext.BaseDirectory, "TaskbarHost.exe"), $"--runtime {channel}");
            var updates = new CoreUpdates(trial);
            int exit = await GuardChannel.SuperviseAsync(channel, server, updates);
            if (exit == 0 && updates.Restart.Task.IsCompletedSuccessfully)
            {
                if (await CoreUpdates.TryActivateAsync(await updates.Restart.Task)) return;
                continue;
            }
            if (trial != null && !updates.TrialReady) return;
            trial = null;
            if (exit == 0) return;
            Log("host", $"Process {server.Id} exited with 0x{exit:X8}.");
            int count = crashes.Record();
            if (count >= CrashWindow.Limit)
            {
                Log("host", "Restart limit reached. Start the host manually after correcting the failure.");
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250 * count));
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    private static async Task ServeAsync(Func<string, Task<string>> request, GuardChannel update, GuardChannel marketplace)
    {
        // Claim the endpoint before touching the desktop or loading DLLs. Simultaneous
        // first launchers may spawn competitors; only the winner can create this pipe.
        NamedPipeServerStream pipe;
        try
        {
            pipe = new(LaunchPipe.Name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException) { return; }
        using (pipe)
        using (var shutdown = new CancellationTokenSource())
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log("fatal", $"{e.ExceptionObject}");
            var plugins = new Catalog(Report, changeStartup: enabled => request(enabled ? "on" : "off"),
                request: request, install: marketplace.RequestAsync);
            await using var host = await plugins.StartAsync();
            await using var lifetime = plugins;
            var requests = ListenAsync(pipe, plugins, shutdown.Token);
            var restart = update.WaitForUpdateAsync(shutdown.Token);
            await request("ready");
            await plugins.ReviewPreviousAsync();
            if (await Task.WhenAny(host.Completion, requests, restart) == restart) await restart;
            shutdown.Cancel();
            try { await requests; }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, Catalog plugins,
        CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            await pipe.WaitForConnectionAsync(stopping);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                string request = await LaunchPipe.ReadAsync(pipe, timeout.Token);
                timeout.CancelAfter(Timeout.Infinite);
                string result = "";
                bool stop = false;
                try
                {
                    await plugins.SerializeAsync(async () =>
                    {
                        switch (request.Split('\n', 2))
                        {
                            case ["start", ""]: break;
                            case ["activate", var release] when release.Split(':') is [var id, var key] &&
                                Guid.TryParseExact(key, "N", out var build): await plugins.ActivateAsync(id, build); break;
                            case ["debug", var path]: await plugins.DebugAsync(path); break;
                            case ["disable", var id]: await plugins.DisableAsync(id); break;
                            case ["enable", var id]: await plugins.EnableBuiltInAsync(id); break;
                            case ["stop", ""]: stop = true; break;
                            default: throw new InvalidDataException("Unknown launcher request.");
                        }
                    });
                }
                catch (Exception e)
                {
                    Report("launcher", e);
                    result = request.StartsWith("debug\n", StringComparison.Ordinal)
                        ? e.ToString() : $"{e.GetType().Name}: {e.Message}";
                    if (result.Length > 32000) result = result[..32000] + "... see host.log";
                }
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await LaunchPipe.WriteAsync(pipe, result, timeout.Token);
                // Acknowledge receipt before disconnecting: Disconnect discards buffered data.
                await pipe.ReadExactlyAsync(new byte[1], timeout.Token);
                if (stop) return;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or InvalidDataException)
            {
                if (!stopping.IsCancellationRequested) Report("pipe", e);
            }
            finally { pipe.Disconnect(); }
        }
    }
}
