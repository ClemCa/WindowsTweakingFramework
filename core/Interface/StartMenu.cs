namespace WindowsTweakingFramework;

public sealed record LauncherEntry(string Label, Action Launch);

/// <summary>Presentation options anchored to the item that requested the menu.</summary>
public interface IMenuHost
{
    string Id { get; }
    IReadOnlyList<LauncherEntry> Entries { get; }
    void ShowMenu(IReadOnlyList<LauncherEntry> entries);
    void ShowPalette(Func<string, IReadOnlyList<PaletteEntry>> search, PaletteTheme? theme = null,
        PalettePreview? preview = null, QuerySession? queries = null);
    void ShowStartMenu(string id = IStartMenu.DefaultId);
    void ShowNativeStartMenu();
}

/// <summary>One plugin's contribution to a named menu on this screen.</summary>
public interface IStartMenu : IDisposable
{
    const string DefaultId = "start";
    string Id { get; }
    PluginMetadata Owner { get; }
    int Order { get; set; }
    bool Visible { get; set; }
}
