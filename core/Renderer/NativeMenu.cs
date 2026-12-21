using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WindowsTaskbarFramework.Rendering;

/// <summary>Native popup owned by the replacement bar. No dependency on StartMenuExperienceHost.</summary>
internal static class NativeMenu
{
    internal static (int X, int Y, uint Alignment) Anchor(Edge edge, int left, int top,
        int right, int bottom, int x, int y) => edge switch
    {
        Edge.Top => (left + x, bottom, 0),
        Edge.Bottom => (left + x, top, 0x20), // TPM_BOTTOMALIGN
        Edge.Left => (right, top + y, 0),
        Edge.Right => (left, top + y, 8), // TPM_RIGHTALIGN
        _ => throw new ArgumentOutOfRangeException(nameof(edge))
    };

    internal static void Open(nint hwnd, Edge edge, int x, int y, IReadOnlyList<LauncherEntry> entries)
    {
        if (entries.Count == 0) return;
        if (!GetWindowRect(hwnd, out var rect)) throw new Win32Exception();
        var anchor = Anchor(edge, rect.Left, rect.Top, rect.Right, rect.Bottom, x, y);
        var parameters = new Popup { Size = Marshal.SizeOf<Popup>(), Exclude = rect };
        Open(hwnd, anchor.X, anchor.Y, anchor.Alignment, ref parameters, entries);
    }

    internal static void OpenAt(nint hwnd, int x, int y, IReadOnlyList<LauncherEntry> entries)
    {
        var parameters = new Popup { Size = Marshal.SizeOf<Popup>() };
        Open(hwnd, x, y, 0x0002, ref parameters, entries); // TPM_RIGHTBUTTON
    }

    private static void Open(nint hwnd, int x, int y, uint alignment, ref Popup parameters,
        IReadOnlyList<LauncherEntry> entries)
    {
        if (entries.Count == 0) return;
        var menu = CreatePopupMenu();
        if (menu == 0) throw new Win32Exception();
        uint selected;
        try
        {
            for (int i = 0; i < entries.Count; i++)
                if (!AppendMenuW(menu, 0, (nuint)(i + 1), entries[i].Label.Replace("&", "&&")))
                    throw new Win32Exception();
            SetForegroundWindow(hwnd);
            // Return the chosen command directly; Windows handles keyboard navigation and dismissal.
            selected = TrackPopupMenuEx(menu, alignment | 0x180, x, y, hwnd, ref parameters);
        }
        finally
        {
            DestroyMenu(menu);
            // A notification-area owner needs a posted message so its next menu dismisses normally.
            PostMessageW(hwnd, 0, 0, 0);
        }
        if (selected != 0) entries[(int)selected - 1].Launch();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Popup { public int Size; public Rect Exclude; }

    [DllImport("user32", SetLastError = true)] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32", SetLastError = true)] private static extern nint CreatePopupMenu();
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool AppendMenuW(nint menu, uint flags, nuint id, string label);
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern bool PostMessageW(nint hwnd, uint message, nuint w, nint l);
    [DllImport("user32")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, ref Popup parameters);
    [DllImport("user32")] private static extern bool DestroyMenu(nint menu);
}
