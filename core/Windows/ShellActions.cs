using System.Runtime.InteropServices;

namespace WindowsTaskbarFramework.Core.Windows;

/// <summary>Invoke Windows flyouts using their standard shell shortcuts.</summary>
public static class ShellActions
{
    public static void Search() => Shortcut('S');
    public static void TaskView() => Shortcut(9);
    public static void QuickSettings() => Shortcut('A');
    public static void Notifications() => Shortcut('N');
    public static void ShowDesktop() => Shortcut('D');

    [StructLayout(LayoutKind.Sequential)]
    private struct Input(ushort key, bool up)
    {
        public uint Type = 1;
        public Keyboard Data = new(key, up);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Keyboard(ushort key, bool up)
    {
        public ushort Key = key, Scan;
        public uint Flags = up ? 2u : 0u, Time;
        public nuint Extra;
        // INPUT's union is sized to MOUSEINPUT.
        public uint Padding1, Padding2;
    }

    private static void Shortcut(ushort key)
    {
        foreach (int modifier in new[] { 16, 17, 18, 91, 92 })
            if (GetAsyncKeyState(modifier) < 0) return;
        SendInput(4, [new(91, false), new(key, false), new(key, true), new(91, true)], Marshal.SizeOf<Input>());
    }

    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
