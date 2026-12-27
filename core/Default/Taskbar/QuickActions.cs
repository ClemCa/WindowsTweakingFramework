using WindowsTweakingFramework.Windows;

namespace WindowsTweakingFramework.BuiltIn;

internal static class QuickActions
{
    // Keep only identifiers, never callbacks or plugin instances from an earlier menu.
    private static readonly List<(string Category, string Label)> Recent = [];

    public static void Open(IMenuHost launcher, IReadOnlyList<ApplicationWindow> applications, IReadOnlyList<ShellLink> pins,
        IReadOnlyList<ShellLink> recent, IReadOnlyList<ShellLink> apps, PaletteTheme theme, QuerySession processors)
    {
        List<PaletteEntry> entries =
        [
            new("Open Start menu", "Action", () => launcher.ShowStartMenu(), "\uE71D"),
            new(AllApps.Label, "Action", () => launcher.ShowStartMenu(AllApps.MenuId), AllApps.Glyph),
            new("Quick settings", "Action", ShellActions.QuickSettings, "\uE713"),
            new("Show desktop", "Action", ShellActions.ShowDesktop, "\uE7F4"),
            new("Task view", "Action", ShellActions.TaskView, "\uE7C4"),
            new("Notifications and calendar", "Action", ShellActions.Notifications, "\uE787"),
            new("Windows Search", "Action", ShellActions.Search, "\uE721"),
            new("Open Windows settings", "Action", () => new ShellLink("Settings", "ms-settings:").Launch(), "\uE713")
        ];
        entries.AddRange(launcher.Entries.Select(e => new PaletteEntry(e.Label, "Action", e.Launch)));
        var links = recent.Concat(pins).DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        entries.AddRange(links.Select(p => AllApps.Entry(p) with { Category = "Pinned", Glyph = "\uE718" }));
        entries.AddRange(applications.Select(w => new PaletteEntry(w.Title, "Window", () => w.Activate(), "\uE737")
            { Icon = w.Executable is { } path ? ShellLinks.Icon(path) : null }));
        entries.AddRange(apps.Where(e => !links.Any(p =>
                string.Equals(p.Name, e.Name, StringComparison.OrdinalIgnoreCase)))
            .Select(AllApps.Entry));
        var ranked = Prioritize(entries, recent.Select(p => p.Name));
        launcher.ShowPalette(query => Match(ranked, query), theme, queries: processors);
    }

    internal static IReadOnlyList<PaletteEntry> Prioritize(List<PaletteEntry> entries, IEnumerable<string> seeds)
    {
        List<PaletteEntry> top = [];
        lock (Recent)
        {
            foreach (var key in Recent.Concat(seeds.Select(name => ("Pinned", name))).Distinct())
            {
                var match = entries.Find(e => (e.Category, e.Label) == key);
                if (match == null) continue;
                top.Add(match);
                if (top.Count == 3) break;
            }
        }
        return top.Concat(entries.Except(top)).Select(entry => entry with
        {
            Category = top.Contains(entry) ? "Recent" : entry.Category,
            Run = () =>
            {
                entry.Run();
                lock (Recent)
                {
                    var key = (entry.Category, entry.Label);
                    Recent.Remove(key);
                    Recent.Insert(0, key);
                    if (Recent.Count > 3) Recent.RemoveAt(3);
                }
            }
        }).ToArray();
    }

    internal static IReadOnlyList<PaletteEntry> Match(IReadOnlyList<PaletteEntry> entries, string query)
    {
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (terms.Length == 0) return entries;
        return entries.Select(e => (Entry: e, Score: Score(e.Label, terms)))
            .Where(m => m.Score >= 0).OrderByDescending(m => m.Score)
            .ThenBy(m => m.Entry.Label.Length).Select(m => m.Entry with { Confidence = m.Score }).ToArray();
    }

    // Prefer exact names, consecutive letters and word starts; allow initials and gaps.
    private static double Score(string label, string[] terms)
    {
        double total = 0;
        foreach (var term in terms)
        {
            if (label.Equals(term, StringComparison.OrdinalIgnoreCase)) { total += 1; continue; }
            int contiguous = label.IndexOf(term, StringComparison.OrdinalIgnoreCase);
            if (contiguous >= 0)
            {
                total += contiguous == 0 ? .85 : !char.IsLetterOrDigit(label[contiguous - 1]) ? .8 : .7;
                continue;
            }
            int best = -1;
            for (int start = 0; start < label.Length; start++)
            {
                if (char.ToUpperInvariant(label[start]) != char.ToUpperInvariant(term[0])) continue;
                int score = start == 0 ? 60 : !char.IsLetterOrDigit(label[start - 1]) ? 45 : 10;
                int matched = 1;
                for (int j = start + 1; j < label.Length && matched < term.Length; j++)
                {
                    if (char.ToUpperInvariant(label[j]) != char.ToUpperInvariant(term[matched])) { score--; continue; }
                    score += !char.IsLetterOrDigit(label[j - 1]) || char.IsUpper(label[j]) ? 22 : 6;
                    matched++;
                }
                if (matched == term.Length) best = Math.Max(best, Math.Clamp(score, 1, 300));
            }
            if (best < 0) return -1;
            total += .1 + best / 500d;
        }
        return total / terms.Length;
    }
}
