using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework;
using System.IO.Pipes;

internal static class DesktopBuild
{
    internal static void Validate(PluginAttribute plugin)
    {
        Framework.Require(plugin.Id, plugin.ApiVersion);
        PluginExecutable.Describe(plugin.Id, plugin.Name ?? plugin.Id, plugin.Version ?? "1.0", plugin.Permissions);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal static async Task<Session> StartAsync(string id, Guid build, CancellationToken token)
    {
        var store = PluginStore.Default;
        var grant = store.Require(id, build);
        if (!grant.Desktop) throw new UnauthorizedAccessException("Desktop access has not been granted.");
        using var file = store.Open(grant);
        return await LaunchAsync(store.Entry(grant), token);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal static async Task RunDebugAsync(string path)
    {
        using var session = await LaunchAsync(path, default);
        int exit = await session.WaitForExitAsync();
        if (exit != 0) throw new IOException($"Desktop plugin exited with code {exit}.");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    private static async Task<Session> LaunchAsync(string path, CancellationToken token)
    {
        bool executable = path.EndsWith(".exe", StringComparison.Ordinal);
        string exe = executable ? path : Path.Combine(AppContext.BaseDirectory, "TaskbarDesktop.exe");
        var session = new Session(exe, Path.GetDirectoryName(path)!);
        try
        {
            await session.ReadyAsync(executable, token);
            return session;
        }
        catch { session.Dispose(); throw; }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal sealed class Session : IDisposable
    {
        private readonly AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
        private readonly AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);
        private readonly RuntimeProcess process;
        internal Session(string exe, string directory)
        {
            try
            {
                process = RuntimeProcess.StartPlugin(exe, directory, input, output);
            }
            catch { input.Dispose(); output.Dispose(); throw; }
        }
        internal Task<int> WaitForExitAsync() => process.WaitForExitAsync();
        internal async Task ReadyAsync(bool executable, CancellationToken token)
        {
            var exit = WaitForExitAsync();
            if (executable)
            {
                if (await Task.WhenAny(exit, Task.Delay(500, token)) == exit)
                    throw new IOException($"Desktop plugin exited during startup (code {await exit}).");
            }
            else
            {
                using var reader = new StreamReader(output, leaveOpen: true);
                if (await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10), token) != "READY")
                    throw new IOException("Desktop plugin initialization failed.");
            }
            _ = DrainAsync();
        }
        private async Task DrainAsync()
        {
            try { await output.CopyToAsync(Stream.Null); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        }
        public void Dispose()
        {
            process.Dispose();
            input.Dispose();
            output.Dispose();
        }
    }
}
