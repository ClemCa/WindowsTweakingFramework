using WindowsTweakingFramework.Rendering;

namespace WindowsTweakingFramework;

public abstract partial class Plugin
{
    /// <summary>This plugin's settings page on the current screen.</summary>
    protected SettingsPage Settings => field ??= SettingsPage();

    /// <summary>Omit sharedId for this plugin's own page. Only the contributor naming a shared page needs a title.</summary>
    protected SettingsPage SettingsPage(string? sharedId = null, string? title = null) =>
        new(this, sharedId, title);
}

public sealed class SettingsPage
{
    private readonly Plugin owner;
    public string Id { get; }
    public string? SharedId { get; }
    public string Title
    {
        get
        {
            ContributionRegistry.VerifyThread(owner);
            return owner.Screen.Settings.TitleFor(this);
        }
    }
    internal (bool Shared, string Id) Key => (SharedId != null, Id);
    internal string? Caption { get; }

    internal SettingsPage(Plugin owner, string? sharedId, string? title)
    {
        if (sharedId != null) ArgumentException.ThrowIfNullOrWhiteSpace(sharedId);
        if (title != null) ArgumentException.ThrowIfNullOrWhiteSpace(title);
        this.owner = owner;
        SharedId = sharedId;
        Id = sharedId ?? owner.Id;
        Caption = title ?? (sharedId == null && !string.IsNullOrWhiteSpace(owner.Metadata.Name)
            ? owner.Metadata.Name : null);
    }

    public IDisposable Widget(string id, UiNode content, float height = 56, int order = 0)
    {
        ArgumentNullException.ThrowIfNull(content);
        return Widget(id, _ => content, height, order);
    }

    /// <summary>Add a row in device-independent pixels. Disposing it or unloading removes the row.</summary>
    public IDisposable Widget(string id, Func<Layout, UiNode> build, float height = 56, int order = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(build);
        if (!float.IsFinite(height) || height <= 0) throw new ArgumentOutOfRangeException(nameof(height));
        owner.Stopping.ThrowIfCancellationRequested();
        var scope = owner.CaptureScope();
        return owner.Screen.Settings.Add(new SettingsRow(owner, scope, this, id, build, height, order));
    }
}

internal sealed class SettingsRegistry
{
    private readonly List<SettingsRow> rows = [];
    internal event Action? Changed;
    private readonly Dictionary<(bool Shared, string Id), string> titles = [];
    internal string TitleFor(SettingsPage page) => titles.GetValueOrDefault(page.Key) ?? page.Caption ?? page.Id;
    internal SettingsRow[] Snapshot() => rows.OrderBy(r => r.Page.Title, StringComparer.CurrentCultureIgnoreCase)
        .ThenBy(r => r.Page.Id, StringComparer.Ordinal).ThenBy(r => r.Page.Key.Shared).ThenBy(r => r.Order).ToArray();

    private void UpdateTitle(SettingsPage page)
    {
        // Prefer the matching plugin, then a stable contributor regardless of load order.
        var title = rows.Where(r => r.Page.Key == page.Key && r.Page.Caption != null)
            .OrderByDescending(r => r.Owner.Id == page.Id)
            .ThenBy(r => r.Owner.Id, StringComparer.Ordinal)
            .ThenBy(r => r.Page.Caption, StringComparer.Ordinal)
            .FirstOrDefault()?.Page.Caption;
        if (title == null) titles.Remove(page.Key);
        else titles[page.Key] = title;
    }

    internal IDisposable Add(SettingsRow row)
    {
        foreach (var other in rows)
        {
            if (other.Page.Key != row.Page.Key) continue;
            if (other.Owner == row.Owner && other.Id == row.Id)
                throw new InvalidOperationException($"Duplicate settings widget '{row.Id}'.");
        }
        rows.Add(row);
        UpdateTitle(row.Page);
        row.Scope.Cleanup.Add(row.Dispose);
        Changed?.Invoke();
        return row;
    }

    internal void Remove(SettingsRow row)
    {
        if (!rows.Remove(row)) return;
        UpdateTitle(row.Page);
        row.Scope.Cleanup.Remove(row.Dispose);
        try { row.Unmount(); }
        finally { Changed?.Invoke(); }
    }
}

internal sealed class SettingsRow(Plugin owner, Desktop.CallbackScope scope, SettingsPage page,
    string id, Func<Layout, UiNode> build, float height, int order) : IDisposable
{
    internal Plugin Owner => owner;
    internal Desktop.CallbackScope Scope => scope;
    internal SettingsPage Page => page;
    internal string Id => id;
    internal float Height => height;
    internal int Order => order;
    internal Widget? Content { get; private set; }
    private bool disposed;

    internal void Invoke(Action action)
    {
        if (disposed || scope.Closed || owner.Stopping.IsCancellationRequested) return;
        using var restore = scope.Enter();
        try { action(); }
        catch (Exception error) when (owner.Screen.ReportFailure != null)
        {
            Dispose();
            owner.Screen.ReportFailure(owner.Id, error);
        }
    }

    internal void Render(BarRenderer renderer, DrawChain area, List<DrawBatch> batches, Action invalidate,
        SettingsContrast? contrast = null) =>
        Invoke(() =>
        {
            if (Content == null)
            {
                Content = new Widget(new Layout(), build, renderer.MeasureText);
                Content.Invalidated += invalidate;
            }
            batches.AddRange(Content.Record(area, Orientation.Vertical, contrast));
        });

    internal void Unmount()
    {
        var widget = Content;
        Content = null;
        if (widget == null) return;
        using var restore = scope.Enter();
        try { widget.Dispose(); }
        catch (Exception error) when (owner.Screen.ReportFailure != null)
        {
            owner.Screen.ReportFailure(owner.Id, error);
        }
    }

    public void Dispose()
    {
        ContributionRegistry.VerifyThread(owner);
        if (disposed) return;
        disposed = true;
        owner.Screen.Settings.Remove(this);
    }
}
