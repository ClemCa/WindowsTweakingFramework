namespace WindowsTaskbarFramework.Core.Drawing.Components;

public enum Orientation { Horizontal, Vertical }

/// <summary>Auto uses the measured size. Explicit lengths use the drawing API's units.</summary>
public readonly record struct Length
{
    private readonly SizeValue? size;

    private Length(SizeValue value)
    {
        UI.Distance(value.Value);
        size = value;
    }

    public static implicit operator Length(float pixels) => new(pixels);
    public static implicit operator Length(SizeValue value) => new(value);
    internal SizeValue ToSize(float natural) => size ?? (SizeValue)natural;
}

/// <summary>Allocated content area in device-independent pixels. Reads in bindings are reactive.</summary>
public class Layout
{
    internal readonly Signal<float> W = new(0), H = new(0), Dpi = new(1);
    internal readonly Signal<Orientation> Axis = new(Orientation.Horizontal);
    internal readonly Signal<MonitorContext?> Screen = new(null);
    internal Layout() { }
    public MonitorContext Monitor => Screen.Value!;
    public float Width => W.Value;
    public float Height => H.Value;
    public float Scale => Dpi.Value;
    public Orientation Orientation => Axis.Value;
}

internal enum Kind { Row, Column, Grid, Box, Show, Button, Text, Icon, Canvas, Progress }

/// <summary>Build a node once per position. Use getter overloads for values that change.</summary>
public sealed class UiNode
{
    internal UiNode(Kind kind, params UiNode[] children) => (Kind, Children) = (kind, children);
    internal Kind Kind { get; }
    internal UiNode[] Children { get; }
    internal Func<string>? Content { get; init; }
    internal Func<Layout, UiNode>? Build { get; init; }
    internal Func<UiNode?>? Branch { get; init; }
    internal Action<DrawContext>? Paint { get; init; }
    internal Action? Click { get; init; }
    internal Func<float>? Progress { get; init; }
    internal Func<Length> W = () => UI.Auto, H = () => UI.Auto;
    internal Func<float> FontHeight = () => 14;
    internal Func<Typeface> Face = () => Typeface.Default;
    internal Func<Alignment>? Placement, ContentPlacement;
    internal Func<Shadow?>? Effect;
    internal Func<Gradient>? Ramp;
    internal Func<PixelSize>? MeasureContent;
    internal Func<Color> Tint = () => Colors.White;
    internal float Spacing, Inset;
    internal Length[] Columns { get; init; } = [];
    internal Length[] Rows { get; init; } = [];
    internal (int Column, int Row)? Position;
    internal int SpanX = 1, SpanY = 1;

    /// <summary>Reserve a zero-based grid position before automatic placement.</summary>
    public UiNode Cell(int column, int row)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(column);
        ArgumentOutOfRangeException.ThrowIfNegative(row);
        Position = (column, row);
        return this;
    }

    public UiNode ColumnSpan(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        SpanX = count;
        return this;
    }

    public UiNode RowSpan(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        SpanY = count;
        return this;
    }

    public UiNode Width(Length value) => Width(() => value);
    public UiNode Width(Func<Length> get) { W = get; return this; }
    public UiNode Height(Length value) => Height(() => value);
    public UiNode Height(Func<Length> get) { H = get; return this; }
    public UiNode Size(Length value) => Width(value).Height(value);
    public UiNode Size(Func<Length> get) => Width(get).Height(get);
    public UiNode FontSize(float value) => FontSize(() => value);
    public UiNode FontSize(Func<float> get) { FontHeight = get; return this; }
    public UiNode Font(Typeface value) => Font(() => value);
    public UiNode Font(Func<Typeface> get) { Face = get; return this; }
    public UiNode Align(Alignment value) => Align(() => value);
    public UiNode Align(Func<Alignment> get) { Placement = get; return this; }
    public UiNode ContentAlign(Alignment value) => ContentAlign(() => value);
    public UiNode ContentAlign(Func<Alignment> get) { ContentPlacement = get; return this; }
    public UiNode Shadow(Shadow value) => Shadow(() => value);
    public UiNode Shadow(Func<Shadow?> get) { Effect = get; return this; }
    public UiNode Gradient(Gradient value) => Gradient(() => value);
    public UiNode Gradient(Func<Gradient> get) { Ramp = get; return this; }
    public UiNode Color(Color value) => Color(() => value);
    public UiNode Color(Func<Color> get) { Tint = get; Ramp = null; return this; }
    public UiNode Gap(float value) { Spacing = UI.Distance(value); return this; }
    public UiNode Padding(float value) { Inset = UI.Distance(value); return this; }
}

public static class UI
{
    internal static float Distance(float value) =>
        float.IsFinite(value) && value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    public static Length Auto => default;
    public static Length Fill => Flex(1);
    public static Length Percent(float value) => new SizeValue(value, SizeUnit.Percent);
    public static Length Flex(float weight) => new SizeValue(weight, SizeUnit.Weight);

    public static Signal<T> Signal<T>(T initial) => new(initial);

    public static UiNode Button(UiNode child, Action onClick) =>
        new(Kind.Button, child) { Click = onClick, Tint = () => new Color(255, 255, 255, 32) };

    public static UiNode Text(string text) => Text(() => text);
    public static UiNode Text(Func<string> text) => new(Kind.Text) { Content = text };

    public static UiNode Icon(string source) => Icon(() => source);
    public static UiNode Icon(Func<string> source) => new(Kind.Icon) { Content = source };

    public static UiNode ProgressBar(float value) => ProgressBar(() => value);
    public static UiNode ProgressBar(Func<float> value) => new(Kind.Progress) { Progress = value };

    public static UiNode Canvas(Action<DrawContext> paint) =>
        new UiNode(Kind.Canvas) { Paint = paint }.Size(Fill);

    public static UiNode Canvas(Func<PixelSize> measure, Action<DrawContext> paint) =>
        new(Kind.Canvas) { MeasureContent = measure, Paint = paint };

    public static UiNode Row(params UiNode[] children) => new(Kind.Row, children);
    public static UiNode Column(params UiNode[] children) => new(Kind.Column, children);

    public static UiNode Box(Func<Layout, UiNode> build) =>
        new UiNode(Kind.Box) { Build = build }.Size(Fill);

    /// <summary>Measure the returned subtree before placing it. Auto axes receive the available size during measurement.</summary>
    public static UiNode Component(Func<Layout, UiNode> build) => new(Kind.Box) { Build = build };
    public static UiNode Component(Func<UiNode> build) => Component(_ => build());

    public static UiNode Show(Func<bool> when, Func<UiNode> then, Func<UiNode>? otherwise = null) =>
        new(Kind.Show) { Branch = () => when() ? then() : otherwise?.Invoke() };

    /// <summary>Unpositioned children fill available cells left to right, then top to bottom.</summary>
    public static UiNode Grid(Length[] columns, Length[] rows, params UiNode[] children)
    {
        ArgumentOutOfRangeException.ThrowIfZero(columns.Length);
        ArgumentOutOfRangeException.ThrowIfZero(rows.Length);
        return new(Kind.Grid, children) { Columns = [.. columns], Rows = [.. rows] };
    }
}
