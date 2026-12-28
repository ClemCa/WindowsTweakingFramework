using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace WindowsTweakingFramework.Windows;

public sealed record ShellLink(string Name, string Path, string? Target = null)
{
    public string? Logo { get; init; }
    internal string? PackageFile { get; init; }
    public string? Description { get; init; }
    public DateOnly? Installed { get; init; }
    public string Icon => Logo ?? ShellLinks.Icon(Path);
    public bool OpenFileLocation() => ShellLinks.AppAction?.Invoke("location", Path) == true;
    public bool ShowProperties() => ShellLinks.AppAction?.Invoke("properties", Path) == true;
    public bool Launch()
    {
        try
        {
            bool? launched = ShellLinks.AppAction?.Invoke("launch", Path);
            if (launched == false) return false;
            if (launched == null)
            {
                if (ShellLinks.AppAction != null && Path.StartsWith(@"shell:AppsFolder\", StringComparison.OrdinalIgnoreCase))
                    return false;
                ShellLinks.Open(Path);
            }
            ShellLinks.Launched(Path);
            return true;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException) { return false; }
    }
}

public readonly record struct StartUsage(ShellLink Link, uint Launches, long LastLaunchFileTime);

/// <summary>Start pins in layout order, with used pins ranked by recency and popularity.</summary>
public sealed class StartApps
{
    public IReadOnlyList<StartUsage> Usage { get; }
    public IReadOnlyList<ShellLink> Pinned { get; }
    public IReadOnlyList<ShellLink> Recent { get; }
    public IReadOnlyList<ShellLink> Popular { get; }

    internal StartApps(IReadOnlyList<StartUsage> usage)
    {
        Usage = usage;
        Pinned = usage.Select(p => p.Link).ToArray();
        Recent = usage.Where(p => p.LastLaunchFileTime > 0).OrderByDescending(p => p.LastLaunchFileTime)
            .Select(p => p.Link).ToArray();
        Popular = usage.Where(p => p.Launches > 0).OrderByDescending(p => p.Launches)
            .ThenByDescending(p => p.LastLaunchFileTime).Select(p => p.Link).ToArray();
    }
}

public static class ShellLinks
{
    internal static Func<CancellationToken, Task<IReadOnlyList<StartUsage>>>? UsageBroker { get; set; }
    internal static Func<string, string, bool?>? AppAction { get; set; }

    internal static void Open(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, ErrorDialog = true })?.Dispose();

    internal static bool IsProgramShortcut(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".lnk" or ".url" or ".appref-ms";
    public static string Icon(string parsingName) => "shell-icon:" + parsingName;

    /// <summary>Shortcuts from the current user's and shared Start menu Programs folders.</summary>
    public static IReadOnlyList<ShellLink> Programs()
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        return new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms }
            .Select(Environment.GetFolderPath)
            .Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", options))
            .Where(IsProgramShortcut)
            .Select(path => new ShellLink(Path.GetFileNameWithoutExtension(path), path))
            .Concat(Packages)
            .OrderBy(link => link.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static readonly string StartState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState");
    private static readonly string Taskbar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
    private static readonly Lock Gate = new();
    internal static volatile ShellLink[] Packages = [];
    private static readonly Dictionary<string, string> Targets = new(StringComparer.OrdinalIgnoreCase);
    private static Task<ShellLink[]?>? export;
    private static DateTime stamp;
    private static long lastExport;
    private static readonly StartHistory Usage = new(LocalSettings.Store);
    private static event Action? Launch;

    internal static void Launched(string path)
    {
        if (!Usage.Record(path)) return;
        Launch?.Invoke();
    }

    public static async Task<StartApps> StartAsync(CancellationToken token = default) =>
        new(await StartUsageAsync(token).ConfigureAwait(false));

    public static async Task<IReadOnlyList<ShellLink>> RecentStartAsync(int count = 5, CancellationToken token = default) =>
        (await StartAsync(token).ConfigureAwait(false)).Recent.Take(count).ToArray();

    /// <summary>Start pins in layout order. Unknown counts and timestamps are zero.</summary>
    public static async Task<IReadOnlyList<StartUsage>> StartUsageAsync(CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows()) return [];
        if (UsageBroker is { } broker)
        {
            try { return await Usage.MergeAsync(await broker(token).ConfigureAwait(false)).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException) { return []; }
        }
        Task<ShellLink[]?> pending;
        var modified = File.GetLastWriteTimeUtc(Path.Combine(StartState, "start2.bin"));
        lock (Gate)
        {
            // Explorer may return an empty layout during sign-in.
            if (export == null || stamp != modified || (export.IsFaulted || export.IsCompletedSuccessfully && export.Result is not { Length: > 0 }) &&
                Stopwatch.GetElapsedTime(lastExport) >= TimeSpan.FromSeconds(30))
            {
                stamp = modified;
                lastExport = Stopwatch.GetTimestamp();
                export = Task.Run(ExportAsync);
            }
            pending = export;
        }
        var pins = await pending.WaitAsync(token).ConfigureAwait(false) ?? [];
        if (pins.Length == 0) return [];
        var launches = History(pins);
        var result = pins.DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase).Select(pin =>
        {
            var history = launches.GetValueOrDefault(pin.Target ?? pin.Path);
            return new StartUsage(pin, history.Count, history.Time);
        }).ToArray();
        return await Usage.MergeAsync(result).ConfigureAwait(false);
    }

