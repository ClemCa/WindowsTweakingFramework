using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using WindowsTweakingFramework.Rendering;

// Owned by the supervisor's shell message loop. Discovery never runs on a screen thread.
internal sealed class ExplorerIntegration : IDisposable
{
    internal readonly record struct CodeViewId(Guid Guid, int Age);
    internal readonly record struct Build(CodeViewId Taskbar, CodeViewId View)
    {
        // Keep verified combinations together: Windows services the two components independently.
        private static readonly Build[] Supported =
        [
            new(new(new("786A3A16-1D8F-A48D-74B7-D7EE48508A9D"), 1),
                new(new("F0063490-8704-4EE4-AF8D-328EDFB47BC5"), 1))
        ];

        internal bool Recognized => Supported.Contains(this);
    }

    internal sealed record Session(int Pid, long Started, nint Tray, Build Modules);

    private readonly NativeWindow.Procedure procedure;
    private readonly Func<Session?> inspect;
    private readonly Action<string> report;
    private readonly Func<Session, bool> isCurrent;
    private readonly TaskbarVisibility visibility;
    private readonly nint listener;
    private readonly Lock gate = new();
    private int generation;
    private long lastFailure;
    private bool running, disposed;
    private Session? current;

    internal ExplorerIntegration(Func<Session?> inspect, Func<Session, bool> isCurrent, Action<string> report,
        Func<Session, nint, IDisposable?> keepVisible)
    {
        this.inspect = inspect;
        this.isCurrent = isCurrent;
        this.report = report;
        visibility = new(keepVisible, report);
        procedure = OnMessage;
        listener = NativeWindow.Create(0, 0, procedure);
        Refresh();
    }

    internal static ExplorerIntegration? Start(ExplorerTrayHook hook)
    {
        try { return new(Inspect, IsCurrent, message => Program.Log("explorer", message), hook.TryKeepVisible); }
        catch (Exception e) { Program.Log("explorer", e.Message); return null; }
    }

    private nint OnMessage(nint hwnd, uint message, nuint w, nint l, nuint id, nuint extra)
    {
        if (message != 0 && message == AppBar.TaskbarCreated) Refresh();
        else if (message == 0x007E) visibility.Reset(); // WM_DISPLAYCHANGE
        if (message == 0x0010) return 0; // WM_CLOSE
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    internal void Refresh(bool onDemand = false)
    {
        visibility.Reset();
        lock (gate)
        {
            if (disposed) return;
            if (onDemand && (running || lastFailure != 0 &&
                Stopwatch.GetElapsedTime(lastFailure) < TimeSpan.FromSeconds(10))) return;
            current = null;
            generation++;
            if (running) return;
            running = true;
            _ = Task.Run(DiscoverAsync);
        }
    }

    internal IDisposable? TryKeepVisible(nint monitor)
    {
        var session = Current;
        if (session == null)
        {
            // Explorer may finish loading after the startup retries or restart without a broadcast.
            Refresh(onDemand: true);
            return null;
        }
        return session.Modules.Recognized ? visibility.TryKeepVisible(session, monitor) : null;
    }

    private async Task DiscoverAsync()
    {
        while (true)
        {
            int version;
            lock (gate)
            {
                if (disposed) return;
                version = generation;
            }

            Session? result = null;
            string status;
            try
            {
                // TaskbarCreated can precede the loading of the XAML view.
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    if (attempt != 0) await Task.Delay(250 << attempt).ConfigureAwait(false);
                    lock (gate) if (disposed || generation != version) break;
                    result = inspect();
                    if (result != null) break;
                }
                status = result == null ? "Taskbar unavailable" : result.Modules.Recognized
                    ? "Supported Explorer taskbar detected."
                    : "Unsupported Explorer taskbar. Explorer controls auto-hide independently.";
            }
            catch (Exception e)
            {
                result = null;
                status = $"Discovery unavailable: {e.Message}";
            }

            lock (gate)
            {
                if (disposed) return;
                if (generation != version) continue;
                current = result;
                lastFailure = result == null ? Stopwatch.GetTimestamp() : 0;
                running = false;
            }
            report(status);
            return;
        }
    }

    internal Session? Current
    {
        get
        {
            Session? snapshot;
            lock (gate) snapshot = current;
            if (snapshot == null || !isCurrent(snapshot)) return null;
            lock (gate) return ReferenceEquals(snapshot, current) ? snapshot : null;
        }
    }

    private static bool IsCurrent(Session session)
    {
        if (Owner(session.Tray) != session.Pid || FindWindowW("Shell_TrayWnd", null) != session.Tray) return false;
        try
        {
            using var shell = Process.GetProcessById(session.Pid);
            return shell.StartTime.ToFileTimeUtc() == session.Started;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    private static Session? Inspect()
    {
        var tray = FindWindowW("Shell_TrayWnd", null);
        int pid = Owner(tray);
        if (pid == 0) return null;
        using var shell = Process.GetProcessById(pid);
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.Equals(shell.MainModule?.FileName, Path.Combine(windows, "explorer.exe"),
            StringComparison.OrdinalIgnoreCase)) return null;
        var taskbar = Path.Combine(Environment.SystemDirectory, "Taskbar.dll");
        var view = Path.Combine(windows, "SystemApps", "MicrosoftWindows.Client.Core_cw5n1h2txyewy", "Taskbar.View.dll");
        CodeViewId? native = null, xaml = null;
        foreach (ProcessModule module in shell.Modules)
        {
            if (module.FileName.Equals(taskbar, StringComparison.OrdinalIgnoreCase)) native = ReadCodeViewId(taskbar);
            if (module.FileName.Equals(view, StringComparison.OrdinalIgnoreCase)) xaml = ReadCodeViewId(view);
        }
        if (native == null || xaml == null || shell.HasExited || Owner(tray) != pid) return null;
        return new(pid, shell.StartTime.ToFileTimeUtc(), tray, new(native.Value, xaml.Value));
    }

    private static CodeViewId? ReadCodeViewId(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var image = new PEReader(file);
        if (image.PEHeaders.CoffHeader.Machine != Machine.Amd64) return null;
        foreach (var entry in image.ReadDebugDirectory())
        {
            if (entry.Type != DebugDirectoryEntryType.CodeView) continue;
            var data = image.ReadCodeViewDebugDirectoryData(entry);
            if (data.Guid != Guid.Empty && data.Age > 0 &&
                Path.GetFileName(data.Path).Equals(Path.GetFileNameWithoutExtension(path) + ".pdb",
                    StringComparison.OrdinalIgnoreCase)) return new(data.Guid, data.Age);
        }
        return null;
    }

    private static int Owner(nint tray)
    {
        if (tray == 0 || GetWindowThreadProcessId(tray, out int pid) == 0 ||
            GetWindowThreadProcessId(GetShellWindow(), out int shell) == 0 || shell != pid) return 0;
        return pid;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            current = null;
        }
        visibility.Reset();
        NativeWindow.DestroyWindow(listener);
        GC.KeepAlive(procedure);
    }

    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string name, string? title);
}
