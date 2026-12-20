using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Drawing.Components;

namespace WindowsTaskbarFramework.Core.Interface;

public sealed record PaletteEntry(string Label, string Category, Action Run, string Glyph = "\uE756");

public sealed record PaletteTheme(Color Background, Color Input, Color Accent, Color Muted, Paint Selection)
{
    public static PaletteTheme Default { get; } = new(new(24, 27, 28), new(32, 35, 38),
        new(125, 186, 218), new(173, 184, 195), new Color(41, 52, 59));
}

/// <summary>Placement handle shared by widgets and icons.</summary>
public interface IItem : IRegistration
{
    IRegion Region { get; }
    void ShowStartMenu(string id = IStartMenu.DefaultId);
    void ShowMenu(string id);
    void ShowMenu(IReadOnlyList<LauncherEntry> entries);
    void ShowPalette(Func<string, IReadOnlyList<PaletteEntry>> search, PaletteTheme? theme = null);
}

/// <summary>The container assigns both dimensions and clips drawing to the allocation.</summary>
public interface IIcon : IItem { }

/// <summary>The container chooses placement and how to accommodate the requested size.</summary>
public interface IWidget : IItem
{
    WidgetSizeRequest RequestedSize { get; }
    event Action<WidgetSizeRequest> SizeRequested;
}
