using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WindowsTaskbarFramework.Rendering;

internal static class NativeWindow
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorInfo
    {
        public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags;
    }

    internal delegate nint Procedure(nint hwnd, uint message, nuint w, nint l, nuint id, nuint data);

    internal static void EnablePerMonitorDpi()
    {
        if (SetThreadDpiAwarenessContext(-4) == 0) throw new Win32Exception();
    }

    internal static void Wait(AutoResetEvent wake)
    {
        var handle = wake.SafeWaitHandle.DangerousGetHandle();
        // QS_ALLINPUT | MWMO_INPUTAVAILABLE: also wake for already peeked messages.
        if (MsgWaitForMultipleObjectsEx(1, ref handle, uint.MaxValue, 0x04FF, 4) == uint.MaxValue)
            throw new Win32Exception();
    }

    internal static void Pump()
    {
        for (int i = 0; i < 64 && PeekMessageW(out var message, 0, 0, 0, 1); i++)
        {
            TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
    }

    internal static nint Create(int x, int y, Procedure callback)
    {
        // WS_EX_NOACTIVATE | NOREDIRECTIONBITMAP | TOOLWINDOW | TOPMOST, WS_POPUP
        var hwnd = CreateWindowExW(0x08200088, "STATIC", "WindowsTaskbarFramework", 0x80000000,
            x, y, 1, 1, 0, 0, 0, 0);
        if (hwnd == 0) throw new Win32Exception();
        if (SetWindowSubclass(hwnd, callback, 1, 0)) return hwnd;
        DestroyWindow(hwnd);
        throw new InvalidOperationException("Could not install the bar window callback.");
    }

    internal static (MonitorInfo Info, float Scale) Monitor(nint hwnd)
    {
        if (!TryGetMonitorInfo(MonitorFromWindow(hwnd, 2), out var info)) throw new Win32Exception();
        return (info, GetDpiForWindow(hwnd) / 96f);
    }

    internal static bool TryGetMonitorInfo(nint monitor, out MonitorInfo info)
    {
        info = new() { Size = Marshal.SizeOf<MonitorInfo>() };
        return GetMonitorInfoW(monitor, ref info);
    }

    internal static bool IsTopmost(nint hwnd) => (GetWindowLongW(hwnd, -20) & 0x00000008) != 0;

    internal static void Place(nint hwnd, int x, int y, int width, int height, bool behind = false, bool underTray = false)
    {
        const uint noActivate = 0x0010, noZOrder = 0x0004;
        // Moving an already-topmost bar must not raise it over an open popup.
        uint flags = noActivate;
        // During retraction, HWND_NOTOPMOST keeps Explorer above the overlap.
        if (!behind && IsTopmost(hwnd) == !underTray) flags |= noZOrder;
        if (!SetWindowPos(hwnd, behind ? 1 : underTray ? -2 : -1, x, y, width, height, flags)) throw new Win32Exception();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Tracking
    {
        public uint Size, Flags;
        public nint Window;
        public uint HoverTime;
    }

    internal static bool TrackLeave(nint hwnd)
    {
        var tracking = new Tracking { Size = (uint)Marshal.SizeOf<Tracking>(), Flags = 2, Window = hwnd };
        return TrackMouseEvent(ref tracking);
    }

    internal static nint UnderPointer() => GetCursorPos(out var point) ? WindowFromPoint(point) : 0;
    internal static void CancelMenu(nint hwnd) => PostMessageW(hwnd, 0x001F, 0, 0); // WM_CANCELMODE

    [DllImport("user32")] private static extern bool PostMessageW(nint hwnd, uint message, nuint w, nint l);
    [DllImport("user32")] internal static extern nint SetCapture(nint hwnd);
    [DllImport("user32")] internal static extern nint GetCapture();
    [DllImport("user32")] internal static extern bool ReleaseCapture();

    [DllImport("user32")] private static extern bool TrackMouseEvent(ref Tracking tracking);
    [DllImport("user32")] private static extern bool GetCursorPos(out long point);
    [DllImport("user32")] private static extern nint WindowFromPoint(long point);

    [DllImport("user32")] internal static extern nint DefWindowProcW(nint hwnd, uint message, nuint w, nint l);
    [DllImport("user32", SetLastError = true)] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("user32", SetLastError = true)] private static extern uint MsgWaitForMultipleObjectsEx(uint count, ref nint handles, uint timeout, uint mask, uint flags);
    [DllImport("user32")] private static extern bool PeekMessageW(out Message message, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32")] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref Message message);
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    internal static extern nint CreateWindowExW(uint ex, string name, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("comctl32")] internal static extern bool SetWindowSubclass(nint hwnd, Procedure callback, nuint id, nuint data);
    [DllImport("comctl32")] internal static extern nint DefSubclassProc(nint hwnd, uint message, nuint w, nint l);
    [DllImport("user32")] internal static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32", SetLastError = true)] private static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("user32")] internal static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32", SetLastError = true)] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);
    [DllImport("user32")] internal static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32")] internal static extern bool ValidateRect(nint hwnd, nint rect);
    [DllImport("user32")] internal static extern bool DestroyWindow(nint hwnd);
}