    // Export once per Start layout, shared across screens. No user paths interpolated into script.
    private static async Task<ShellLink[]?> ExportAsync()
    {
        var file = Path.Combine(LocalSettings.DirectoryPath, $"{Guid.NewGuid():N}.json");
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", """
                $ErrorActionPreference='Stop'
                [Console]::OutputEncoding=[Text.Encoding]::UTF8
                $apps=@{}
                $folder=(New-Object -ComObject Shell.Application).NameSpace('shell:AppsFolder')
                Get-StartApps | ForEach-Object {
                    $apps[$_.AppID]=$_.Name
                    if ($_.AppID -match '^[\w.-]+![\w.-]+$') {
                        $logo=''
                        try {
                            $item=$folder.ParseName($_.AppID)
                            $root=$item.ExtendedProperty('System.AppUserModel.PackageInstallPath')
                            $asset=$item.ExtendedProperty('System.Tile.SmallLogoPath')
                            if ($root -and $asset) { $logo=Join-Path $root $asset }
                        } catch {}
                        "app`t" + $_.AppID + "`t" + $_.Name + "`t" + $logo
                    }
                }
                try { Export-StartLayout -Path $env:WTF_LAYOUT } catch { exit 0 }
                $shell=New-Object -ComObject WScript.Shell
                $manager=try { [Windows.Management.Deployment.PackageManager,Windows.Management.Deployment,ContentType=WindowsRuntime]::new() } catch { $null }
                function Clean($value) { ([string]$value -replace '\s+', ' ').Trim() }
                $pins=(Get-Content -Raw -Encoding UTF8 $env:WTF_LAYOUT | ConvertFrom-Json).pinnedList
                foreach ($pin in $pins) {
                    if ($pin.desktopAppLink) {
                        $path=[Environment]::ExpandEnvironmentVariables($pin.desktopAppLink)
                        $shortcut=try { $shell.CreateShortcut($path) } catch { $null }
                        "link`t" + $path + "`t" + $shortcut.TargetPath + "`t" + (Clean $shortcut.Description)
                    }
                    else {
                        $id=if ($pin.packagedAppId) { $pin.packagedAppId } else { $pin.desktopAppId }
                        if ($id -and $apps.ContainsKey($id)) {
                            $logo=''
                            $exe=''
                            $date=''
                            $description=''
                            try {
                                $item=$folder.ParseName($id)
                                $root=$item.ExtendedProperty('System.AppUserModel.PackageInstallPath')
                                $asset=$item.ExtendedProperty('System.Tile.SmallLogoPath')
                                if ($root -and $asset) { $logo=Join-Path $root $asset }
                                if ($root) {
                                    $xml=[xml](Get-Content -Raw -LiteralPath (Join-Path $root 'AppxManifest.xml'))
                                    $app=$xml.Package.Applications.Application | Where-Object { $_.Id -eq $id.Split('!')[1] } | Select-Object -First 1
                                    if ($app.Executable) { $exe=Join-Path $root $app.Executable }
                                    $package=$manager.FindPackageForUser('', $item.ExtendedProperty('System.AppUserModel.PackageFullName'))
                                    $date=$package.InstalledDate.LocalDateTime.ToString('yyyy-MM-dd')
                                    $description=Clean $package.Description
                                }
                            } catch {}
                            "pin`t" + $id + "`t" + (Clean $apps[$id]) + "`t" + $logo + "`t" + $exe + "`t" + $date + "`t" + $description
                        }
                    }
                }
                """ }
        };
        info.Environment["WTF_LAYOUT"] = file;
        try
        {
            Directory.CreateDirectory(LocalSettings.DirectoryPath);
            using var process = Process.Start(info)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var output = process.StandardOutput.ReadToEndAsync();
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                return null;
            }
            if (process.ExitCode != 0) return null;
            List<ShellLink> pins = [], packages = [];
            Dictionary<string, string> targets = new(StringComparer.OrdinalIgnoreCase);
            foreach (string line in (await output.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.TrimEnd('\r').Split('\t', 3) is not [var kind, var path, var value]) continue;
                if (kind == "link" && File.Exists(path))
                {
                    var fields = value.Split('\t', 2);
                    pins.Add(new(Path.GetFileNameWithoutExtension(path), path)
                        { Description = Description(fields.ElementAtOrDefault(1), fields[0]) });
                    if (fields[0].Length > 0) targets[path] = fields[0];
                }
                else if (kind is "app" or "pin")
                {
                    var fields = value.Split('\t', 5);
                    (kind == "app" ? packages : pins).Add(new(fields[0], @"shell:AppsFolder\" + path, path)
                        { Logo = fields.Length > 1 ? PackageLogo(fields[1]) : null,
                          PackageFile = fields.ElementAtOrDefault(2),
                          Installed = DateOnly.TryParseExact(fields.ElementAtOrDefault(3), "yyyy-MM-dd",
                              System.Globalization.CultureInfo.InvariantCulture, default, out var date) ? date : null,
                          Description = Description(fields.ElementAtOrDefault(4), fields.ElementAtOrDefault(2)) });
                }
            }
            Packages = [.. packages];
            lock (Gate)
            {
                Targets.Clear();
                foreach (var pair in targets) Targets.Add(pair.Key, pair.Value);
            }
            return [.. pins];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
        finally { try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    private static string? Description(string? text, string? file)
    {
        if (!string.IsNullOrWhiteSpace(text) && !text.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
            return text[..Math.Min(256, text.Length)];
        if (file is not { Length: > 3 } || file[1] != ':' || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return null;
        try { return FileVersionInfo.GetVersionInfo(file).FileDescription; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
    }

    private static string? PackageLogo(string asset)
    {
        if (!asset.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var suffix in new[] { ".targetsize-48_altform-unplated", ".targetsize-48", ".scale-200", "" })
        {
            string path = asset[..^4] + suffix + ".png";
            if (File.Exists(path)) return path;
        }
        return null;
    }

    public static IReadOnlyList<ShellLink> TaskbarPins()
    {
        if (!OperatingSystem.IsWindows() || !Directory.Exists(Taskbar)) return [];
        var type = Type.GetTypeFromProgID("WScript.Shell");
        if (type == null) return [];
        dynamic shell = Activator.CreateInstance(type)!;
        List<ShellLink> result = [];
        try
        {
            foreach (var path in Directory.EnumerateFiles(Taskbar, "*.lnk"))
            {
                try
                {
                    dynamic link = shell.CreateShortcut(path);
                    try { result.Add(new(Path.GetFileNameWithoutExtension(path), path, (string)link.TargetPath)); }
                    finally { Marshal.ReleaseComObject(link); }
                }
                catch (COMException) { }
            }
        }
        finally { Marshal.ReleaseComObject(shell); }
        return result;
    }

    private const string Assist = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist";

    // UserAssist is optional and undocumented. Only consume known Windows 10/11 records.
    private static Dictionary<string, (uint Count, long Time)> History(ShellLink[] pins)
    {
        Dictionary<string, (uint Count, long Time)> times = new(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return times;
        var folders = new[]
        {
            (Environment.SpecialFolder.Programs, "{A77F5D77-2E2B-44C3-A6A2-ABA601054A51}"),
            (Environment.SpecialFolder.CommonPrograms, "{0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8}"),
            (Environment.SpecialFolder.StartMenu, "{625B53C3-AB48-4EC1-BA1F-A1EF4146FC19}"),
            (Environment.SpecialFolder.CommonStartMenu, "{A4115719-D62E-491D-AA7C-E74B8BE3B067}")
        };
        // Query only names corresponding to actual pins. UserAssist names are ROT13.
        Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase);
        foreach (var pin in pins)
        {
            var path = pin.Target ?? pin.Path;
            names[path] = path;
            if (pin.Target != null) continue;
            lock (Gate)
                if (Targets.TryGetValue(path, out var target)) names.TryAdd(target, path);
            foreach (var (folder, id) in folders)
            {
                string prefix = Environment.GetFolderPath(folder) + '\\';
                if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) names[id + "\\" + path[prefix.Length..]] = path;
            }
        }
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Assist);
            if (root == null) return times;
            foreach (var group in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(group + @"\Count");
                if (key == null) continue;
                foreach (var (name, path) in names)
                    if (key.GetValue(Rot13(name)) is byte[] { Length: 72 } record)
                    {
                        var previous = times.GetValueOrDefault(path);
                        times[path] = (Math.Max(BitConverter.ToUInt32(record, 4), previous.Count),
                            Math.Max(BitConverter.ToInt64(record, 60), previous.Time));
                    }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return times;
    }

    private static string Rot13(string name) => string.Create(name.Length, name, static (span, text) =>
    {
        for (int i = 0; i < span.Length; i++)
            span[i] = text[i] switch
            {
                >= 'a' and <= 'm' or >= 'A' and <= 'M' => (char)(text[i] + 13),
                >= 'n' and <= 'z' or >= 'N' and <= 'Z' => (char)(text[i] - 13),
                _ => text[i]
            };
    });

    /// <summary>Completes on a shell launch or pin edit. No idle polling.</summary>
    public static async Task WaitForChangeAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) { await Task.Delay(Timeout.Infinite, token); return; }
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancel = token.Register(() => changed.TrySetCanceled(token));
        using var signal = new AutoResetEvent(false);
        var wait = ThreadPool.RegisterWaitForSingleObject(signal, (_, _) => changed.TrySetResult(), null, -1, true);
        void Notify() => changed.TrySetResult();
        FileSystemWatcher? Watch(string folder, string filter)
        {
            if (!Directory.Exists(folder)) return null;
            var watcher = new FileSystemWatcher(folder, filter);
            void Dirty(object sender, FileSystemEventArgs args) => changed.TrySetResult();
            watcher.Changed += Dirty;
            watcher.Created += Dirty;
            watcher.Deleted += Dirty;
            watcher.Renamed += Dirty;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        try
        {
            Launch += Notify;
            using var key = Registry.CurrentUser.OpenSubKey(Assist);
            using var start = Watch(StartState, "start*.bin");
            using var bar = Watch(Taskbar, "*.lnk");
            if (key != null) RegNotifyChangeKeyValue(key.Handle, true, 0x10000005, signal.SafeWaitHandle, true);
            await changed.Task.ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            await changed.Task.ConfigureAwait(false);
        }
        finally { Launch -= Notify; wait.Unregister(null); }
    }

    [DllImport("advapi32")]
    private static extern int RegNotifyChangeKeyValue(Microsoft.Win32.SafeHandles.SafeRegistryHandle key, bool subtree,
        uint flags, Microsoft.Win32.SafeHandles.SafeWaitHandle signal, bool async);
}
