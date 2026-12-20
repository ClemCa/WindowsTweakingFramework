namespace WindowsTaskbarFramework.Core.Drawing;

// Input geometry can mix units. Resolved geometry always contains pixels
public readonly record struct PixelSize(float Width, float Height)
{
    public static implicit operator Size(PixelSize size) => new(size.Width, size.Height);
}

public readonly record struct PixelPoint(float X, float Y);

public readonly record struct PixelRect(float X, float Y, float Width, float Height)
{
    public PixelRect Align(Size size, Alignment alignment, float x = 0, float y = 0)
    {
        float w = size.Width.Resolve(Width), h = size.Height.Resolve(Height);
        return new(X + Alignment.Offset(alignment.Horizontal, Width - w) + x,
            Y + Alignment.Offset(alignment.Vertical, Height - h) + y, w, h);
    }

    public static implicit operator Rect(PixelRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    public bool Contains(PixelPoint p) =>
        p.X >= X && p.Y >= Y && p.X < X + Width && p.Y < Y + Height;

    internal PixelRect Intersect(PixelRect other)
    {
        float x = Math.Max(X, other.X), y = Math.Max(Y, other.Y);
        return new(x, y, Math.Max(0, Math.Min(X + Width, other.X + other.Width) - x),
            Math.Max(0, Math.Min(Y + Height, other.Y + other.Height) - y));
    }
}

/// <summary>
/// Immutable path to a drawing area. Bounds and Clip are root-relative.
/// Each child resolves its coordinates against the parent's full size,
/// even if partially clipped.
/// </summary>
public sealed record DrawChain
{
    public DrawChain? Parent { get; }
    public MonitorContext Monitor { get; }
    public string MonitorId => Monitor.Id;
    public PixelRect Bounds { get; }
    public PixelRect Clip { get; }
    public float Scale { get; }

    internal DrawChain(MonitorContext monitor, float width, float height, float scale)
    {
        if (!float.IsFinite(width) || width < 0) throw new ArgumentOutOfRangeException(nameof(width));
        if (!float.IsFinite(height) || height < 0) throw new ArgumentOutOfRangeException(nameof(height));
        if (!float.IsFinite(scale) || scale <= 0) throw new ArgumentOutOfRangeException(nameof(scale));
        Monitor = monitor;
        Bounds = Clip = new(0, 0, width, height);
        Scale = scale;
    }

    private DrawChain(DrawChain parent, PixelRect local)
    {
        Parent = parent;
        Monitor = parent.Monitor;
        Scale = parent.Scale;
        Bounds = local with { X = parent.Bounds.X + local.X, Y = parent.Bounds.Y + local.Y };
        Clip = parent.Clip.Intersect(Bounds);
    }

    public PixelSize GetSize() => new(Bounds.Width, Bounds.Height);
    public PixelPoint Resolve(Point point) => new(point.X.Resolve(Bounds.Width), point.Y.Resolve(Bounds.Height));
    public PixelRect Resolve(Rect rect) => new(rect.X.Resolve(Bounds.Width), rect.Y.Resolve(Bounds.Height),
        rect.Width.Resolve(Bounds.Width), rect.Height.Resolve(Bounds.Height));

    /// <summary>A standalone child has no competing siblings, so a positive weight fills its axis.</summary>
    public DrawChain Child(Rect rect) => new(this, Resolve(rect));

    /// <summary>Reserve gaps, pixels and percentages first, then divide the remainder by weight.</summary>
    public DrawChain[] Row(ReadOnlySpan<Size> children, float gap = 0) => Split(children, gap, false);
    public DrawChain[] Column(ReadOnlySpan<Size> children, float gap = 0) => Split(children, gap, true);

    private DrawChain[] Split(ReadOnlySpan<Size> children, float gap, bool vertical)
    {
        float length = vertical ? Bounds.Height : Bounds.Width;
        float breadth = vertical ? Bounds.Width : Bounds.Height;
        var sizes = new SizeValue[children.Length];
        for (int i = 0; i < sizes.Length; i++)
            sizes[i] = vertical ? children[i].Height : children[i].Width;
        var tracks = ResolveAxis(sizes, length, gap);
        var result = new DrawChain[children.Length];
        for (int i = 0; i < children.Length; i++)
        {
            var (offset, span) = tracks[i];
            var crossSize = vertical ? children[i].Width : children[i].Height;
            float cross = Math.Min(breadth, crossSize.Resolve(breadth));
            result[i] = new DrawChain(this, vertical
                ? new PixelRect(0, offset, cross, span)
                : new PixelRect(offset, 0, span, cross));
        }
        return result;
    }

    private static (float Offset, float Span)[] ResolveAxis(ReadOnlySpan<SizeValue> sizes, float length, float gap)
    {
        if (!float.IsFinite(gap) || gap < 0) throw new ArgumentOutOfRangeException(nameof(gap));
        float free = length - gap * (sizes.Length - 1);
        double weight = 0;
        foreach (var main in sizes)
        {
            if (main.Unit == SizeUnit.Weight) weight += main.Value;
            else free -= main.Resolve(length);
        }

        var result = new (float, float)[sizes.Length];
        float offset = 0;
        for (int i = 0; i < sizes.Length; i++)
        {
            var main = sizes[i];
            float share = weight > 0 ? (float)(Math.Max(0, free) * (main.Value / weight)) : 0;
            float span = Math.Min(main.Resolve(length, share), Math.Max(0, length - offset));
            result[i] = (offset, span);
            offset = Math.Min(length, offset + span + gap);
        }
        return result;
    }

    /// <summary>Returns cells in row-major order. Resolve content-sized tracks before calling.</summary>
    public DrawChain[] Grid(ReadOnlySpan<SizeValue> columns, ReadOnlySpan<SizeValue> rows, float gap = 0)
    {
        var cells = new Placement[checked(columns.Length * rows.Length)];
        for (int i = 0; i < cells.Length; i++)
            cells[i] = new(i % columns.Length, i / columns.Length, 1, 1);
        return Grid(columns, rows, gap, cells);
    }

    internal readonly record struct Placement(int Column, int Row, int Columns, int Rows);

    internal DrawChain[] Grid(ReadOnlySpan<SizeValue> columns, ReadOnlySpan<SizeValue> rows,
        float gap, ReadOnlySpan<Placement> cells)
    {
        var x = ResolveAxis(columns, Bounds.Width, gap);
        var y = ResolveAxis(rows, Bounds.Height, gap);
        var result = new DrawChain[cells.Length];
        for (int i = 0; i < cells.Length; i++)
        {
            var cell = cells[i];
            float left = x[cell.Column].Offset, top = y[cell.Row].Offset;
            var right = x[cell.Column + cell.Columns - 1];
            var bottom = y[cell.Row + cell.Rows - 1];
            result[i] = new DrawChain(this, new PixelRect(left, top,
                right.Offset - left + right.Span, bottom.Offset - top + bottom.Span));
        }
        return result;
    }
}
