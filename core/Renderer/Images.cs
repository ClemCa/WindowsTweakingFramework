using System.Buffers;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.WIC;

namespace WindowsTweakingFramework.Rendering;

internal sealed partial class BarRenderer
{
    private readonly FrameCache<DrawCommand, ID2D1Bitmap1> images = new();
    private IWICImagingFactory? imaging;

    private void DrawImage(DrawCommand command, PixelRect bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var bitmap = images.Find(command);
        if (bitmap == null)
        {
            if (command is DrawIcon icon)
            {
                imaging ??= Own(new IWICImagingFactory());
                bool shell = icon.Source.StartsWith("shell-icon:", StringComparison.Ordinal);
                if (!shell && !File.Exists(icon.Source)) return;
                using var decoder = shell ? null : imaging.CreateDecoderFromFileName(icon.Source);
                using IWICBitmapSource? frame = shell ? ShellBitmap(imaging, icon.Source[11..]) : decoder!.GetFrame(0);
                if (frame == null) return;
                using var converter = imaging.CreateFormatConverter();
                converter.Initialize(frame, PixelFormat.Format32bppRGBA).CheckError();
                bitmap = Upload(converter.Size.Width, converter.Size.Height, icon.Tint, converter, default);
            }
            else
            {
                var pixels = (DrawPixels)command;
                if (pixels.Width == 0 || pixels.Height == 0) return;
                bitmap = Upload(pixels.Width, pixels.Height, Colors.White, null, pixels.Pixels.Span);
            }
            images.Add(command, bitmap);
        }
        var (x, y, width, height) = bounds;
        context.DrawBitmap(bitmap, new Vortice.RawRectF(x, y, x + width, y + height), 1,
            command is DrawPixels { Smooth: false } ? InterpolationMode.NearestNeighbor : InterpolationMode.Linear, null, null);
    }

    // Keep WIC and shell COM objects on the decoding thread. Only RGBA data crosses to the UI.
    internal static DrawPixels? DecodeIcon(string source)
    {
        using var factory = new IWICImagingFactory();
        bool shell = source.StartsWith("shell-icon:", StringComparison.Ordinal);
        using var decoder = shell ? null : factory.CreateDecoderFromFileName(source);
        using IWICBitmapSource? frame = shell ? ShellBitmap(factory, source[11..]) : decoder!.GetFrame(0);
        return Decode(factory, frame);
    }

    internal static DrawPixels? DecodeImage(Stream image)
    {
        using var factory = new IWICImagingFactory();
        using var decoder = factory.CreateDecoderFromStream(image);
        using var frame = decoder.GetFrame(0);
        return Decode(factory, frame);
    }

    private static DrawPixels? Decode(IWICImagingFactory factory, IWICBitmapSource? frame)
    {
        if (frame == null || frame.Size.Width is <= 0 or > 512 || frame.Size.Height is <= 0 or > 512) return null;
        using var converter = factory.CreateFormatConverter();
        converter.Initialize(frame, PixelFormat.Format32bppRGBA).CheckError();
        int width = converter.Size.Width, height = converter.Size.Height;
        var pixels = new Color[width * height];
        converter.CopyPixels((uint)width * 4, pixels.AsSpan());
        return pixels.Any(pixel => pixel.A != 0) ? new(default, width, height, pixels) { Smooth = true } : null;
    }

    private ID2D1Bitmap1 Upload(int width, int height, Color tint, IWICBitmapSource? source,
        ReadOnlySpan<Color> pixels)
    {
        int count = checked(width * height);
        uint pitch = checked((uint)width * 4);
        if (source == null && pixels.Length != count) throw new ArgumentException("Invalid RGBA dimensions.");
        var buffer = ArrayPool<Color>.Shared.Rent(count);
        try
        {
            var data = buffer.AsSpan(0, count);
            if (source != null) source.CopyPixels(pitch, data);
            else pixels.CopyTo(data);
            for (int i = 0; i < count; i++)
            {
                var c = data[i];
                byte a = (byte)((c.A * tint.A + 127) / 255);
                data[i] = new(Multiply(c.R, tint.R, a), Multiply(c.G, tint.G, a), Multiply(c.B, tint.B, a), a);
            }
            var properties = new BitmapProperties1(new Vortice.DCommon.PixelFormat(
                Format.R8G8B8A8_UNorm, Vortice.DCommon.AlphaMode.Premultiplied), 96, 96);
            var bitmap = context.CreateBitmap(new(width, height), properties);
            try
            {
                bitmap.CopyFromMemory<Color>(data, pitch).CheckError();
                return bitmap;
            }
            catch
            {
                bitmap.Dispose();
                throw;
            }
        }
        finally { ArrayPool<Color>.Shared.Return(buffer); }
    }

    private static byte Multiply(byte channel, byte tint, byte alpha) =>
        (byte)((channel * tint * alpha + 32512) / 65025);
}
