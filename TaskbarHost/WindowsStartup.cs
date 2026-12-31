using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Diagnostics;

internal static class WindowsStartup
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "WindowsTweakingFramework";
    internal static readonly string Root = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), Name, "App");
    internal static readonly string Plugins = Path.Combine(Root, "Plugins");
    private const string Settings = @"Software\WindowsTweakingFramework";

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static bool AutomaticUpdates
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Settings);
            return key?.GetValue("AutomaticUpdates") is not 0;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Settings);
            key.SetValue("AutomaticUpdates", value ? 1 : 0);
        }
    }

    // A previous launcher may still be pinned or invoked by a plugin registration.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static string? NewerHost()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Settings);
        if (key?.GetValue("ActiveBuild") is not string id || !Guid.TryParseExact(id, "N", out _)) return null;
        var folder = Path.Combine(Root, id);
        string host = Path.Combine(folder, "TaskbarHost.exe"), dll = Path.Combine(folder, "TaskbarHost.dll");
        if (!File.Exists(host) || !File.Exists(dll)) return null;
        return Version.TryParse(FileVersionInfo.GetVersionInfo(dll).FileVersion, out var version) &&
            version > CoreRelease.Current ? host : null;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void Activate(string folder)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Settings);
        string? previous = InstalledHost;
        using var run = previous == null ? null : Registry.CurrentUser.OpenSubKey(Run, writable: true);
        if (previous != null) run!.SetValue(Name, $"\"{Path.Combine(folder, "TaskbarHost.exe")}\"");
        try { key.SetValue("ActiveBuild", Path.GetFileName(folder)); }
        catch
        {
            if (previous != null) run!.SetValue(Name, $"\"{previous}\"");
            throw;
        }
    }

    internal static string AllocatePlugin()
    {
        string restricted = Path.Combine(Plugins, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(restricted);
        try
        {
            using var tool = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { restricted, "/setintegritylevel", "(OI)(CI)L" }
            })!;
            tool.WaitForExit();
            if (tool.ExitCode != 0) throw new IOException("Cannot prepare the restricted plugin directory.");
            return restricted;
        }
        catch { Directory.Delete(restricted); throw; }
    }

    internal static bool Enabled => InstalledHost != null;

    internal static string? InstalledHost
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return null;
            using var key = Registry.CurrentUser.OpenSubKey(Run);
            return key?.GetValue(Name) is string command && IsOurs(command) && File.Exists(command[1..^1])
                ? command[1..^1] : null;
        }
    }

    private static bool IsOurs(string command) =>
        command.StartsWith($"\"{Root}\\", StringComparison.OrdinalIgnoreCase) &&
        command.EndsWith("\\TaskbarHost.exe\"", StringComparison.OrdinalIgnoreCase);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(nint owner, string text, string title, uint flags);

    // Called only at medium integrity. The runtime cannot supply a path or command line.
    internal static void Set(bool enabled, bool confirm)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        string source = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        bool installed = string.Equals(Path.GetDirectoryName(source), Root, StringComparison.OrdinalIgnoreCase);
        if (confirm)
        {
            string message = enabled switch
            {
                false => "Stop starting Windows Tweaking Framework when you sign in?",
                true when installed => "Start Windows Tweaking Framework when you sign in?",
                true => "You're running the portable version of Windows Tweaking Framework.\n\n" +
                    $"Turning on Start with Windows will copy the host to a new folder under:\n{Root}\n\n" +
                    "Windows will run that copy when you sign in. Your portable files will stay where they are.\n\n" +
                    "Turn on Start with Windows?"
            };
            if (MessageBoxW(0, message, "Start with Windows", 0x10000 | 0x100 | 0x24) != 6) return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(Run);
        if (key.GetValue(Name) is { } value && (value is not string command || !IsOurs(command)))
            throw new InvalidOperationException("The startup entry belongs to another installation.");
        if (!enabled)
        {
            key.DeleteValue(Name, false);
            return;
        }

        Directory.CreateDirectory(Plugins);
        string folder = installed ? source : Path.Combine(Root, Guid.NewGuid().ToString("N"));
        string exe = Path.Combine(folder, "TaskbarHost.exe");
        if (exe.Length + 2 > 260) throw new IOException("Startup command exceeds the Windows Run limit.");
        if (!installed) Directory.CreateDirectory(folder);
        try
        {
            if (!installed) CopyHost(source, folder);
            key.SetValue(Name, $"\"{exe}\"", RegistryValueKind.String);
        }
        catch
        {
            if (!installed) Directory.Delete(folder, true);
            throw;
        }
    }

    internal static void CopyHost(string source, string folder)
    {
        // Only ship the framework-dependent host and guard, never adjacent plugins.
        string[] files = [
            "TaskbarHost.exe", "TaskbarHost.dll", "TaskbarHost.deps.json", "TaskbarHost.runtimeconfig.json",
            "TaskbarGuard.exe", "TaskbarGuard.dll", "TaskbarGuard.deps.json", "TaskbarGuard.runtimeconfig.json",
            "TaskbarDesktop.exe", "TaskbarDesktop.dll", "TaskbarDesktop.deps.json", "TaskbarDesktop.runtimeconfig.json",
            "WindowsTweakingFramework.Core.dll", "SharpGen.Runtime.dll", "SharpGen.Runtime.COM.dll",
            "Vortice.Direct2D1.dll", "Vortice.Direct3D11.dll", "Vortice.DirectComposition.dll",
            "Vortice.DirectX.dll", "Vortice.DXGI.dll", "Vortice.Mathematics.dll"
        ];
        foreach (string file in files.Append("ExplorerTrayHook.dll"))
        {
            string path = Path.Combine(source, file);
            if (file == "ExplorerTrayHook.dll" && !File.Exists(path)) continue;
            File.Copy(path, Path.Combine(folder, file));
        }
    }
}
