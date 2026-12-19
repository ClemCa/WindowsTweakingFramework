namespace WindowsTaskbarFramework.Core.Drawing;

/// <summary>
/// A transparent layer of physical pixels, writable only during the paint callback.
/// Coordinates start at the top left. Rows are contiguous, with no padding.
/// </summary>
public readonly ref struct PixelCanvas
{
    private readonly Color[] buffer;

    internal PixelCanvas(DrawContext context)
    {
        Width = checked((int)MathF.Ceiling(context.Width * context.Scale));
        Height = checked((int)MathF.Ceiling(context.Height * context.Scale));
        buffer = new Color[checked(Width * Height)];
    }

    public int Width { get; }
    public int Height { get; }
    public Span<Color> Pixels => buffer;

    public Color this[int x, int y]
    {
        get => buffer[Offset(x, y)];
        set => buffer[Offset(x, y)] = value;
    }

    public void SetPixel(int x, int y, Color color) => this[x, y] = color;

    private int Offset(int x, int y)
    {
        if ((uint)x >= (uint)Width) throw new ArgumentOutOfRangeException(nameof(x));
        if ((uint)y >= (uint)Height) throw new ArgumentOutOfRangeException(nameof(y));
        return y * Width + x;
    }

    internal DrawPixels Finish(PixelRect bounds) => new(bounds, Width, Height, buffer);
}
