namespace WindowsTweakingFramework;

/// <summary>Preferred location outside native Start or along the display's work area.</summary>
public enum StartAnchor
{
    Above, Below, Left, Right,
    ScreenTopLeft, ScreenTop, ScreenTopRight, ScreenLeft, ScreenRight,
    ScreenBottomLeft, ScreenBottom, ScreenBottomRight
}

/// <summary>Presentation options anchored to the item that requested the menu.</summary>
public interface IMenuHost
{
    string Id { get; }
    IReadOnlyList<MenuEntry> Items { get; }
    void ShowMenu(string id);
    void ShowMenu(IReadOnlyList<MenuEntry> entries);
    void ShowPalette(Func<string, IReadOnlyList<MenuEntry>> search, PaletteTheme? theme = null,
        PalettePreview? preview = null, QuerySession? queries = null);
    void ShowNativeStartMenu();
}

/// <summary>One plugin's contribution to a named menu on this screen.</summary>
public interface IMenu : IDisposable
{
    string Id { get; }
    PluginMetadata Owner { get; }
    int Order { get; set; }
    bool Visible { get; set; }
}
