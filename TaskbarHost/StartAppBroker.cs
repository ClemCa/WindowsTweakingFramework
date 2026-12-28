using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using WindowsTweakingFramework.Windows;

[System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
internal sealed class StartAppBroker(GuardChannel usage, GuardChannel launch)
{
    private const string AppsFolder = @"shell:AppsFolder\";
    private const int MaxPathLength = 32767;
    private static readonly JsonSerializerOptions UsageJson = new() { IgnoreReadOnlyProperties = true };
    private sealed record Snapshot(StartUsage[] Pins, ShellLink[] Packages);
    private static readonly Regex PackagedId = new(
        @"\A[A-Za-z0-9][A-Za-z0-9.-]*_[A-Za-z0-9]{13}![A-Za-z0-9][A-Za-z0-9.-]*\z");

    internal static string UsageChannel(string channel) => "start-usage." + channel;
    internal static string LaunchChannel(string channel) => "start-launch." + channel;

    internal async Task<IReadOnlyList<StartUsage>> ReadUsageAsync(CancellationToken token)
    {
        string reply = await usage.RequestAsync("usage", token).WaitAsync(token).ConfigureAwait(false);
        try
        {
            var snapshot = JsonSerializer.Deserialize<Snapshot>(reply, UsageJson) ??
                throw new IOException("Invalid Start usage response.");
            ShellLinks.Packages = snapshot.Packages;
            return snapshot.Pins;
        }
        catch (JsonException e) { throw new IOException("Invalid Start usage response.", e); }
    }

    internal bool? Invoke(string action, string path)
    {
        if (path.Length is 0 or > MaxPathLength) return false;
        try
        {
            return launch.RequestAsync(action + "\n" + path).GetAwaiter().GetResult() switch
            {
                "ok" => true,
                "" => null, // Not a brokered item. The caller can open it at its own integrity.
                _ => false
            };
        }
        catch (IOException) { return false; }
    }

    internal static async Task<string> HandleAsync(string request, CancellationToken token, bool launch)
    {
        if (!launch && request == "usage")
        {
            var pins = await ShellLinks.StartUsageAsync(token).ConfigureAwait(false);
            var snapshot = new Snapshot([.. pins], ShellLinks.Packages);
            var json = JsonSerializer.Serialize(snapshot, UsageJson);
            return System.Text.Encoding.UTF8.GetByteCount(json) <= 128 * 1024
                ? json : JsonSerializer.Serialize(snapshot with { Packages = [] }, UsageJson);
        }
        if (!launch || request.Split('\n', 2) is not [var action, var path] ||
            action is not ("launch" or "location" or "properties"))
            throw new InvalidDataException("Unknown Start app request.");
        try { return await InvokeInstalledAsync(action, path, token).ConfigureAwait(false) ? "ok" : ""; }
        catch (System.ComponentModel.Win32Exception) when (action == "launch")
        {
            // Windows already handled the error or the user cancelled. Never retry the same launch.
            return "failed";
        }
    }

    private static async Task<bool> InvokeInstalledAsync(string action, string path, CancellationToken token)
    {
        if (path.Length is 0 or > MaxPathLength || path.Any(char.IsControl)) return false;
        bool packaged = path.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase);
        if (!packaged && !ShellLinks.IsProgramShortcut(path)) return false;

        static bool Matches(ShellLink entry, string path) =>
            string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase);
        ShellLink? known = packaged && action != "launch" ? null :
            ShellLinks.Programs().FirstOrDefault(entry => Matches(entry, path));
        if (!packaged && known == null)
            known = ShellLinks.TaskbarPins().FirstOrDefault(entry => Matches(entry, path));
        if (known == null)
        {
            // A click must not wait for a cold, failed or newly invalidated PowerShell export.
            // The export can finish in the background, but a rejected click must never launch later.
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                var pins = await ShellLinks.StartUsageAsync(timeout.Token).ConfigureAwait(false);
                known = pins.Select(pin => pin.Link).FirstOrDefault(entry => Matches(entry, path));
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return false; }
        }
        if (known == null) return false;
        token.ThrowIfCancellationRequested();

        if (packaged)
        {
            // The exporter checked this exact shell item against Get-StartApps.
            if (known.Target == null || !known.Path.Equals(AppsFolder + known.Target, StringComparison.OrdinalIgnoreCase))
                return false;
            if (action == "launch")
            {
                ShellLinks.Open(known.Path);
                return true;
            }
            if (!PackagedId.IsMatch(known.Target) || !HasInstalledPackage(known.Target[..known.Target.IndexOf('!')]) ||
                known.PackageFile is not { Length: > 3 } file || file[1] != ':' || file[2] != '\\' ||
                !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(file)) return false;
            return Inspect(action, file);
        }

        using var shortcut = StartAppFile.Open(known.Path);
        if (shortcut == null) return false;
        if (action == "launch")
        {
            ShellLinks.Open(shortcut.Path);
            return true;
        }
        if (!shortcut.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return Inspect(action, shortcut.Path);
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) return false;
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic link = shell.CreateShortcut(shortcut.Path);
            try
            {
                string target = Environment.ExpandEnvironmentVariables((string)link.TargetPath);
                using var file = target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? StartAppFile.Open(target) : null;
                return Inspect(action, file?.Path ?? shortcut.Path);
            }
            finally { Marshal.ReleaseComObject(link); }
        }
        finally { Marshal.ReleaseComObject(shell); }
    }

    private static bool Inspect(string action, string path)
    {
        if (action == "location")
        {
            using var explorer = Process.Start(new ProcessStartInfo(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
                { Arguments = $"/select,\"{path}\"", UseShellExecute = false });
            return explorer != null;
        }
        // Shell property sheets can run a modal loop. Keep it off the request pipe.
        var thread = new Thread(() => SHObjectProperties(0, 2, path, null)) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return true;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SHObjectProperties(nint owner, uint type, string path, string? page);

    private static bool HasInstalledPackage(string family)
    {
        const int InsufficientBuffer = 122;
        uint count = 0, characters = 0;
        return GetPackagesByPackageFamily(family, ref count, 0, ref characters, 0) == InsufficientBuffer && count > 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, nint names,
        ref uint characters, nint buffer);
}
