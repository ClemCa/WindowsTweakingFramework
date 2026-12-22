using System.Runtime.InteropServices;

namespace WindowsTaskbarFramework.Rendering;

internal sealed class TrayMenu : IDisposable
{
    private const uint Callback = 0x8002;
    private readonly ScreenThread screen;
    private readonly Func<IReadOnlyList<LauncherEntry>> entries;
    private readonly NativeWindow.Procedure procedure;
    private Data data;

    internal TrayMenu(ScreenThread screen, Func<IReadOnlyList<LauncherEntry>> entries)
    {
        this.screen = screen;
        this.entries = entries;
        procedure = Message;
        var display = screen.Display!;
        data = new()
        {
            Size = (uint)Marshal.SizeOf<Data>(),
            Window = NativeWindow.Create(display.X, display.Y, procedure),
            Id = 1,
            Flags = 0x87, // NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP
            Message = Callback,
            Icon = LoadIconW(0, 32512), // IDI_APPLICATION
            Tip = "Windows Taskbar Framework",
            Version = 4
        };
        Add();
    }

    private void Add()
    {
        if (Shell_NotifyIconW(0, ref data)) Shell_NotifyIconW(4, ref data); // NIM_ADD, NIM_SETVERSION
    }

    private nint Message(nint hwnd, uint message, nuint w, nint l, nuint id, nuint value)
    {
        if (message != 0 && message == AppBar.TaskbarCreated) screen.PostWindowAction(() => { if (data.Window != 0) Add(); });
        if (message == Callback && (ushort)l is 0x007B or 0x0400 or 0x0401) // context menu or mouse/keyboard selection
        {
            int x = (short)w, y = (short)(w >> 16);
            screen.PostWindowAction(() =>
            {
                if (data.Window != 0)
                    screen.OpenMenu(hwnd, () => NativeMenu.OpenAt(hwnd, x, y, entries()));
            });
            return 0;
        }
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    public void Dispose()
    {
        if (data.Window == 0) return;
        Shell_NotifyIconW(2, ref data); // NIM_DELETE
        NativeWindow.DestroyWindow(data.Window);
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
}
