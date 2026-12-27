using System.Runtime.InteropServices;

namespace WindowsTweakingFramework.Rendering;

internal sealed class TrayMenu : IDisposable
{
    private const uint Callback = 0x8002;
    private readonly ScreenThread screen;
    private readonly string pluginId;
    private readonly Func<IReadOnlyList<MenuEntry>> entries;
    private readonly NativeWindow.Procedure procedure;
    private readonly Action? click;
    private readonly nint ownedIcon;
    private Data data;
    private AppMenuWindow? popup;
    private readonly bool framework;

    internal TrayMenu(ScreenThread screen, string pluginId, Func<IReadOnlyList<MenuEntry>> entries,
        string tip = "Windows Tweaking Framework", string? icon = null, Action? click = null, bool framework = false)
    {
        this.screen = screen;
        this.pluginId = pluginId;
        this.framework = framework;
        this.entries = entries;
        procedure = Message;
        this.click = click;
        var display = screen.Display!;
        if (icon != null) ExtractIconExW(icon, 0, 0, out ownedIcon, 1);
        data = new()
        {
            Window = NativeWindow.Create(display.X, display.Y, procedure),
            Icon = ownedIcon != 0 ? ownedIcon : LoadIconW(0, 32512),
            Tip = tip
        };
        Add();
    }

    private void Add()
    {
        if (Broker != null) Broker(data.Window, data.Icon, data.Tip);
        else Register(data.Window, data.Icon, data.Tip);
    }

    internal static Action<nint, nint, string>? Broker;
    internal static bool Register(nint window, nint icon, string tooltip)
    {
        Data item = new()
        {
            Size = (uint)Marshal.SizeOf<Data>(), Window = window, Id = 1, Flags = 0x87,
            Message = Callback, Icon = icon, Tip = tooltip, Version = 4
        };
        if (icon == 0) return Shell_NotifyIconW(2, ref item);
        if (!Shell_NotifyIconW(0, ref item)) return false;
        return Shell_NotifyIconW(4, ref item);
    }

    private nint Message(nint hwnd, uint message, nuint w, nint l, nuint id, nuint value)
    {
        if (message != 0 && message == AppBar.TaskbarCreated) screen.PostWindowAction(() => { if (data.Window != 0) Add(); });
        if (message == Callback && (ushort)l is 0x007B or 0x0400 or 0x0401) // context menu or mouse/keyboard selection
        {
            int x = (short)w, y = (short)(w >> 16);
            screen.PostWindowAction(() =>
            {
                if (data.Window == 0) return;
                if ((ushort)l != 0x007B && click != null) click();
                else
                {
                    popup?.Dispose();
                    var items = entries();
                    if (items.Count == 0 || data.Window == 0) return;
                    var menu = AppMenuWindow.Launcher(items, data.Tip);
                    popup = new(screen.Monitor, screen.PostWindowAction, null, menu, _ => popup = null,
                        e => screen.ReportFailure?.Invoke(pluginId, e), launcher: true, branded: framework);
                    try { popup.Open(hwnd, Edge.Bottom, x, y, (ushort)l == 0x0401); }
                    catch { popup?.Dispose(); throw; }
                }
            });
            return 0;
        }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    public void Dispose()
    {
        if (data.Window == 0) return;
        popup?.Dispose();
        if (Broker != null) Broker(data.Window, 0, "");
        else Register(data.Window, 0, "");
        NativeWindow.DestroyWindow(data.Window);
        if (ownedIcon != 0) DestroyIcon(ownedIcon);
        data.Window = 0;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Data
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Message;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string? Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string? InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool Shell_NotifyIconW(uint message, ref Data data);
    [DllImport("user32")] private static extern nint LoadIconW(nint instance, nint icon);
    [DllImport("shell32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string file, int index, nint large, out nint small, uint count);
    [DllImport("user32")] private static extern bool DestroyIcon(nint icon);
}
