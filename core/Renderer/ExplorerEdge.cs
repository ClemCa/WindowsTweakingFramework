using System.Runtime.InteropServices;
using WindowsTaskbarFramework.Core.Interface;
using WindowsTaskbarFramework.Core.Windows;

namespace WindowsTaskbarFramework.Core.Renderer;

// One observer per screen. WinEvents arrive on the installing screen's message loop.
internal sealed class ExplorerEdge : IDisposable
{
    private readonly ScreenThread screen;
    private readonly DesktopNative.WinEvent observer;
    private nint hook, tray;
    private uint process;
    private bool discover = true;
    private (int X, int Y, int Right, int Bottom) display;

    internal ExplorerEdge(ScreenThread screen)
    {
        this.screen = screen;
        observer = Observe;
    }

    internal void Rediscover() => discover = true;

    private void Observe(nint source, uint type, nint hwnd, int obj, int child, uint thread, uint time)
    {
        if (source != hook || obj != 0 || child != 0 || hwnd == 0) return;
        if (hwnd != tray)
        {
            if (type is not (0x8000 or 0x8002) || !IsTray(hwnd)) return;
            discover = true;
        }
        else if (type == 0x8001) discover = true; // destroyed
        else if (type is not (0x8002 or 0x8003 or 0x800B)) return; // show, hide, location
        foreach (var window in screen.Windows) window.ScheduleMovement();
    }

    private static bool IsTray(nint hwnd)
    {
        var name = new System.Text.StringBuilder(32);
        return GetClassNameW(hwnd, name, name.Capacity) != 0 &&
            name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    private void Bind(NativeWindow.MonitorInfo monitor)
    {
        discover = false;
        display = (monitor.Left, monitor.Top, monitor.Right, monitor.Bottom);
        tray = 0;
        var primary = FindWindowExW(0, 0, "Shell_TrayWnd", null);
        GetWindowThreadProcessId(primary, out uint pid);
        if (pid != process || hook == 0)
        {
            Dispose();
            process = pid;
            if (pid != 0) hook = DesktopNative.SetWinEventHook(0x8000, 0x800B, 0, observer, pid, 0, 0);
        }
        if (pid == 0 || !AppBar.ReadAutoHide()) return;
        if ((monitor.Flags & 1) != 0) tray = primary;
        else
        {
            for (nint h = 0; (h = FindWindowExW(0, h, "Shell_SecondaryTrayWnd", null)) != 0;)
            {
                if (!GetWindowRect(h, out var r) || !Measure(monitor, r).HasValue) continue;
                tray = h;
                break;
            }
        }
    }

    internal int Depth(NativeWindow.MonitorInfo monitor, Edge edge)
    {
        if (discover || display != (monitor.Left, monitor.Top, monitor.Right, monitor.Bottom)) Bind(monitor);
        if (tray == 0 || !IsWindowVisible(tray) || !GetWindowRect(tray, out var r)) return 0;
        return Measure(monitor, r) is { } position && position.Side == edge ? position.Pixels : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal record struct Bounds(int Left, int Top, int Right, int Bottom);

    // Hidden secondary trays can sit entirely outside the monitor, so MonitorFromWindow
    // may identify an adjacent display. Match the long axis and the moving outer edge.
    internal static (Edge Side, int Pixels)? Measure(NativeWindow.MonitorInfo m, Bounds r)
    {
        int width = r.Right - r.Left, height = r.Bottom - r.Top;
        if (width <= 0 || height <= 0) return null;
        if (width > height && r.Left < m.Right && r.Right > m.Left &&
            Math.Abs(r.Left + r.Right - m.Left - m.Right) < (m.Right - m.Left) / 2)
        {
            if (r.Top <= m.Top && r.Bottom >= m.Top - 4) return (Edge.Top, Math.Max(0, r.Bottom - m.Top));
            if (r.Bottom >= m.Bottom && r.Top <= m.Bottom + 4) return (Edge.Bottom, Math.Max(0, m.Bottom - r.Top));
        }
        if (height > width && r.Top < m.Bottom && r.Bottom > m.Top &&
            Math.Abs(r.Top + r.Bottom - m.Top - m.Bottom) < (m.Bottom - m.Top) / 2)
        {
            if (r.Left <= m.Left && r.Right >= m.Left - 4) return (Edge.Left, Math.Max(0, r.Right - m.Left));
            if (r.Right >= m.Right && r.Left <= m.Right + 4) return (Edge.Right, Math.Max(0, m.Right - r.Left));
        }
        return null;
    }

    public void Dispose()
    {
        if (hook != 0) DesktopNative.UnhookWinEvent(hook);
        hook = 0;
    }

    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowExW(nint parent, nint after, string name, string? title);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, System.Text.StringBuilder name, int count);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32")] private static extern bool GetWindowRect(nint hwnd, out Bounds bounds);
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
}
