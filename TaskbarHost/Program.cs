using WindowsTaskbarFramework.Hosting;
using System.IO.Pipes;
using System.Diagnostics;
using System.Security.Principal;
using WindowsTaskbarFramework;
using WindowsTaskbarFramework.Windows;

internal static class Program
{
    private static readonly object LogGate = new();

    public static async Task<int> Main(string[] args)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var user = WindowsIdentity.GetCurrent();
            if (new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("Run the taskbar host without elevation.");

            switch (args)
            {
                case ["--serve"]: await ServeAsync(); break;
                case ["--watch"]: await SuperviseAsync(); break;
                case []: await PluginLauncher.StartAsync(); break;
                case ["register", var path]: await PluginLauncher.RegisterAsync(path); break;
                case ["debug", var path]: await PluginLauncher.DebugAsync(path); break;
                case ["disable", var id]: await PluginLauncher.DisableAsync(id); break;
                case ["enable", var id]: await PluginLauncher.EnableBuiltInAsync(id); break;
                case ["stop"]: await PluginLauncher.StopAsync(); break;
                default: throw new ArgumentException("Expected register <dll>, debug <dll>, disable <id>, enable <built-in>, stop or no arguments.");
            }
            return 0;
        }
        catch (Exception e)
        {
            Report("host", e);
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
                var folder = Directory.CreateDirectory(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsTaskbarFramework"));
                var path = Path.Combine(folder.FullName, "host.log");
                if (File.Exists(path) && new FileInfo(path).Length > 1_000_000) File.Move(path, path + ".old", true);
                File.AppendAllText(path, $"{DateTimeOffset.Now:O} [{id}] {message}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static async Task SuperviseAsync()
    {
        var crashes = new CrashWindow();
        while (true)
        {
            using var server = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--serve")
                { UseShellExecute = false, CreateNoWindow = true })!;
            await server.WaitForExitAsync();
            if (server.ExitCode == 0) return;
            Log("host", $"Process {server.Id} exited with 0x{server.ExitCode:X8}.");
            int count = crashes.Record();
            if (count >= CrashWindow.Limit)
            {
                Log("host", "Restart limit reached. Start the host manually after correcting the failure.");
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(250 * count));
        }
    }

    private static async Task ServeAsync()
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
            var plugins = new Catalog(Report);
            await using var host = await plugins.StartAsync();
            await using var lifetime = plugins;
            var requests = ListenAsync(pipe, plugins, shutdown.Token);
            await Task.WhenAny(host.Completion, requests);
            shutdown.Cancel();
            try { await requests; }
            catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        }
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, Catalog plugins, CancellationToken stopping)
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
                            case ["register", var path]: await plugins.RegisterAsync(path); break;
                            case ["debug", var path]: await plugins.RegisterAsync(path, debug: true); break;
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
