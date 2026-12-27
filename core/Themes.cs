using WindowsTweakingFramework.Rendering;

namespace WindowsTweakingFramework;

/// <summary>Read live colors in a binding. A with-expression takes an independent snapshot.</summary>
public sealed record Theme
{
    private enum Slot { Background, Surface, Tile, Border, Divider, Foreground, Muted, Accent, Selection, Pressed }
    private readonly Color[] colors = [Chrome.Navy, Chrome.Panel, Chrome.Tile, Chrome.Border, Chrome.Divider,
        Chrome.Foreground, Chrome.Muted, Chrome.Cyan, Chrome.Selected, Chrome.Pressed];
    private readonly Dependency[]? dependencies;
    private readonly int thread;

    public static Theme Default { get; } = new();
    public Theme() { }
    internal Theme(ThemeRegistry registry)
    {
        Registry = registry;
        thread = Environment.CurrentManagedThreadId;
        dependencies = colors.Select(_ => new Dependency()).ToArray();
    }

    internal ThemeRegistry? Registry { get; }

    private Theme(Theme source)
    {
        if (source.dependencies != null) source.Verify();
        colors = (Color[])source.colors.Clone();
        if (source.dependencies == null) return;
        foreach (var dependency in source.dependencies) Dependency.Read(dependency);
    }

    private void Verify()
    {
        if (thread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Read a live theme on its owning screen thread.");
    }

    private Color Read(Slot slot)
    {
        if (dependencies != null)
        {
            Verify();
            Dependency.Read(dependencies[(int)slot]);
        }
        return colors[(int)slot];
    }

    // Install every color before notifying any reader, including readers of forwarded themes.
    internal void Apply(Theme source, List<Dependency>? changes)
    {
        for (int i = 0; i < colors.Length; i++)
        {
            if (colors[i] == source.colors[i]) continue;
            colors[i] = source.colors[i];
            changes?.Add(dependencies![i]);
        }
    }

    public Color Background { get => Read(Slot.Background); init => colors[(int)Slot.Background] = value; }
    public Color Surface { get => Read(Slot.Surface); init => colors[(int)Slot.Surface] = value; }
    public Color Tile { get => Read(Slot.Tile); init => colors[(int)Slot.Tile] = value; }
    public Color Border { get => Read(Slot.Border); init => colors[(int)Slot.Border] = value; }
    public Color Divider { get => Read(Slot.Divider); init => colors[(int)Slot.Divider] = value; }
    public Color Foreground { get => Read(Slot.Foreground); init => colors[(int)Slot.Foreground] = value; }
    public Color Muted { get => Read(Slot.Muted); init => colors[(int)Slot.Muted] = value; }
    public Color Accent { get => Read(Slot.Accent); init => colors[(int)Slot.Accent] = value; }
    public Color Selection { get => Read(Slot.Selection); init => colors[(int)Slot.Selection] = value; }
    public Color Pressed { get => Read(Slot.Pressed); init => colors[(int)Slot.Pressed] = value; }

    public PaletteTheme Palette() => new(Background, Surface, Accent, Muted, Selection) { Foreground = Foreground };
}

public sealed record ThemeInfo(string Id, string Name, PluginMetadata Owner);

public interface IThemeContribution : IDisposable
{
    Theme Theme { get; }
    void Update(Func<Theme, Theme> update);
}

public interface IThemes
{
    IReadOnlySignal<IReadOnlyList<ThemeInfo>> Available { get; }
    IThemeContribution Add(string id, string name, Theme theme);
    Theme Get(string id);
    Theme Get(Func<string> id);
}

public abstract partial class Plugin
{
    protected IThemes Themes => field ??= new ThemeCollection(this);
}

internal sealed class ThemeCollection(Plugin owner) : IThemes
{
    private readonly Dictionary<(HashSet<Action> Scope, string Id), Theme> lookups = [];

    public IThemeContribution Add(string id, string name, Theme theme)
    {
        ContributionRegistry.VerifyThread(owner);
        return owner.Screen.Themes.Add(owner, id, name, theme);
    }

    public IReadOnlySignal<IReadOnlyList<ThemeInfo>> Available
    {
        get { ContributionRegistry.VerifyThread(owner); return owner.Screen.Themes; }
    }

    public Theme Get(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        var scope = owner.CaptureScope();
        var key = (scope.Cleanup, id);
        if (lookups.TryGetValue(key, out var theme)) return theme;
        theme = owner.Screen.Themes.Lookup(scope, () => id);
        lookups.Add(key, theme);
        scope.Cleanup.Add(() => lookups.Remove(key));
        return theme;
    }

