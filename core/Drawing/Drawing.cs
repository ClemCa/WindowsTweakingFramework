namespace WindowsTweakingFramework.Drawing;

public enum SizeUnit { Pixels, Weight, Percent }
public enum PositionUnit { Pixels, Percent }

public readonly record struct SizeValue(float Value, SizeUnit Unit)
{
    public static implicit operator SizeValue(float pixels) => new(pixels, SizeUnit.Pixels);
    public static implicit operator SizeValue((float value, SizeUnit unit) tuple) => new(tuple.value, tuple.unit);

    internal float Resolve(float available, float? share = null)
    {
        if (!float.IsFinite(Value) || Value < 0) throw new ArgumentOutOfRangeException(nameof(Value));
        return Unit switch
        {
            SizeUnit.Pixels => Value,
            SizeUnit.Percent => available * (Value / 100),
            SizeUnit.Weight when Value == 0 => 0,
            SizeUnit.Weight => share ?? available,
            _ => throw new ArgumentOutOfRangeException(nameof(Unit))
        };
    }
}

public readonly record struct PositionValue(float Value, PositionUnit Unit)
{
    public static implicit operator PositionValue(float pixels) => new(pixels, PositionUnit.Pixels);
    public static implicit operator PositionValue((float value, PositionUnit unit) tuple) => new(tuple.value, tuple.unit);

    internal float Resolve(float available)
    {
        if (!float.IsFinite(Value)) throw new ArgumentOutOfRangeException(nameof(Value));
        return Unit switch
        {
            PositionUnit.Pixels => Value,
            PositionUnit.Percent => available * (Value / 100),
            _ => throw new ArgumentOutOfRangeException(nameof(Unit))
        };
    }
}

public readonly record struct Size(SizeValue Width, SizeValue Height)
{
    public static implicit operator Size((float width, float height) tuple) =>
        new(new SizeValue(tuple.width, SizeUnit.Pixels), new SizeValue(tuple.height, SizeUnit.Pixels));
}
public readonly record struct Point(PositionValue X, PositionValue Y)
{
    public static implicit operator Point((float x, float y) tuple) =>
        new(new PositionValue(tuple.x, PositionUnit.Pixels), new PositionValue(tuple.y, PositionUnit.Pixels));
}

public readonly record struct Rect(PositionValue X, PositionValue Y, SizeValue Width, SizeValue Height)
{
    public static implicit operator Rect((float x, float y, float width, float height) tuple) =>
        new(new PositionValue(tuple.x, PositionUnit.Pixels), new PositionValue(tuple.y, PositionUnit.Pixels),
            new SizeValue(tuple.width, SizeUnit.Pixels), new SizeValue(tuple.height, SizeUnit.Pixels));
}

public readonly record struct Color(byte R, byte G, byte B, byte A = 255);

public static class Colors
{
    public static readonly Color White = new(255, 255, 255);
    public static readonly Color Black = new(0, 0, 0);
    public static readonly Color Transparent = new(0, 0, 0, 0);
}

// Translate by Bounds, clip to Clip (both root-relative). Commands use local logical pixels.
public sealed record DrawBatch(PixelRect Bounds, IReadOnlyList<DrawCommand> Commands)
{
    public PixelRect Clip { get; init; } = Bounds;
    public Shadow? Shadow { get; init; }
    internal IReadOnlyList<DrawBatch>? Group { get; init; }
}
public abstract record DrawCommand;
public sealed record DrawRectangle(PixelRect Rect, Paint? Fill, Paint? Stroke, float Thickness, float CornerRadius) : DrawCommand;
public sealed record DrawEllipse(PixelRect Rect, Paint? Fill, Paint? Stroke, float Thickness) : DrawCommand;
public sealed record StrokeLine(PixelPoint Start, PixelPoint End, Paint Color, float Thickness) : DrawCommand;
public sealed record DrawText(string Text, PixelRect Rect, float FontSize, Paint Color,
    Typeface? Typeface = null, Alignment Alignment = default) : DrawCommand;
public sealed record DrawIcon(string Source, PixelRect Rect, Color Tint) : DrawCommand;
/// <summary>Composite row-major RGBA pixels over Rect, which is in logical units.</summary>
public sealed record DrawPixels(PixelRect Rect, int Width, int Height, ReadOnlyMemory<Color> Pixels) : DrawCommand
{
    internal bool Smooth { get; init; }
}

