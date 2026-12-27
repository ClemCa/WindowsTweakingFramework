using System.Runtime.InteropServices;

namespace WindowsTweakingFramework.Windows;

[StructLayout(LayoutKind.Sequential)]
internal struct WindowMessage
{
    public nint Window;
    public uint Id;
    public nuint WParam;
    public nint LParam;
    public uint Time;
    public int X, Y;
    public uint Private;

    internal static bool Pump(bool guard = false)
    {
        for (int i = 0; i < 64 && PeekMessageW(out var message, 0, 0, 0, 1); i++)
        {
            if (guard && message.Id is 0x312 or 0x12) return false; // WM_HOTKEY or WM_QUIT
            if (!guard) TranslateMessage(ref message);
            DispatchMessageW(ref message);
        }
        return true;
    }

    [DllImport("user32")] private static extern bool PeekMessageW(out WindowMessage message, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32")] private static extern bool TranslateMessage(ref WindowMessage message);
    [DllImport("user32")] private static extern nint DispatchMessageW(ref WindowMessage message);
}
