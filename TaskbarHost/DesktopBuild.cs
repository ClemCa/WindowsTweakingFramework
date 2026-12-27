using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.Win32;
using WindowsTweakingFramework.Hosting;
using WindowsTweakingFramework;
using System.IO.Pipes;

internal sealed record DesktopBuild(string Id, string Name, string Hash, bool Executable)
{
    private const string Grants = @"Software\WindowsTweakingFramework\DesktopPlugins";
    internal static string PathFor(Guid build, bool executable) => Path.Combine(WindowsStartup.Plugins,
        build.ToString("N"), executable ? "plugin.exe" : "plugin.dll");

    internal static DesktopBuild Read(Guid build)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using var grants = Registry.CurrentUser.OpenSubKey(Grants);
        if (grants?.GetValue(build.ToString("N")) is string value && value.StartsWith('{') &&
            JsonSerializer.Deserialize<DesktopBuild>(value) is { } grant) return grant;
        throw new UnauthorizedAccessException("Register the desktop plugin to grant permission.");
    }

    internal static void Validate(PluginAttribute plugin)
    {
        Framework.Require(plugin.Id, plugin.ApiVersion);
        PluginExecutable.Describe(plugin.Id, plugin.Name ?? plugin.Id, plugin.Version ?? "1.0", plugin.Permissions);
    }

    // Only the standard-user CLI installs a build. Never take source paths from the runtime.
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal static async Task<string> PrepareAsync(string source)
    {
        RuntimeProcess.VerifySupervisor();
        source = Path.GetFullPath(source);
        bool executable = source.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        if (!executable && !source.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) return source;
        if (source.StartsWith(@"\\") || source.Any(char.IsControl) ||
            source.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new ArgumentException("Expected a local plugin path.");
        var build = Guid.NewGuid();
        string target = PathFor(build, executable);
        string folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        try
        {
            File.Copy(source, target);
            var plugin = executable ? await ExecutableProbe.ReadAsync(target) : PluginDeclaration.Read(target);
            if (plugin == null || plugin.Permissions == PluginPermissions.None)
            {
                Directory.Delete(folder, true);
                return source;
            }
            Validate(plugin);
            string hash = Digest(target);
            var grant = new DesktopBuild(plugin.Id, plugin.Name ?? plugin.Id, hash, executable);
            if (ApprovedCopy(grant) is { } approved)
            {
                Directory.Delete(folder, true);
                return approved;
            }
            string signer = "Unknown";
            try
            {
                using var cert = X509CertificateLoader.LoadCertificateFromFile(target);
                signer = cert.GetNameInfo(X509NameType.SimpleName, false) + " (unverified)";
            }
            catch (CryptographicException) { }
            if (!PermissionDialog.Allow($"{grant.Name} wants desktop access",
                $"Allow this build to run with your Windows account’s permissions? It can read and change your files, " +
                $"manage windows, register global shortcuts and launch programs. It won’t run as administrator.\n\n" +
                $"{plugin.Id}  •  {plugin.Version}\nPublisher: {signer}\n{source}\nSHA-256: {hash}"))
                throw new UnauthorizedAccessException("Desktop access declined.");
            using var grants = Registry.CurrentUser.CreateSubKey(Grants);
            grants.SetValue(build.ToString("N"), JsonSerializer.Serialize(grant));
            return target;
        }
        catch { Directory.Delete(folder, true); throw; }
    }

    private static string Digest(string path)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string? ApprovedCopy(DesktopBuild grant)
    {
        using var grants = Registry.CurrentUser.OpenSubKey(Grants);
        foreach (var key in grants?.GetValueNames() ?? [])
        {
            if (!Guid.TryParseExact(key, "N", out var build)) continue;
            try
            {
                string path = PathFor(build, grant.Executable);
                if (Read(build) == grant && Digest(path) == grant.Hash) return path;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal static async Task<Session> StartAsync(Guid build, CancellationToken token)
    {
        var grant = Read(build);
        string path = PathFor(build, grant.Executable);
        using var file = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(file)) != grant.Hash)
            throw new UnauthorizedAccessException("Desktop build changed. Register again to review permissions.");
        string exe = grant.Executable ? path : Path.Combine(AppContext.BaseDirectory, "TaskbarDesktop.exe");
        var session = new Session(exe, Path.GetDirectoryName(path)!);
        try
        {
            await session.ReadyAsync(grant.Executable, token);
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
                process = RuntimeProcess.StartPlugin(exe, false, directory, input, output);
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

internal static class PermissionDialog
{
    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct Config
    {
        public uint Size;
        public nint Owner, Instance;
        public uint Flags, Common;
        public string Title;
        public nint Icon;
        public string Heading, Body;
        public uint Count;
        public nint Buttons;
        public int Default;
        public uint Radios;
        public nint RadioButtons;
        public int DefaultRadio;
        public nint Verification, Expanded, Expand, Collapse, FooterIcon, Footer, Callback, Data;
        public uint Width;
    }

    [DllImport("comctl32", ExactSpelling = true)]
    private static extern int TaskDialogIndirect(ref Config config, out int button, nint radio, nint verified);

    internal static bool Allow(string title, string body)
    {
        const int allow = 100, deny = 101;
        int stride = 4 + IntPtr.Size;
        nint buttons = Marshal.AllocHGlobal(2 * stride);
        nint yes = Marshal.StringToHGlobalUni("Allow"), no = Marshal.StringToHGlobalUni("Do not run");
        try
        {
            Marshal.WriteInt32(buttons, allow);
            Marshal.WriteIntPtr(buttons, 4, yes);
            Marshal.WriteInt32(buttons, stride, deny);
            Marshal.WriteIntPtr(buttons, stride + 4, no);
            Config config = new() { Size = (uint)Marshal.SizeOf<Config>(), Flags = 8, Title = "Windows Tweaking Framework",
                Heading = title, Body = body, Buttons = buttons, Count = 2, Default = deny, Width = 330 };
            Marshal.ThrowExceptionForHR(TaskDialogIndirect(ref config, out int button, 0, 0));
            return button == allow;
        }
        finally { Marshal.FreeHGlobal(buttons); Marshal.FreeHGlobal(yes); Marshal.FreeHGlobal(no); }
    }
}
