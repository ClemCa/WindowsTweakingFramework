using System.Runtime.InteropServices;
using System.Text;

internal static class Native
{
    internal static IEnumerable<nint> Bars()
    {
        foreach (var name in new[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
        {
            nint hwnd = 0;
            while ((hwnd = FindWindowExW(0, hwnd, name, null)) != 0)
                if (IsBar(hwnd, out _)) yield return hwnd;
        }
    }

    internal static bool IsBar(nint hwnd, out uint pid)
    {
        pid = 0;
        if (hwnd == 0) return false;
        var name = new StringBuilder(64);
        GetClassNameW(hwnd, name, name.Capacity);
        if (name.ToString() is not ("Shell_TrayWnd" or "Shell_SecondaryTrayWnd")) return false;
        GetWindowThreadProcessId(GetShellWindow(), out var shell);
        GetWindowThreadProcessId(hwnd, out pid);
        return shell != 0 && pid == shell;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBar
    {
        public int Size;
        public nint Window;
        public uint Callback, Edge;
        public int Left, Top, Right, Bottom;
        public nint Param;
    }

    internal static uint State()
    {
        var data = new AppBar { Size = Marshal.SizeOf<AppBar>() };
        return (uint)SHAppBarMessage(4, ref data);
    }

    internal static void SetState(nint hwnd, uint flags)
    {
        var data = new AppBar { Size = Marshal.SizeOf<AppBar>(), Window = hwnd, Param = (nint)flags };
        SHAppBarMessage(10, ref data);
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    internal delegate void WinEvent(nint hook, uint kind, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("shell32")] private static extern nuint SHAppBarMessage(uint message, ref AppBar data);
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder name, int capacity);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    internal static extern nint FindWindowExW(nint parent, nint after, string name, string? title);
    [DllImport("user32")] internal static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] internal static extern bool ShowWindowAsync(nint window, int command);
    [DllImport("user32")] internal static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
    [DllImport("user32")] internal static extern nint SetWinEventHook(uint min, uint max, nint module, WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32")] internal static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] internal static extern uint MsgWaitForMultipleObjectsEx(uint count, nint[] handles, uint timeout, uint mask, uint flags);
    [DllImport("user32")] internal static extern bool PeekMessageW(out Message message, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32")] internal static extern nint DispatchMessageW(ref Message message);
}
