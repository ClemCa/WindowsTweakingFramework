namespace WindowsTaskbarFramework.Core.Drawing;

public enum AlignAxis { Start, Center, End }

public readonly record struct Alignment(AlignAxis Horizontal, AlignAxis Vertical)
{
    public static Alignment TopLeft => default;
    public static Alignment Top => new(AlignAxis.Center, AlignAxis.Start);
    public static Alignment TopRight => new(AlignAxis.End, AlignAxis.Start);
    public static Alignment Left => new(AlignAxis.Start, AlignAxis.Center);
    public static Alignment Center => new(AlignAxis.Center, AlignAxis.Center);
    public static Alignment Right => new(AlignAxis.End, AlignAxis.Center);
    public static Alignment BottomLeft => new(AlignAxis.Start, AlignAxis.End);
    public static Alignment Bottom => new(AlignAxis.Center, AlignAxis.End);
    public static Alignment BottomRight => new(AlignAxis.End, AlignAxis.End);

    internal static float Offset(AlignAxis axis, float remaining) => axis switch
    {
        AlignAxis.Start => 0,
        AlignAxis.Center => remaining / 2,
        AlignAxis.End => remaining,
        _ => throw new ArgumentOutOfRangeException(nameof(axis))
    };
}

public sealed record Typeface(string Family = "Segoe UI", int Weight = 400, bool Italic = false)
{
    public static readonly Typeface Default = new();
}

/// <summary>Logical pixel offsets and Gaussian standard deviation.</summary>
public readonly record struct Shadow(Color Color, float X = 0, float Y = 2, float Blur = 3);

/// <summary>Linear angles increase clockwise from left-to-right. Radial gradients follow the bounds.</summary>
public sealed record Gradient(Color Start, Color End, float Angle = 0, bool IsRadial = false)
{
    public static Gradient Linear(Color start, Color end, float angle = 0) => new(start, end, angle);
    public static Gradient Radial(Color center, Color edge) => new(center, edge, IsRadial: true);
}

public readonly record struct Paint(Color Color, Gradient? Gradient = null)
{
    public static implicit operator Paint(Color color) => new(color);
    public static implicit operator Paint(Gradient gradient) => new(gradient.Start, gradient);
}
