using WindowsTweakingFramework.Rendering;
using System.Runtime.CompilerServices;

namespace WindowsTweakingFramework.Hosting;

internal sealed partial class ScreenThread
{
    private readonly List<MenuContribution> menus = [];
    private readonly HashSet<string> opening = [];

    private sealed class MenuContribution(ScreenThread screen, Plugin owner, string id,
        int order, Func<IReadOnlyList<LauncherEntry>> entries, Action<IMenuHost>? open) : IStartMenu
    {
        internal readonly Desktop.CallbackScope Scope = owner.CaptureScope();
        public PluginMetadata Owner => owner.Metadata;
        internal bool BelongsTo(Plugin plugin) => owner == plugin;
        public string Id => id;
        public int Order
        {
            get { screen.VerifyMenuAccess(); return field; }
            set { screen.VerifyMenuAccess(); field = value; }
        } = order;
        public Action<IMenuHost>? Open => open;
        public bool Visible
        {
            get { screen.VerifyMenuAccess(); return field; }
            set
            {
                screen.VerifyMenuAccess();
                field = value;
                if (!value) Close();
            }
        } = true;
        public bool Active => Visible && !Scope.Closed && screen.menus.Contains(this);
        public void Close()
        {
            if (Open != null)
                foreach (var window in screen.Windows) window.ClosePalette(this);
        }
        public IReadOnlyList<LauncherEntry> Entries() => entries();

        // Keep a launch delegate only while both the menu and the snapshot exist.
        private readonly ConditionalWeakTable<object, Action> launches = new();
        internal LauncherEntry Snapshot(LauncherEntry entry)
        {
            var key = new object();
            launches.Add(key, entry.Launch);
            return new(entry.Label, Bind(new(this), key));
        }

        private static Action Bind(WeakReference<MenuContribution> target, object key) => () =>
        {
            if (!target.TryGetTarget(out var menu) || !menu.Active ||
                !menu.launches.TryGetValue(key, out var launch)) return;
            using var invocation = menu.Scope.Enter();
            try { launch(); }
            catch (Exception e) { menu.Report(e); }
        };

        private void Report(Exception error)
        {
            if (screen.ReportFailure is { } report) report(Owner.Id, error);
            else System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
        }

        public void Dispose()
        {
            screen.VerifyMenuAccess();
            Scope.Cleanup.Remove(Dispose);
            if (screen.menus.Remove(this)) Close();
        }
    }

    private void VerifyMenuAccess()
    {
        if (!CheckAccess()) throw new InvalidOperationException("Use the owning screen thread.");
    }

    internal IStartMenu AddStartMenu(Plugin owner, string id, int order,
        Func<IReadOnlyList<LauncherEntry>> entries, Action<IMenuHost>? open = null)
    {
        VerifyMenuAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(entries);
        var menu = new MenuContribution(this, owner, id, order, entries, open);
        menu.Scope.Cleanup.Add(menu.Dispose);
        menus.Add(menu);
        return menu;
    }

    internal void RemoveStartMenus(Plugin owner)
    {
        foreach (var menu in menus.Where(m => m.BelongsTo(owner)).ToArray()) menu.Dispose();
    }

    private sealed class MenuHost(ScreenThread screen, MenuContribution menu, BarWindow bar, Widget button) : IMenuHost
    {
        private IReadOnlyList<LauncherEntry>? entries;
        public string Id => menu.Id;
        public IReadOnlyList<LauncherEntry> Entries => entries ??= screen.GetStartMenuEntries(Id);
        public void ShowMenu(IReadOnlyList<LauncherEntry> items)
        {
            if (menu.Active) bar.ShowMenu(button, items);
        }
        public void ShowPalette(Func<string, IReadOnlyList<PaletteEntry>> search, PaletteTheme? theme = null,
            PalettePreview? preview = null, QuerySession? queries = null)
        {
            if (menu.Active) bar.ShowPalette(button, search, theme, preview, menu, queries);
        }
        public void ShowStartMenu(string id = IStartMenu.DefaultId)
        {
            if (menu.Active) bar.ShowStartMenu(button, id, nativeFallback: id == IStartMenu.DefaultId);
        }
        public void ShowNativeStartMenu()
        {
            if (menu.Active) bar.ShowNativeStartMenu();
        }
    }

    internal bool TryOpenMenu(string id, BarWindow bar, Widget button)
    {
        VerifyMenuAccess();
        if (!opening.Add(id)) throw new InvalidOperationException($"Recursive menu request: {id}");
        try
        {
            foreach (var menu in menus.Where(m => m.Id == id && m.Open != null).OrderBy(m => m.Order))
            {
                if (!menu.Active) continue;
                using var restore = menu.Scope.Enter();
                try
                {
                    menu.Open!(new MenuHost(this, menu, bar, button));
                    return true;
                }
                catch (Exception error) when (ReportFailure != null)
                {
                    menu.Close();
                    ReportFailure(menu.Owner.Id, error);
                }
            }
            return false;
        }
        finally { opening.Remove(id); }
    }

    /// <summary>Snapshot visible contributions in order, breaking ties by registration time.</summary>
    public IReadOnlyList<LauncherEntry> GetStartMenuEntries(string id = IStartMenu.DefaultId)
    {
        VerifyMenuAccess();
        List<LauncherEntry> result = [];
        foreach (var menu in menus.Where(menu => menu.Id == id && menu.Open == null && menu.Visible).OrderBy(menu => menu.Order))
        {
            if (!menu.Active) continue;
            using var restore = menu.Scope.Enter();
            try
            {
                foreach (var entry in menu.Entries()) result.Add(menu.Snapshot(entry));
            }
            catch (Exception error) when (ReportFailure != null) { ReportFailure(menu.Owner.Id, error); }
        }
        return result;
    }
}
