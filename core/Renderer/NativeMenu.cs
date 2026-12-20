using System.ComponentModel;
using System.Runtime.InteropServices;
using WindowsTaskbarFramework.Core.Interface;

namespace WindowsTaskbarFramework.Core.Renderer;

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
        var menu = CreatePopupMenu();
        if (menu == 0) throw new Win32Exception();
        uint selected;
        try
        {
            for (int i = 0; i < entries.Count; i++)
                if (!AppendMenuW(menu, 0, (nuint)(i + 1), entries[i].Label.Replace("&", "&&")))
                    throw new Win32Exception();
            SetForegroundWindow(hwnd);
            var parameters = new Popup { Size = Marshal.SizeOf<Popup>(), Exclude = rect };
            // Return the chosen command directly; Windows handles keyboard navigation and dismissal.
            selected = TrackPopupMenuEx(menu, anchor.Alignment | 0x180, anchor.X, anchor.Y, hwnd, ref parameters);
        }
        finally { DestroyMenu(menu); }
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
    [DllImport("user32")] private static extern uint TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint hwnd, ref Popup parameters);
    [DllImport("user32")] private static extern bool DestroyMenu(nint menu);
}
