using System.Runtime.InteropServices;
using Vortice.Direct2D1;
using Vortice.DXGI;
using WindowsTaskbarFramework.Core.Drawing;

namespace WindowsTaskbarFramework.Core.Renderer;

internal static class Clipboard
{
    internal static bool Write(nint owner, uint format, byte[] bytes)
    {
        var memory = GlobalAlloc(2, (nuint)bytes.Length); // GMEM_MOVEABLE
        if (memory == 0) return false;
        try
        {
            var destination = GlobalLock(memory);
            if (destination == 0) return false;
            try { Marshal.Copy(bytes, 0, destination, bytes.Length); }
            finally { GlobalUnlock(memory); }
            if (!OpenClipboard(owner)) return false;
            try
            {
                if (!EmptyClipboard() || SetClipboardData(format, memory) == 0) return false;
                memory = 0; // Windows owns the handle now.
                return true;
            }
            finally { CloseClipboard(); }
        }
        finally { if (memory != 0) GlobalFree(memory); }
    }

    [DllImport("kernel32")] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32")] private static extern nint GlobalFree(nint memory);
    [DllImport("user32")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32")] private static extern bool EmptyClipboard();
    [DllImport("user32")] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("user32")] private static extern bool CloseClipboard();
}

public sealed partial class BarRenderer
{
    // Replay the result alone on the existing device, only when the user requests a copy.
    internal byte[] ImageData(DrawChain canvas, DrawBatch batch, Color background)
    {
        VerifyAccess();
        var (x, y, w, h) = batch.Bounds;
        var area = canvas.Child(new(x - canvas.Bounds.X, y - canvas.Bounds.Y, w, h));
        int width = (int)MathF.Ceiling(w * scale), height = (int)MathF.Ceiling(h * scale);
        float dpi = 96 * scale;
        var format = new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied);
        using var bitmap = context.CreateBitmap(new(width, height),
            new BitmapProperties1(format, dpi, dpi, BitmapOptions.Target | BitmapOptions.CannotDraw));
        context.Target = bitmap;
        try
        {
            context.BeginDraw();
            try
            {
                context.Clear(Rgba(background with { A = 255 }));
                DrawBatch(area, batch, bitmap);
            }
            finally { context.EndDraw().CheckError(); }
        }
        finally { context.Target = target; }
        using var read = context.CreateBitmap(bitmap.PixelSize,
            new BitmapProperties1(format, dpi, dpi, BitmapOptions.CpuRead | BitmapOptions.CannotDraw));
        read.CopyFromBitmap(bitmap).CheckError();

        // CF_DIB: BITMAPINFOHEADER followed by bottom-up, opaque BGRA rows.
        int stride = width * 4;
        var bytes = new byte[checked(40 + stride * height)];
        BitConverter.TryWriteBytes(bytes, 40);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), width);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), height);
        BitConverter.TryWriteBytes(bytes.AsSpan(12), (ushort)1);
        BitConverter.TryWriteBytes(bytes.AsSpan(14), (ushort)32);
        var mapped = read.Map(Vortice.Direct2D1.MapOptions.Read);
        try
        {
            for (int row = 0; row < height; row++)
                Marshal.Copy(mapped.Bits + row * (int)mapped.Pitch, bytes, 40 + (height - row - 1) * stride, stride);
        }
        finally { read.Unmap(); }
        return bytes;
    }
}
