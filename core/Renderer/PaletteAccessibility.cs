namespace WindowsTweakingFramework.Rendering;

// Pure helpers shared by palette rendering and its UI Automation projection.
internal static class PaletteAccessibility
{
    internal static int Id(int generation, int index) => unchecked(generation * 65536 + index);
    internal static int Index(int generation, int id) => unchecked(id - generation * 65536);

    internal static string Name(MenuEntry? entry, PaletteResult? result)
    {
        if (entry != null)
            return string.Join(", ", new[] { entry.Label, entry.Subtitle, entry.Description, entry.Category }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
        if (result == null) return "";
        return result.Run == null ? result.Heading : $"{result.Heading}, {result.ActionLabel}";
    }

    internal static string Status(int count, int selected, string name, string? feedback)
    {
        string status = count == 0 ? "No results" :
            $"{count} {(count == 1 ? "result" : "results")}. {name}, {selected + 1} of {count}";
        return feedback is { Length: > 0 } ? status + ". " + feedback : status;
    }
}