    public Theme Get(Func<string> id)
    {
        ArgumentNullException.ThrowIfNull(id);
        var scope = owner.CaptureScope();
        var registry = owner.Screen.Themes;
        string selected = "";
        Binding binding = null!;
        binding = new(() =>
        {
            if (scope.Closed || owner.Stopping.IsCancellationRequested) return;
            using var restore = scope.Enter();
            try
            {
                selected = binding.Read(id);
                registry.Refresh();
            }
            catch (Exception e) { owner.Screen.ReportFailure?.Invoke(owner.Id, e); }
        });
        scope.Cleanup.Add(binding.Dispose);
        selected = binding.Read(id);
        return registry.Lookup(scope, () => selected);
    }
}

internal sealed class ThemeRegistry : IReadOnlySignal<IReadOnlyList<ThemeInfo>>
{
    private readonly Signal<IReadOnlyList<ThemeInfo>> available = new([]);
    private readonly Dictionary<string, Entry> entries = [];
    private readonly Dictionary<Theme, Func<Theme>> sources = new(ReferenceEqualityComparer.Instance);
    public IReadOnlyList<ThemeInfo> Value => available.Value;

    internal Theme Lookup(Desktop.CallbackScope scope, Func<string> id)
    {
        var theme = new Theme(this);
        Theme Resolve() => entries.GetValueOrDefault(id() ?? "")?.Theme ?? Theme.Default;
        // A new lookup has no readers or forwarders yet. Copy the already resolved colors.
        theme.Apply(Resolve(), null);
        sources.Add(theme, Resolve);
        scope.Cleanup.Add(() =>
        {
            sources.Remove(theme);
            Refresh();
        });
        return theme;
    }

    internal IThemeContribution Add(Plugin owner, string id, string name, Theme source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (id.Contains('/')) throw new ArgumentException("Use a local theme ID without '/'.", nameof(id));
        Check(source);
        var info = new ThemeInfo($"{owner.Id}/{id}", name, owner.Metadata);
        var scope = owner.CaptureScope();
        var entry = new Entry(this, owner, scope, info, source);
        entries.Add(info.Id, entry);
        sources.Add(entry.Theme, () => entry.Source);
        scope.Cleanup.Add(entry.Dispose);
        Refresh(true);
        return entry;
    }

    private void Check(Theme source)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.Registry != null && source.Registry != this)
            throw new InvalidOperationException("Cannot forward a live theme from another screen.");
    }

    // Follow links only when the catalog, selection or colors change. Drawing reads cached colors.
    internal void Refresh(bool catalogChanged = false)
    {
        List<Dependency> changes = [];
        HashSet<Theme> path = new(ReferenceEqualityComparer.Instance);
        foreach (var target in sources.Keys)
        {
            path.Clear();
            var source = target;
            while (source.Registry != null)
            {
                if (!path.Add(source) || !sources.TryGetValue(source, out var next))
                {
                    source = Theme.Default;
                    break;
                }
                source = next();
            }
            target.Apply(source, changes);
        }
        if (catalogChanged) available.Value = Array.AsReadOnly(entries.Values.Select(e => e.Info).ToArray());
        foreach (var change in changes) change.Notify();
    }

    private sealed class Entry(ThemeRegistry registry, Plugin owner, Desktop.CallbackScope scope,
        ThemeInfo info, Theme source) : IThemeContribution
    {
        private bool disposed;
        internal ThemeInfo Info { get; } = info;
        internal Theme Source { get; private set; } = source;
        public Theme Theme { get; } = new(registry);

        public void Update(Func<Theme, Theme> update)
        {
            ContributionRegistry.VerifyThread(owner);
            ObjectDisposedException.ThrowIf(disposed || scope.Closed, this);
            ArgumentNullException.ThrowIfNull(update);
            var next = update(Theme with { });
            ObjectDisposedException.ThrowIf(disposed || scope.Closed, this);
            registry.Check(next);
            Source = next;
            registry.Refresh();
        }

        public void Dispose()
        {
            ContributionRegistry.VerifyThread(owner);
            if (disposed) return;
            disposed = true;
            scope.Cleanup.Remove(Dispose);
            registry.entries.Remove(Info.Id);
            registry.sources.Remove(Theme);
            registry.Refresh(true);
        }
    }
}
