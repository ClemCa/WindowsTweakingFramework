using WindowsTweakingFramework.Animation;

namespace WindowsTweakingFramework;

public enum Orientation { Horizontal, Vertical }

/// <summary>Called on entry (true) and exit (false). In variants include targets above this node.</summary>
internal sealed record Interaction(Action<bool>? Hover = null, Action<bool>? InHover = null,
    Action<bool>? Pressed = null, Action<bool>? InPressed = null, Motion? Animation = null);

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
    internal Layout(Layout source) =>
        (W, H, Dpi, Axis, Screen) = (source.W, source.H, source.Dpi, source.Axis, source.Screen);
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
    internal string? TextSample;
    internal Func<Layout, UiNode>? Build { get; init; }
    internal Func<CancellationToken, Task<UiNode>>? Load { get; init; }
    internal Func<UiNode?>? Branch { get; init; }
    internal Action<DrawContext>? Paint { get; init; }
    internal Action? Click { get; init; }
    internal string? AccessibleName { get; private set; }
    /// <summary>Supply a spoken name for a control with no useful text, such as an icon button.</summary>
    public UiNode Label(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        AccessibleName = name;
        return this;
    }
    internal Action? Context { get; private set; }
    internal Interaction? Events { get; init; }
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
    public UiNode ContextMenu(Action open) { Context = open ?? throw new ArgumentNullException(nameof(open)); return this; }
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

    private static Interaction? Events(Action<bool>? onHover, Action<bool>? inHover,
        Action<bool>? onPressed, Action<bool>? inPressed, Motion? animation) =>
        onHover == null && inHover == null && onPressed == null && inPressed == null && animation == null
            ? null : new(onHover, inHover, onPressed, inPressed, animation);

    public static UiNode Button(UiNode child, Action onClick,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Button, child)
        {
            Click = onClick, Tint = () => new Color(255, 255, 255, 32),
            Events = Events(onHover, inHover, onPressed, inPressed, animation)
        };

    public static UiNode Text(string text,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        Text(() => text, onHover, inHover, onPressed, inPressed, animation);

    public static UiNode Text(Func<string> text,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Text) { Content = text, Events = Events(onHover, inHover, onPressed, inPressed, animation) };

    public static UiNode Icon(string source,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        Icon(() => source, onHover, inHover, onPressed, inPressed, animation);

    public static UiNode Icon(Func<string> source,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Icon) { Content = source, Events = Events(onHover, inHover, onPressed, inPressed, animation) };

    public static UiNode ProgressBar(float value,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        ProgressBar(() => value, onHover, inHover, onPressed, inPressed, animation);

    public static UiNode ProgressBar(Func<float> value,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Progress) { Progress = value, Events = Events(onHover, inHover, onPressed, inPressed, animation) };

    public static UiNode Canvas(Action<DrawContext> paint,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new UiNode(Kind.Canvas) { Paint = paint, Events = Events(onHover, inHover, onPressed, inPressed, animation) }.Size(Fill);

    public static UiNode Canvas(Func<PixelSize> measure, Action<DrawContext> paint,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Canvas) { MeasureContent = measure, Paint = paint, Events = Events(onHover, inHover, onPressed, inPressed, animation) };

    public static UiNode Row(params UiNode[] children) => new(Kind.Row, children);
    public static UiNode Column(params UiNode[] children) => new(Kind.Column, children);
    public static UiNode Row(UiNode[] children,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Row, children) { Events = Events(onHover, inHover, onPressed, inPressed, animation) };

    public static UiNode Column(UiNode[] children,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Column, children) { Events = Events(onHover, inHover, onPressed, inPressed, animation) };

    public static UiNode Box(Func<Layout, UiNode> build,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new UiNode(Kind.Box) { Build = build, Events = Events(onHover, inHover, onPressed, inPressed, animation) }.Size(Fill);

    /// <summary>Measure the returned subtree before placing it. Auto axes receive the available size during measurement.</summary>
    public static UiNode Component(Func<Layout, UiNode> build,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Box) { Build = build, Events = Events(onHover, inHover, onPressed, inPressed, animation) };

    public static UiNode Component(Func<UiNode> build,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        Component(_ => build(), onHover, inHover, onPressed, inPressed, animation);

    /// <summary>Load once when mounted. Keep the placeholder until ready and cancel on removal.</summary>
    public static UiNode OnDemand(Func<CancellationToken, Task<UiNode>> load, UiNode? placeholder = null)
    {
        ArgumentNullException.ThrowIfNull(load);
        placeholder ??= Row();
        return new(Kind.Box) { Build = _ => placeholder, Load = load };
    }

    public static UiNode OnDemand(Func<Task<UiNode>> load, UiNode? placeholder = null) =>
        OnDemand(_ => load(), placeholder);

    public static UiNode Show(Func<bool> when, Func<UiNode> then, Func<UiNode>? otherwise = null,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null) =>
        new(Kind.Show) { Branch = () => when() ? then() : otherwise?.Invoke(), Events = Events(onHover, inHover, onPressed, inPressed, animation) };

    /// <summary>Unpositioned children fill available cells left to right, then top to bottom.</summary>
    public static UiNode Grid(Length[] columns, Length[] rows, params UiNode[] children)
        => Grid(columns, rows, children, onHover: null);

    public static UiNode Grid(Length[] columns, Length[] rows, UiNode[] children,
        Action<bool>? onHover = null, Action<bool>? inHover = null,
        Action<bool>? onPressed = null, Action<bool>? inPressed = null, Motion? animation = null)
    {
        ArgumentOutOfRangeException.ThrowIfZero(columns.Length);
        ArgumentOutOfRangeException.ThrowIfZero(rows.Length);
        return new(Kind.Grid, children)
        {
            Columns = [.. columns], Rows = [.. rows],
            Events = Events(onHover, inHover, onPressed, inPressed, animation)
        };
    }
}
