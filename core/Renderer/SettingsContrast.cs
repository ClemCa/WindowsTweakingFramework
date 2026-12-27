using System.Runtime.InteropServices;

namespace WindowsTweakingFramework.Rendering;

internal sealed record SettingsContrast(Color Background, Color Text, Color Highlight, Color HighlightText)
{
    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrast
    {
        public uint Size, Flags;
        public nint Scheme;
    }

    [DllImport("user32")]
    private static extern bool SystemParametersInfoW(uint action, uint size, ref HighContrast data, uint flags);
    [DllImport("user32")]
    private static extern uint GetSysColor(int index);

    internal static SettingsContrast? Read()
    {
        var data = new HighContrast { Size = (uint)Marshal.SizeOf<HighContrast>() };
        if (!SystemParametersInfoW(0x42, data.Size, ref data, 0) || (data.Flags & 1) == 0) return null;
        static Color SystemColor(int index)
        {
            uint rgb = GetSysColor(index);
            return new((byte)rgb, (byte)(rgb >> 8), (byte)(rgb >> 16));
        }
        return new(SystemColor(5), SystemColor(8), SystemColor(13), SystemColor(14));
    }
}
