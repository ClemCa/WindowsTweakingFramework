using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace WindowsTaskbarFramework.Core.Windows;

/// <summary>Physical desktop coordinates. Id is the Windows display device name for this session.</summary>
public sealed record DisplayInfo(string Id, int X, int Y, int Width, int Height, float Scale, bool Primary);

public sealed record ApplicationWindow(nint Handle, uint ProcessId, string Title, string? MonitorId, bool Minimized)
{
    /// <summary>Windows may deny foreground activation. Stale handles are ignored.</summary>
    public bool Activate() => DesktopNative.Activate(this);
    public bool Toggle() => DesktopNative.Activate(this, toggle: true);
    public string? Executable => DesktopNative.Executable(ProcessId);
}

internal static class DesktopNative
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    internal static Dictionary<nint, DisplayInfo> Displays()
    {
        Dictionary<nint, DisplayInfo> displays = [];
        bool ok = EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(monitor, ref info)) return false;
            float scale = GetDpiForMonitor(monitor, 0, out var dpi, out _) == 0 ? dpi / 96f : 1;
            displays[monitor] = new(info.Name, info.Left, info.Top, info.Right - info.Left,
                info.Bottom - info.Top, scale, (info.Flags & 1) != 0);
            return true;
        }, 0);
        if (!ok) throw new Win32Exception();
        return displays;
    }

    internal static nint PointerMonitor() => GetCursorPos(out var point) ? MonitorFromPoint(point, 0) : 0;

    internal static bool Fullscreen(nint hwnd, DisplayInfo display)
    {
        if (hwnd == 0 || hwnd == GetShellWindow() || IsIconic(hwnd) || !IsWindowVisible(hwnd)) return false;
        var type = new StringBuilder(64);
        GetClassNameW(hwnd, type, type.Capacity);
        if (type.ToString() is "WorkerW" or "Progman" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return false;
        // Client bounds exclude the invisible resize border on maximized windows.
        long origin = 0;
        return GetClientRect(hwnd, out var rect) && ClientToScreen(hwnd, ref origin) &&
            (int)origin <= display.X && (int)(origin >> 32) <= display.Y &&
            (int)origin + rect.Right >= display.X + display.Width &&
            (int)(origin >> 32) + rect.Bottom >= display.Y + display.Height;
    }

    internal static IReadOnlyList<ApplicationWindow> Applications(Dictionary<nint, DisplayInfo> displays)
    {
        List<ApplicationWindow> windows = [];
        if (!EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd) || hwnd == GetShellWindow()) return true;
            int style = GetWindowLongW(hwnd, -20);
            // Exclude tool windows, owned popups and windows cloaked on other virtual desktops.
            if ((style & 0x40000) == 0 && ((style & 0x08000080) != 0 || GetWindow(hwnd, 4) != 0)) return true;
            if (DwmGetWindowAttribute(hwnd, 14, out var cloaked, 4) == 0 && cloaked != 0) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == Environment.ProcessId || pid == 0) return true;
            var text = new StringBuilder(512);
            if (GetWindowTextW(hwnd, text, text.Capacity) == 0) return true;
            windows.Add(new(hwnd, pid, text.ToString(), displays.GetValueOrDefault(MonitorFromWindow(hwnd, 2))?.Id,
                IsIconic(hwnd)));
            return true;
        }, 0)) throw new Win32Exception();
        return windows.AsReadOnly();
    }

    internal static string? Executable(uint pid)
    {
        using var process = OpenProcess(0x1000, false, pid);
        if (process.IsInvalid) return null;
        var path = new StringBuilder(1024);
        int size = path.Capacity;
        return QueryFullProcessImageNameW(process, 0, path, ref size) ? path.ToString() : null;
    }

    internal static bool Activate(ApplicationWindow window, bool toggle = false)
    {
        GetWindowThreadProcessId(window.Handle, out var pid);
        if (pid == 0 || pid != window.ProcessId) return false;
        if (toggle && GetForegroundWindow() == window.Handle) return ShowWindowAsync(window.Handle, 6);
        if (IsIconic(window.Handle)) ShowWindowAsync(window.Handle, 9);
        return SetForegroundWindow(window.Handle);
    }

    [DllImport("kernel32")] private static extern Microsoft.Win32.SafeHandles.SafeProcessHandle OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(Microsoft.Win32.SafeHandles.SafeProcessHandle process, uint flags, StringBuilder path, ref int length);

    private delegate bool MonitorCallback(nint monitor, nint dc, nint rect, nint data);
    private delegate bool WindowCallback(nint hwnd, nint data);
    internal delegate void WinEvent(nint hook, uint type, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorCallback callback, nint data);
    [DllImport("user32", SetLastError = true)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("user32")] private static extern bool GetCursorPos(out long point);
    [DllImport("user32")] private static extern nint MonitorFromPoint(long point, uint flags);
    [DllImport("user32")] internal static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32")] internal static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] private static extern bool GetClientRect(nint hwnd, out Rect rect);
    [DllImport("user32")] private static extern bool ClientToScreen(nint hwnd, ref long point);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassNameW(nint hwnd, StringBuilder name, int count);
    [DllImport("user32", SetLastError = true)] private static extern bool EnumWindows(WindowCallback callback, nint data);
    [DllImport("user32")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32")] private static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetWindowTextW(nint hwnd, StringBuilder text, int length);
    [DllImport("user32")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] internal static extern nint SetWinEventHook(uint first, uint last, nint module, WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32")] internal static extern bool UnhookWinEvent(nint hook);
}
