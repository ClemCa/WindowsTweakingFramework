using System.Runtime.InteropServices;

namespace WindowsTweakingFramework.Rendering;

// A stable shell identity for an edge, independent of which bar is currently outermost.
internal sealed class AppBar : IDisposable
{
    internal const uint Callback = 0x8001;
    internal static Func<nint, Edge, int, NativeWindow.MonitorInfo>? Broker;
    private readonly Edge edge;
    internal static readonly uint TaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
    private readonly NativeWindow.Procedure procedure;
    private readonly Action changed;
    private Data data;
    private readonly AppBarRegistration<Bounds> registration = new();

    [StructLayout(LayoutKind.Sequential)]
    private record struct Bounds(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private struct Data
    {
        public uint Size;
        public nint Window;
        public uint Message, Side;
        public Bounds Rect;
        public nint Parameter;
    }

    internal static bool ReadAutoHide()
    {
        if (Broker != null) return Broker(0, default, -1).Flags != 0;
        var state = new Data { Size = (uint)Marshal.SizeOf<Data>() };
        return (SHAppBarMessage(4, ref state) & 1) != 0; // ABM_GETSTATE, ABS_AUTOHIDE
    }

    internal AppBar(Edge edge, NativeWindow.MonitorInfo monitor, Action changed)
    {
        this.changed = changed;
        this.edge = edge;
        procedure = OnMessage;
        data.Size = (uint)Marshal.SizeOf<Data>();
        data.Message = Callback;
        data.Side = edge switch { Edge.Left => 0, Edge.Top => 1, Edge.Right => 2, _ => 3 };
        data.Window = NativeWindow.Create(monitor.Left, monitor.Top, procedure);
    }

    internal NativeWindow.MonitorInfo Arrange(NativeWindow.MonitorInfo monitor, int pixels)
    {
        if (Broker != null)
        {
            NativeWindow.Place(data.Window, monitor.Left, monitor.Top, 1, 1);
            return Broker(data.Window, edge, pixels);
        }
        registration.Ensure(() => SHAppBarMessage(0, ref data) != 0); // ABM_NEW

        // Query from the full monitor: rcWork already excludes our own previous reservation.
        data.Rect = Fit(new(monitor.Left, monitor.Top, monitor.Right, monitor.Bottom), pixels);
        if (SHAppBarMessage(2, ref data) == 0) throw new InvalidOperationException("Appbar query failed.");
        data.Rect = Fit(data.Rect, pixels);
        // ABM_SETPOS itself broadcasts position changes to other appbars.
        registration.Place(data.Rect, () =>
        {
            if (SHAppBarMessage(3, ref data) == 0) throw new InvalidOperationException("Appbar placement failed.");
            var r = data.Rect;
            NativeWindow.Place(data.Window, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            return r;
        });
        monitor.WorkLeft = data.Rect.Left;
        monitor.WorkTop = data.Rect.Top;
        monitor.WorkRight = data.Rect.Right;
        monitor.WorkBottom = data.Rect.Bottom;
        return monitor;
    }

    private Bounds Fit(Bounds r, int pixels) => data.Side switch
    {
        0 => r with { Right = r.Left + pixels },
        1 => r with { Bottom = r.Top + pixels },
        2 => r with { Left = r.Right - pixels },
        _ => r with { Top = r.Bottom - pixels }
    };

    private nint OnMessage(nint hwnd, uint message, nuint w, nint l, nuint id, nuint extra)
    {
        if (message == TaskbarCreated && message != 0)
        {
            registration.ExplorerRestarted();
            changed();
        }
        else if (message == Callback && w is 0 or 1) changed(); // ABN_STATECHANGE, ABN_POSCHANGED
        else if (message == 0x0010) return 0; // WM_CLOSE: the stack owns this window
        return NativeWindow.DefSubclassProc(hwnd, message, w, l);
    }

    public void Dispose()
    {
        try
        {
            if (Broker != null) Broker(data.Window, edge, 0);
            else registration.Remove(() => SHAppBarMessage(1, ref data)); // ABM_REMOVE
        }
        finally { NativeWindow.DestroyWindow(data.Window); }
    }

    [DllImport("shell32")] private static extern nuint SHAppBarMessage(uint message, ref Data data);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessageW(string name);
}
