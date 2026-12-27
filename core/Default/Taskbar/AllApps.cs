using WindowsTweakingFramework.Windows;

namespace WindowsTweakingFramework.BuiltIn;

internal static class AllApps
{
    internal const string MenuId = "all-apps";
    internal const string Label = "All apps";
    internal const string Glyph = "\uECAA";

    internal static void Open(IMenuHost host, IReadOnlyList<ShellLink> apps, PaletteTheme theme)
    {
        var entries = apps.DistinctBy(app => app.Path, StringComparer.OrdinalIgnoreCase)
            .OrderBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(Entry).ToArray();
        host.ShowPalette(query => QuickActions.Match(entries, query),
            theme with { Title = Label, SearchHint = "Search installed apps" });
    }

    internal static PaletteEntry Entry(ShellLink app) => new(app.Name, "App", () => app.Launch(), Glyph) { Icon = app.Icon };
}
