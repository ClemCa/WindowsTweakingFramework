using System.Runtime.InteropServices;
using Vortice.WIC;

namespace WindowsTweakingFramework.Rendering;

internal sealed partial class BarRenderer
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageFactory
    {
        [PreserveSig] int GetImage(long size, uint flags, out nint bitmap);
    }

    private static IWICBitmapSource? ShellBitmap(IWICImagingFactory imaging, string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var id = typeof(IImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, 0, ref id, out var item) < 0) return null;
        try
        {
            if (item.GetImage(48L << 32 | 48, 4, out var bitmap) < 0) return null;
            try { return imaging.CreateBitmapFromHBITMAP(bitmap, 0, BitmapAlphaChannelOption.UsePremultipliedAlpha); }
            finally { DeleteObject(bitmap); }
        }
        finally { Marshal.ReleaseComObject(item); }
    }

    [DllImport("shell32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string name, nint context, ref Guid id, out IImageFactory factory);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);
}
