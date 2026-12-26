using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace WindowsTaskbarFramework.Windows;

public sealed record ShellLink(string Name, string Path, string? Target = null)
{
    public string Icon => ShellLinks.Icon(Path);
    public bool Launch()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path) { UseShellExecute = true })?.Dispose();
            ShellLinks.Launched(Path);
            return true;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}

public readonly record struct StartUsage(ShellLink Link, uint Launches, long LastLaunchFileTime);

public static class ShellLinks
{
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
            .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".lnk" or ".url" or ".appref-ms")
            .Select(path => new ShellLink(Path.GetFileNameWithoutExtension(path), path))
            .OrderBy(link => link.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    private static readonly string StartState = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        @"Packages\Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy\LocalState");
    private static readonly string Taskbar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
    private static readonly Lock Gate = new();
    private static Task<ShellLink[]?>? export;
    private static DateTime stamp;
    private static long lastExport;
    private static readonly Dictionary<string, (uint Count, long Time)> Session = new(StringComparer.OrdinalIgnoreCase);
    private static event Action? Launch;

    internal static void Launched(string path)
    {
        lock (Gate)
        {
            if (export is not { IsCompletedSuccessfully: true } || export.Result is not { } pins ||
                !pins.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase))) return;
            Session[path] = (Session.GetValueOrDefault(path).Count + 1, DateTime.UtcNow.ToFileTimeUtc());
        }
        Launch?.Invoke();
    }

    public static async Task<IReadOnlyList<ShellLink>> RecentStartAsync(int count = 5, CancellationToken token = default) =>
        (await StartUsageAsync(token).ConfigureAwait(false)).OrderByDescending(p => p.LastLaunchFileTime)
            .Take(count).Select(p => p.Link).ToArray();

    /// <summary>Start pins in layout order. Unknown counts and timestamps are zero.</summary>
    public static async Task<IReadOnlyList<StartUsage>> StartUsageAsync(CancellationToken token = default)
    {
        if (!OperatingSystem.IsWindows()) return [];
        Task<ShellLink[]?> pending;
        var modified = File.GetLastWriteTimeUtc(Path.Combine(StartState, "start2.bin"));
        lock (Gate)
        {
            // An empty layout is valid. Retry a failed export on demand, with a
            // cooldown so unrelated shell activity can't repeatedly spawn PowerShell.
            if (export == null || stamp != modified || (export.IsFaulted || export.IsCompletedSuccessfully && export.Result == null) &&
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
        List<StartUsage> result = [];
        lock (Gate)
        {
            foreach (var pin in pins.DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase))
            {
                var history = launches.GetValueOrDefault(pin.Target ?? pin.Path);
                var local = Session.GetValueOrDefault(pin.Path);
                // Windows may record a framework launch later. Use a floor, never sum both.
                uint count = Math.Max(local.Count, history.Count);
                Session[pin.Path] = (count, local.Time);
                result.Add(new(pin, count, Math.Max(local.Time, history.Time)));
            }
        }
        return result;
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
                Export-StartLayout -Path $env:WTF_LAYOUT
                $apps=@{}
                Get-StartApps | ForEach-Object { $apps[$_.AppID]=$_.Name }
                $pins=(Get-Content -Raw -Encoding UTF8 $env:WTF_LAYOUT | ConvertFrom-Json).pinnedList
                foreach ($pin in $pins) {
                    if ($pin.desktopAppLink) { $pin.desktopAppLink }
                    else {
                        $id=if ($pin.packagedAppId) { $pin.packagedAppId } else { $pin.desktopAppId }
                        if ($id) { $id + "`t" + $apps[$id] }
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
            List<ShellLink> pins = [];
            foreach (string line in (await output.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.TrimEnd('\r').Split('\t', 2);
                if (parts.Length == 2)
                    pins.Add(new(parts[1].Length > 0 ? parts[1] : parts[0], @"shell:AppsFolder\" + parts[0], parts[0]));
                else
                {
                    string path = Environment.ExpandEnvironmentVariables(parts[0]);
                    if (File.Exists(path)) pins.Add(new(Path.GetFileNameWithoutExtension(path), path));
                }
            }
            return [.. pins];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return null; }
        finally { try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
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
        Dictionary<string, string> names = [];
        foreach (var pin in pins)
        {
            var path = pin.Target ?? pin.Path;
            names[path] = path;
            if (pin.Target != null) continue;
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