public sealed class DrawContext
{
    private readonly List<DrawCommand> commands = [];
    internal void Replay(IReadOnlyList<DrawCommand> snapshot) => commands.AddRange(snapshot);
    internal Action<DrawBatch>? Publish { get; init; }
    public DrawContext(DrawChain chain) => Chain = chain;
    public DrawChain Chain { get; }
    public MonitorContext Monitor => Chain.Monitor;
    public PixelSize Size => Chain.GetSize();
    public float Width => Size.Width;
    public float Height => Size.Height;
    public float Scale => Chain.Scale;
    public PixelRect Bounds => new(0, 0, Width, Height);
    public DrawBatch Finish(Shadow? shadow = null) =>
        new(Chain.Bounds, commands.ToArray()) { Clip = Chain.Clip, Shadow = shadow };

    /// <summary>Paint the entire local canvas.</summary>
    public void Fill(Paint color) => Rectangle(Bounds, fill: color);

    /// <summary>Corner percentages use the shorter side. At 50% the corners meet.</summary>
    public void Rectangle(Rect rect, Paint? fill = null, Paint? stroke = null,
        float thickness = 1, SizeValue cornerRadius = default)
    {
        ValidatePaint(fill, stroke, thickness);
        var bounds = Chain.Resolve(rect);
        float side = Math.Min(bounds.Width, bounds.Height);
        float radius = Math.Min(side / 2, cornerRadius.Resolve(side));
        commands.Add(new DrawRectangle(bounds, fill, stroke, thickness, radius));
    }

    public void Rectangle(PositionValue x, PositionValue y, SizeValue width, SizeValue height,
        Paint? fill = null, Paint? stroke = null, float thickness = 1, SizeValue cornerRadius = default) =>
        Rectangle(new(x, y, width, height), fill, stroke, thickness, cornerRadius);

    /// <summary>Draw an ellipse inside the given bounding rectangle.</summary>
    public void Ellipse(Rect rect, Paint? fill = null, Paint? stroke = null, float thickness = 1)
    {
        ValidatePaint(fill, stroke, thickness);
        commands.Add(new DrawEllipse(Chain.Resolve(rect), fill, stroke, thickness));
    }

    public void Ellipse(PositionValue x, PositionValue y, SizeValue width, SizeValue height,
        Paint? fill = null, Paint? stroke = null, float thickness = 1) =>
        Ellipse(new Rect(x, y, width, height), fill, stroke, thickness);

    /// <summary>Radius percentages use the canvas width and height respectively.</summary>
    public void Ellipse(Point center, SizeValue radiusX, SizeValue radiusY,
        Paint? fill = null, Paint? stroke = null, float thickness = 1)
    {
        var (x, y) = Chain.Resolve(center);
        float rx = radiusX.Resolve(Width), ry = radiusY.Resolve(Height);
        Ellipse(new Rect(x - rx, y - ry, 2 * rx, 2 * ry), fill, stroke, thickness);
    }

    private static void ValidatePaint(Paint? fill, Paint? stroke, float thickness)
    {
        if (fill is null && stroke is null)
            throw new ArgumentException("Specify a fill, a stroke, or both.");
        if (stroke is not null && (!float.IsFinite(thickness) || thickness <= 0))
            throw new ArgumentOutOfRangeException(nameof(thickness));
    }

    public void Line(PositionValue x1, PositionValue y1, PositionValue x2, PositionValue y2, Paint color, float thickness = 1) =>
        Line(new(x1, y1), new(x2, y2), color, thickness);

    public void Line(Point start, Point end, Paint color, float thickness = 1) =>
        commands.Add(new StrokeLine(Chain.Resolve(start), Chain.Resolve(end), color, thickness));

    public void Polyline(ReadOnlySpan<Point> points, Paint color, float thickness = 1)
    {
        for (int i = 1; i < points.Length; i++)
            Line(points[i - 1], points[i], color, thickness);
    }

    public void Text(string text, Rect rect, float fontSize, Paint color,
        Typeface? font = null, Alignment alignment = default) =>
        commands.Add(new DrawText(text, Chain.Resolve(rect), fontSize, color, font, alignment));

    public void Text(string text, float fontSize, Paint color, Typeface? font = null, Alignment alignment = default) =>
        Text(text, Bounds, fontSize, color, font, alignment);

    public void Icon(string source, Rect rect, Color tint) =>
        commands.Add(new DrawIcon(source, Chain.Resolve(rect), tint));

    internal void Icon(DrawPixels image, Rect rect) => commands.Add(image with { Rect = Chain.Resolve(rect) });

    public void Custom(Action<DrawContext> paint) => paint(this);

    public void Custom(Action<PixelCanvas> paint) => Pixels(paint);

    public void Pixels(Action<PixelCanvas> paint)
    {
        ArgumentNullException.ThrowIfNull(paint);
        var canvas = new PixelCanvas(this);
        paint(canvas);
        commands.Add(canvas.Finish(Bounds));
    }
}

