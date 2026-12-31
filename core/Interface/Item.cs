namespace WindowsTweakingFramework;

public sealed record MenuEntry(string Label, string Category, Action Run, string Glyph = "\uE756")
{
    public MenuEntry(string label, Action run) : this(label, "Action", run) { }
    public double Confidence { get; init; }
    public string? Icon { get; init; }
    public string? Id { get; init; }
    internal string? Subtitle { get; init; }
    internal string? Description { get; init; }
}

public sealed record AppMenu(string Name, string Icon, string? Description, string LastLaunch,
    string Launches, string? Installed, IReadOnlyList<MenuEntry> Actions);

/// <summary>Return null to show normal search results.</summary>
public delegate PaletteResult? PalettePreview(string query, DrawContext area);

/// <summary>Run returns true to close the palette, false to redraw it with feedback.</summary>
public sealed record PaletteResult(string Heading, Func<IPaletteAction, bool>? Run = null, string ActionLabel = "Run",
    double Confidence = 1, Action<DrawContext, float, float>? RightDrag = null,
    Action<DrawContext, float>? Scroll = null, string? InputHint = null);

internal interface IDeferredPaletteAction
{
    Task<bool>? Completion { get; set; }
    DrawContext CreateImage();
}

public interface IPaletteAction
{
    bool CopyText(string text);
    bool CopyImage(Action<DrawContext>? draw = null);
    string? Feedback { get; set; }
}

public sealed partial record PaletteTheme(Color Background, Color Input, Color Accent, Color Muted, Paint Selection)
{
    public Color Foreground { get; init; } = Colors.White;
    public string? Title { get; init; }
    public string? SearchHint { get; init; }
    public bool TabToConfirm { get; init; }
    public bool HighlightMatches { get; init; }
    public static PaletteTheme Default { get; } = new(Rendering.Chrome.Navy, Rendering.Chrome.Panel,
        Rendering.Chrome.Cyan, Rendering.Chrome.Muted, Rendering.Chrome.Selected);
}

/// <summary>Placement handle shared by widgets and icons.</summary>
public interface IItem : IRegistration
{
    IRegion Region { get; }
    void ShowNativeStartMenu();
    void ShowMenu(IReadOnlyList<MenuEntry> entries);
    void ShowMenu(string id);
    void ShowMenu(AppMenu menu);
    void ShowPalette(Func<string, IReadOnlyList<MenuEntry>> search, PaletteTheme? theme = null,
        PalettePreview? preview = null, QuerySession? queries = null);
}

/// <summary>The container assigns both dimensions and clips drawing to the allocation.</summary>
public interface IIcon : IItem { }

/// <summary>The container chooses placement and how to accommodate the requested size.</summary>
public interface IWidget : IItem
{
    WidgetLayout Layout { get; }
    CancellationToken Stopping { get; }
    Task RunAsync<T>(Func<CancellationToken, Task<T>> compute, Action<T> apply);
    IWidget Width(Length value) { Layout.RequestWidth(value); return this; }
    IWidget Height(Length value) { Layout.RequestHeight(value); return this; }
    IWidget Width(Func<Length> get) { Layout.RequestWidth(get); return this; }
    IWidget Height(Func<Length> get) { Layout.RequestHeight(get); return this; }
    WidgetSizeRequest RequestedSize { get; }
    event Action<WidgetSizeRequest> SizeRequested;
}
