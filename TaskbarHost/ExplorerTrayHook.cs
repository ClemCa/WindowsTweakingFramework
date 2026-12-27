using System.ComponentModel;
using System.Runtime.InteropServices;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Rendering;

// Only attaches to the verified shell's taskbar thread, and only while a tray is held.
internal sealed class ExplorerTrayHook : IDisposable
{
    private const string HoldProperty = "WindowsTweakingFramework.KeepTrayVisible";
    private nint module, procedure;
    private bool triedLoad;

    internal IDisposable? TryKeepVisible(ExplorerIntegration.Session session, nint monitor)
    {
        if (!NativeWindow.TryGetMonitorInfo(monitor, out var info) || !AppBar.ReadAutoHide()) return null;
        var tray = ExplorerEdge.FindTray(info, session.Tray, (uint)session.Pid);
        var thread = GetWindowThreadProcessId(tray, out uint pid);
        if (thread == 0 || pid != session.Pid ||
            ExplorerEdge.Depth(tray, info, Edge.Bottom) <= Math.Ceiling(2 * NativeWindow.GetDpiForWindow(tray) / 96.0))
            return null;

        var existing = GetPropW(tray, HoldProperty);
        if (existing != 0 && GetPropW(existing, HoldProperty) == tray) return null;
        if (!triedLoad)
        {
            triedLoad = true;
            var path = Path.Combine(AppContext.BaseDirectory, "ExplorerTrayHook.dll");
            if (NativeLibrary.TryLoad(path, out module))
                NativeLibrary.TryGetExport(module, "KeepTaskbarVisible", out procedure);
        }
        if (procedure == 0) return null;

        var keeper = NativeWindow.CreateWindowExW(0, "STATIC", "", 0, 0, 0, 0, 0, -3, 0, 0, 0); // HWND_MESSAGE
        if (keeper == 0) throw new Win32Exception();
        var hold = new Hold(tray, keeper);
        try
        {
            if (!SetPropW(keeper, HoldProperty, tray)) throw new Win32Exception();
            hold.Hook = SetWindowsHookExW(3, procedure, module, thread); // WH_GETMESSAGE
            if (hold.Hook == 0 || !SetPropW(tray, HoldProperty, keeper)) throw new Win32Exception();
            return hold;
        }
        catch
        {
            hold.Dispose();
            throw;
        }
    }

    private sealed class Hold(nint tray, nint keeper) : IDisposable
    {
        internal nint Hook;

        public void Dispose()
        {
            if (GetPropW(tray, HoldProperty) == keeper) RemovePropW(tray, HoldProperty);
            NativeWindow.DestroyWindow(keeper);
            if (Hook != 0) UnhookWindowsHookEx(Hook);
        }
    }

    public void Dispose()
    {
        if (module != 0) NativeLibrary.Free(module);
    }

    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32", ExactSpelling = true, SetLastError = true)]
    private static extern nint SetWindowsHookExW(int type, nint callback, nint module, uint thread);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetPropW(nint window, string name);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool SetPropW(nint window, string name, nint value);
    [DllImport("user32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RemovePropW(nint window, string name);
}
