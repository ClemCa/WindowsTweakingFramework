using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using WindowsTweakingFramework.Rendering;
using WindowsTweakingFramework.Hosting;

// The runtime owns the pipe. The supervisor connects without granting impersonation,
// verifies the process it started, and uses separate pipes for guard and startup requests.
[System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
internal sealed class GuardChannel(NamedPipeServerStream pipe) : IDisposable
{
    private static string Name(string channel) => $"WindowsTweakingFramework.guard.{channel}";

    [DllImport("kernel32")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    internal static async Task<GuardChannel> AcceptAsync(string channel)
    {
        var server = new NamedPipeServerStream(Name(channel), PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await server.WaitForConnectionAsync(timeout.Token);
            await ExpectAsync(server, 1, timeout.Token);
            return new(server);
        }
        catch { server.Dispose(); throw; }
    }

    internal async Task<Task> StartAsync(nint window, string id)
    {
        byte[] request = new byte[24];
        BitConverter.TryWriteBytes(request.AsSpan(), (long)window);
        Guid.ParseExact(id, "N").TryWriteBytes(request.AsSpan(8));
        await pipe.WriteAsync(request);
        await ExpectAsync(pipe, 1);
        return ExpectAsync(pipe, 2);
    }

    private readonly SemaphoreSlim requests = new(1, 1);
    internal Task<string> RequestAsync(string request) => RequestAsync(request, default);

    internal async Task<string> RequestAsync(string request, CancellationToken token)
    {
        await requests.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            // Once a frame starts, finish reading its reply even if the caller stops waiting.
            await LaunchPipe.WriteAsync(pipe, request, default).ConfigureAwait(false);
            string response = await LaunchPipe.ReadAsync(pipe, default).ConfigureAwait(false);
            if (response.StartsWith('!')) throw new IOException(response[1..]);
            return response;
        }
        finally { requests.Release(); }
    }

    private static async Task ExpectAsync(Stream stream, byte value, CancellationToken token = default)
    {
        byte[] reply = new byte[1];
        await stream.ReadExactlyAsync(reply, token);
        if (reply[0] != value) throw new IOException("Explorer guard unavailable.");
    }

    internal Task WaitForUpdateAsync(CancellationToken token) => ExpectAsync(pipe, 2, token);

    private static async Task RestartAsync(string channel, int pid, CoreUpdates updates, CancellationToken token)
    {
        using var client = await ConnectAsync("update." + channel, pid, token);
        await updates.Restart.Task.WaitAsync(token);
        await client.WriteAsync(new byte[] { 2 }, token);
    }

    internal static async Task<int> SuperviseAsync(string channel, RuntimeProcess runtime, CoreUpdates updates)
    {
        using var stop = new CancellationTokenSource();
        var exit = runtime.WaitForExitAsync();
        var guard = ServeAsync(channel, runtime.Id, stop.Token);
        var shell = ShellChannel.ServeAsync(channel, runtime.Id, stop.Token);
        var startup = ServeAsync("startup." + channel, runtime.Id, stop.Token, updates);
        var startUsage = ServeStartAppsAsync(StartAppBroker.UsageChannel(channel), runtime.Id, stop.Token, launch: false);
        var startLaunch = ServeStartAppsAsync(StartAppBroker.LaunchChannel(channel), runtime.Id, stop.Token, launch: true);
        var restart = RestartAsync(channel, runtime.Id, updates, stop.Token);
        var marketplace = ServeMarketplaceAsync(channel, runtime.Id, stop.Token);
        var first = await Task.WhenAny(exit, guard, shell, startup, startUsage, startLaunch, restart, marketplace);
        if (first != exit && first.IsFaulted)
        {
            // A runtime exit can close its pipe just before its process handle is signaled.
            if (await Task.WhenAny(exit, Task.Delay(1000)) != exit) await first;
        }
        int code = await exit;
        stop.Cancel();
        try { await Task.WhenAll(guard, shell, startup, startUsage, startLaunch, restart, marketplace); }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException) { }
        return code;
    }

    private static async Task<NamedPipeClientStream> ConnectAsync(string channel, int pid, CancellationToken token)
    {
        var client = new NamedPipeClientStream(".", Name(channel), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
        try
        {
            await client.ConnectAsync(10000, token);
            if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint owner) || owner != pid)
                throw new UnauthorizedAccessException("Unexpected guard channel owner.");
            await client.WriteAsync(new byte[] { 1 }, token);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    private static async Task ServeStartAppsAsync(string channel, int pid, CancellationToken token, bool launch)
    {
        using var client = await ConnectAsync(channel, pid, token);
        while (true)
        {
            string request = await LaunchPipe.ReadAsync(client, token);
            string result;
            try { result = await StartAppBroker.HandleAsync(request, token, launch); }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Program.Log("start-apps", e.Message);
                result = "!Start app request failed.";
            }
            try { await LaunchPipe.WriteAsync(client, result, token); }
            catch (InvalidDataException)
            {
                // LaunchPipe rejects an oversized reply before writing any bytes.
                await LaunchPipe.WriteAsync(client, "!Start app response exceeds the channel limit.", token);
            }
        }
    }

    // Installation calls back into the runtime, which can in turn request
    // desktop startup. Never hold the startup channel across this operation.
    private static async Task ServeMarketplaceAsync(string channel, int pid, CancellationToken token)
    {
        using var client = await ConnectAsync("marketplace." + channel, pid, token);
        while (true)
        {
            string request = await LaunchPipe.ReadAsync(client, token);
            string result = "";
            try
            {
                var release = MarketplaceRequest.Parse(request);
                await MarketplaceClient.Required.InstallAsync(release, token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { result = "!Installation cancelled."; }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Program.Log("marketplace", e.Message);
                result = "!" + e.Message;
            }
            await LaunchPipe.WriteAsync(client, result, token);
        }
    }

    private static async Task ServeAsync(string channel, int pid, CancellationToken token, CoreUpdates? updates = null)
    {
        using var client = await ConnectAsync(channel, pid, token);
        if (updates != null)
        {
            Dictionary<Guid, DesktopBuild.Session> running = [];
            Task<string>? cli = null;
            try
            {
                while (true)
                {
                    string command = await LaunchPipe.ReadAsync(client, token);
                    string result = "";
                    try
                    {
                        if (command is "on" or "off") WindowsStartup.Set(command == "on", confirm: true);
                        else if (command == "ready") updates.Ready(token);
                        else if (command == "check-update") updates.Check(true, token);
                        else if (command == "update-status") result = updates.Checking ? "busy" : "idle";
                        else if (command is "cli-add" or "cli-result")
                        {
                            if (command == "cli-add" && cli is not { IsCompleted: false })
                                cli = Task.Run(() => CliInstallation.AddAsync(token));
                            result = cli is { IsCompleted: true } ? await cli : "busy";
                        }
                        else if (command is "updates-on" or "updates-off")
                            WindowsStartup.AutomaticUpdates = command == "updates-on";
                        else if (command.Split(':') is ["review", var previousId, var previousKey] &&
                            Guid.TryParseExact(previousKey, "N", out var previousBuild))
                            result = await PreviousInstallation.ReviewAsync(previousId, previousBuild, token);
                        else if (command.StartsWith("display-review:", StringComparison.Ordinal))
                            result = await PreviousDisplay.ReviewAsync(command["display-review:".Length..],
                                PluginStore.Default, PluginInstaller.Default.Confirm, token);
                        else if (command.Split(':') is [var action, var id, var key] && action is "start" or "stop" or "status" &&
                            Guid.TryParseExact(key, "N", out var build))
                        {
                            if (running.TryGetValue(build, out var current) &&
                                (action == "stop" || current.WaitForExitAsync().IsCompleted))
                            {
                                current.Dispose();
                                await current.WaitForExitAsync().WaitAsync(token);
                                running.Remove(build);
                            }
                            if (action == "start" && !running.ContainsKey(build))
                            {
                                running[build] = await DesktopBuild.StartAsync(id, build, token);
                            }
                            result = running.ContainsKey(build) ? "running" : "stopped";
                        }
                        else throw new InvalidDataException();
                    }
                    catch (Exception e)
                    {
                        Program.Log("supervisor", e.Message);
                        result = "!" + e.Message;
                    }
                    await LaunchPipe.WriteAsync(client, result, token);
                }
            }
            finally { foreach (var process in running.Values) process.Dispose(); }
        }
        byte[] request = new byte[24];
        while (true)
        {
            await client.ReadExactlyAsync(request, token);
            var handle = checked((nint)BitConverter.ToInt64(request));
            string id = new Guid(request.AsSpan(8)).ToString("N");
            Task guard;
            try { guard = await ExplorerTaskbar.LaunchGuardAsync(pid, handle, id); }
            catch (Exception e)
            {
                Program.Log("guard", e.Message);
                await client.WriteAsync(new byte[] { 0 }, token);
                continue;
            }
            await client.WriteAsync(new byte[] { 1 }, token);
            await guard.WaitAsync(token);
            await client.WriteAsync(new byte[] { 2 }, token);
        }
    }

    public void Dispose() => pipe.Dispose();
}
