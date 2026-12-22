using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using WindowsTaskbarFramework.Rendering;
using WindowsTaskbarFramework.Hosting;

// The runtime owns the pipe. The supervisor connects without granting impersonation,
// verifies the process it started, and accepts only a replacement window and stop event ID.
[System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
internal sealed class GuardChannel(NamedPipeServerStream pipe) : IDisposable
{
    private static string Name(string channel) => $"WindowsTaskbarFramework.guard.{channel}";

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

    private static async Task ExpectAsync(Stream stream, byte value, CancellationToken token = default)
    {
        byte[] reply = new byte[1];
        await stream.ReadExactlyAsync(reply, token);
        if (reply[0] != value) throw new IOException("Explorer guard unavailable.");
    }

    internal static async Task<int> SuperviseAsync(string channel, RuntimeProcess runtime)
    {
        using var stop = new CancellationTokenSource();
        var exit = runtime.WaitForExitAsync();
        var guard = ServeAsync(channel, runtime.Id, stop.Token);
        var shell = ShellChannel.ServeAsync(channel, runtime.Id, stop.Token);
        var first = await Task.WhenAny(exit, guard, shell);
        if (first != exit && first.IsFaulted)
        {
            // A runtime exit can close its pipe just before its process handle is signaled.
            if (await Task.WhenAny(exit, Task.Delay(1000)) != exit) await first;
        }
        int code = await exit;
        stop.Cancel();
        try { await Task.WhenAll(guard, shell); }
        catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException) { }
        return code;
    }

    private static async Task ServeAsync(string channel, int pid, CancellationToken token)
    {
        using var client = new NamedPipeClientStream(".", Name(channel), PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
        await client.ConnectAsync(10000, token);
        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint owner) || owner != pid)
            throw new UnauthorizedAccessException("Unexpected guard channel owner.");
        await client.WriteAsync(new byte[] { 1 }, token);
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
