using System.Diagnostics;
using System.IO.Pipes;
using System.Text;

namespace WindowsTweakingFramework.Hosting;

/// <summary>Short-lived launcher. Registration always goes through the standard-user installer.</summary>
public static class PluginLauncher
{
    public static async Task RegisterAsync(string assemblyPath, string? hostPath = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        hostPath ??= Path.Combine(AppContext.BaseDirectory, "TaskbarHost.exe");
        using var installer = Process.Start(new ProcessStartInfo(Path.GetFullPath(hostPath))
        {
            ArgumentList = { "register", Path.GetFullPath(assemblyPath) }, UseShellExecute = false, CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Could not start the plugin installer.");
        await installer.WaitForExitAsync(token).ConfigureAwait(false);
        if (installer.ExitCode != 0) throw new InvalidOperationException("Plugin installation declined or failed.");
    }

    internal static Task ActivateAsync(string id, Guid build, string? hostPath) =>
        SendAsync("activate", $"{id}:{build:N}", hostPath, default);

    public static Task DebugAsync(string assemblyPath, string? hostPath = null, CancellationToken token = default) =>
        SendAsync("debug", Path.GetFullPath(assemblyPath), hostPath, token);

    public static Task DisableAsync(string id, CancellationToken token = default) =>
        SendAsync("disable", id, null, token);

    public static Task EnableBuiltInAsync(string id, CancellationToken token = default) =>
        SendAsync("enable", id, null, token);

    public static Task StopAsync(CancellationToken token = default) => SendAsync("stop", "", null, token);

    public static Task StartAsync(string? hostPath = null, CancellationToken token = default) =>
        SendAsync("start", "", hostPath, token);

    private static async Task SendAsync(string command, string value, string? hostPath, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var pipe = new NamedPipeClientStream(".", LaunchPipe.Name, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, System.Security.Principal.TokenImpersonationLevel.Anonymous);
        try { await pipe.ConnectAsync(150, timeout.Token).ConfigureAwait(false); }
        catch (TimeoutException) when (command is "activate" or "debug" or "start")
        {
            hostPath ??= Path.Combine(AppContext.BaseDirectory, "TaskbarHost.exe");
            using var child = Process.Start(new ProcessStartInfo(Path.GetFullPath(hostPath), "--watch")
                { UseShellExecute = false, CreateNoWindow = true });
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
        }
        await LaunchPipe.WriteAsync(pipe, $"{command}\n{value}", timeout.Token).ConfigureAwait(false);
        var error = await LaunchPipe.ReadAsync(pipe, timeout.Token).ConfigureAwait(false);
        await pipe.WriteAsync(new byte[1], timeout.Token).ConfigureAwait(false);
        if (error.Length != 0) throw new InvalidOperationException(error);
    }
}

internal static class LaunchPipe
{
    internal static readonly string Name = $"WindowsTweakingFramework.v2.{Process.GetCurrentProcess().SessionId}";
    private const int Limit = 128 * 1024;
    internal static async Task WriteAsync(Stream stream, string message, CancellationToken token)
    {
        var data = Encoding.UTF8.GetBytes(message);
        if (data.Length > Limit) throw new InvalidDataException("Message too long.");
        await stream.WriteAsync(BitConverter.GetBytes(data.Length), token).ConfigureAwait(false);
        await stream.WriteAsync(data, token).ConfigureAwait(false);
    }

    internal static async Task<string> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[4];
        await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
        int length = BitConverter.ToInt32(header);
        if (length is < 0 or > Limit) throw new InvalidDataException("Invalid message length.");
        byte[] data = new byte[length];
        await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(data);
    }
}
