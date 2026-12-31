using Microsoft.Win32;
using System.Runtime.InteropServices;
using WindowsTweakingFramework;

internal static class CliInstallation
{
    private static readonly string DirectoryPath = Path.Combine(Path.GetDirectoryName(WindowsStartup.Root)!, "bin");
    private static readonly string Executable = Path.Combine(DirectoryPath, "wtf.exe");
    private static readonly string Bundle = Path.Combine(AppContext.BaseDirectory, "wtf.exe");

    internal static string AppendPath(string path, string folder)
    {
        foreach (var entry in path.Split(';'))
        {
            string expanded = Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));
            if (Path.TrimEndingDirectorySeparator(expanded).Equals(folder, StringComparison.OrdinalIgnoreCase))
                return path;
        }
        return path.Length == 0 || path.EndsWith(';') ? path + folder : path + ";" + folder;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static CliStatus Status
    {
        get
        {
            if (!File.Exists(Executable)) return File.Exists(Bundle) ? CliStatus.Available : CliStatus.Missing;
            using var key = Registry.CurrentUser.OpenSubKey("Environment");
            string path = key?.GetValue("Path") as string ?? "";
            return AppendPath(path, DirectoryPath) == path ? CliStatus.OnPath : CliStatus.Available;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeoutW(nint window, uint message, nuint wParam, string lParam,
        uint flags, uint timeout, out nuint result);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static async Task<string> AddAsync(CancellationToken token)
    {
        bool download = Status == CliStatus.Missing;
        if (!new HostDialog("Add wtf to your user PATH?",
            download ? "Download the signed framework archive and install only wtf.exe." :
                "Use the framework CLI from new terminals.", "Cancel", "Add to PATH")
            { DetailsHeading = "Folder added to PATH", Details = DirectoryPath }.Show(token)) return "";

        if (!File.Exists(Executable))
        {
            Directory.CreateDirectory(DirectoryPath);
            string temp = Path.Combine(DirectoryPath, Path.GetRandomFileName());
            try
            {
                if (download)
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromMinutes(10));
                    var release = await CoreRelease.LatestAsync(timeout.Token, includeCurrent: true);
                    if (release == null) return "No compatible CLI release available.";
                    try { await release.DownloadCliAsync(temp, timeout.Token); }
                    catch (FileNotFoundException) { return "The latest release has no CLI."; }
                }
                else File.Copy(Bundle, temp);
                token.ThrowIfCancellationRequested();
                File.Move(temp, Executable);
            }
            finally { File.Delete(temp); }
        }

        token.ThrowIfCancellationRequested();
        using var key = Registry.CurrentUser.CreateSubKey("Environment");
        var value = key.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        var kind = value == null ? RegistryValueKind.ExpandString : key.GetValueKind("Path");
        if (kind is not (RegistryValueKind.String or RegistryValueKind.ExpandString))
            return "Unexpected user PATH format.";
        string path = (string?)value ?? "";
        string updated = AppendPath(path, DirectoryPath);
        if (updated != path)
        {
            key.SetValue("Path", updated, kind);
            // WM_SETTINGCHANGE lets Explorer propagate the new PATH to future processes.
            SendMessageTimeoutW(0xffff, 0x1a, 0, "Environment", 2, 1000, out _);
        }
        return "";
    }

    internal static void RefreshBundle(string folder)
    {
        string source = Path.Combine(folder, "wtf.exe");
        if (!File.Exists(Executable) || !File.Exists(source)) return;
        string temp = Path.Combine(DirectoryPath, Path.GetRandomFileName());
        try
        {
            File.Copy(source, temp);
            File.Move(temp, Executable, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
