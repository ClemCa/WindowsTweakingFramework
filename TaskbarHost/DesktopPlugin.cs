using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using WindowsTaskbarFramework.Hosting;
using WindowsTaskbarFramework;
using System.IO.Pipes;

internal sealed record DesktopTray(string Tooltip, string Click, Dictionary<string, string> Menu);
internal sealed record DesktopPlugin(string Id, string Name, string Version, int ApiVersion,
    string Entry, string[] Permissions, DesktopTray? TrayIcon = null)
{
    internal static bool Matches(string path)
    {
        if (!path.EndsWith(".taskbar.json", StringComparison.OrdinalIgnoreCase)) return false;
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(path));
        return manifest.RootElement.TryGetProperty("permissions", out var permissions) &&
            permissions.GetArrayLength() != 0;
    }

    internal static DesktopPlugin Read(string path)
    {
        var plugin = JsonSerializer.Deserialize<DesktopPlugin>(File.ReadAllBytes(path), JsonSerializerOptions.Web);
        if (plugin is not { ApiVersion: 1, Permissions: ["desktop"] } ||
            plugin.Id == null || !Regex.IsMatch(plugin.Id, @"\A[a-z0-9][a-z0-9._-]{0,63}\z") || plugin.Id.StartsWith("core.") ||
            plugin.TrayIcon is { } tray && (tray.Menu == null || string.IsNullOrWhiteSpace(tray.Tooltip) ||
                tray.Tooltip.Length > 127 || tray.Click == null || !tray.Menu.ContainsKey(tray.Click) ||
                tray.Menu.Any(p => !Regex.IsMatch(p.Key, @"\A[a-zA-Z0-9_-]{1,48}\z") ||
                    string.IsNullOrWhiteSpace(p.Value) || p.Value.Length > 100)) ||
            !Regex.IsMatch(plugin.Name ?? "", @"\A[\p{L}\d][\p{L}\d ._-]{0,79}\z") ||
            !System.Version.TryParse(plugin.Version, out _) ||
            !Regex.IsMatch(plugin.Entry ?? "", @"\A[a-zA-Z0-9_-][a-zA-Z0-9._-]{0,100}\.[eE][xX][eE]\z"))
            throw new InvalidDataException("Expected a desktop plugin with one local executable.");
        return plugin;
    }

    private const string Grants = @"Software\WindowsTaskbarFramework\DesktopPlugins";
    private const string Manifest = "plugin.taskbar.json";
    internal static string PathFor(Guid build) => Path.Combine(WindowsStartup.Plugins, build.ToString("N"), Manifest);

    // Only the standard-user CLI installs a build. Never take source paths from the runtime.
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal static string Install(string source)
    {
        RuntimeProcess.VerifySupervisor();
        source = Path.GetFullPath(source);
        if (source.StartsWith(@"\\") || source.Any(char.IsControl) ||
            source.Any(c => char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new ArgumentException("Expected a local plugin path.");
        var build = Guid.NewGuid();
        string target = PathFor(build);
        string folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        try
        {
            File.Copy(source, target);
            var plugin = Read(target);
            string original = Path.Combine(Path.GetDirectoryName(source)!, plugin.Entry);
            string exe = Path.Combine(folder, plugin.Entry);
            File.Copy(original, exe);
            using var file = File.OpenRead(exe);
            string hash = Convert.ToHexString(SHA256.HashData(file));
            string signer = "Unknown";
            try
            {
                using var cert = X509CertificateLoader.LoadCertificateFromFile(exe);
                signer = cert.GetNameInfo(X509NameType.SimpleName, false) + " (unverified)";
            }
            catch (CryptographicException) { }
            if (!PermissionDialog.Allow($"{plugin.Name} wants desktop access",
                $"Allow this build to run with your Windows account’s permissions? It can read and change your files, " +
                $"manage windows, register global shortcuts and launch programs. It won’t run as administrator.\n\n" +
                $"{plugin.Id}  •  {plugin.Version}\nPublisher: {signer}\n{original}\nSHA-256: {hash}"))
                throw new UnauthorizedAccessException("Desktop access declined.");
            using var grants = Registry.CurrentUser.CreateSubKey(Grants);
            grants.SetValue(build.ToString("N"), Fingerprint(target, hash));
            return target;
        }
        catch { Directory.Delete(folder, true); throw; }
    }

    private static string Fingerprint(string path, string hash) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) + hash;

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal static Session Start(Guid build)
    {
        using var grants = Registry.CurrentUser.OpenSubKey(Grants);
        if (grants?.GetValue(build.ToString("N")) is not string approved)
            throw new UnauthorizedAccessException("Register the desktop plugin to grant permission.");
        string path = PathFor(build);
        var plugin = Read(path);
        string exe = Path.Combine(Path.GetDirectoryName(path)!, plugin.Entry);
        using var file = File.OpenRead(exe);
        if (Fingerprint(path, Convert.ToHexString(SHA256.HashData(file))) != approved)
            throw new UnauthorizedAccessException("Desktop build changed. Register again to review permissions.");
        return new Session(exe, plugin);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal sealed class Session : IDisposable
    {
        private readonly DesktopPlugin plugin;
        private readonly AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
        private readonly AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);
        private readonly RuntimeProcess process;
        internal Session(string exe, DesktopPlugin plugin)
        {
            this.plugin = plugin;
            try
            {
                process = RuntimeProcess.StartPlugin(exe, false, Path.GetDirectoryName(exe)!, input, output);
                _ = Task.Run(async () =>
                {
                    try { await output.CopyToAsync(Stream.Null); }
                    catch (Exception e) when (e is IOException or ObjectDisposedException) { }
                });
            }
            catch { input.Dispose(); output.Dispose(); throw; }
        }
        internal Task<int> WaitForExitAsync() => process.WaitForExitAsync();
        internal async Task InvokeAsync(string command)
        {
            if (plugin.TrayIcon?.Menu.ContainsKey(command) != true) throw new InvalidDataException("Unknown menu command.");
            await input.WriteAsync(System.Text.Encoding.ASCII.GetBytes(command + "\n")).AsTask()
                .WaitAsync(TimeSpan.FromSeconds(2));
        }
        public void Dispose()
        {
            process.Dispose();
            input.Dispose();
            output.Dispose();
        }
    }

    internal PluginRegistration Registration(string directory, Action<string> invoke) =>
        new(new PluginMetadata(Id, Name, null, null, Version, null), () => new Menu(this, invoke)) { Directory = directory };

    private sealed class Menu(DesktopPlugin plugin, Action<string> invoke) : Plugin
    {
        public override void Initialize()
        {
            if (plugin.TrayIcon is { } tray)
                TrayIcon(tray.Tooltip, plugin.Entry,
                    () => tray.Menu.Select(p => new LauncherEntry(p.Value, () => invoke(p.Key))).ToArray(),
                    () => invoke(tray.Click));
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
            Config config = new() { Size = (uint)Marshal.SizeOf<Config>(), Flags = 8, Title = "Windows Taskbar Framework",
                Heading = title, Body = body, Buttons = buttons, Count = 2, Default = deny, Width = 330 };
            Marshal.ThrowExceptionForHR(TaskDialogIndirect(ref config, out int button, 0, 0));
            return button == allow;
        }
        finally { Marshal.FreeHGlobal(buttons); Marshal.FreeHGlobal(yes); Marshal.FreeHGlobal(no); }
    }
}
