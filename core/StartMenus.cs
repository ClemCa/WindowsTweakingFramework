using WindowsTaskbarFramework.Core.Drawing.Components;
using WindowsTaskbarFramework.Core.Interface;
using WindowsTaskbarFramework.Core.Renderer;

namespace WindowsTaskbarFramework.Core;

public sealed partial class ScreenThread
{
    private readonly List<MenuContribution> menus = [];
    private readonly HashSet<string> opening = [];

    private sealed class MenuContribution(ScreenThread screen, PluginContext owner, string id,
        int order, Func<IReadOnlyList<LauncherEntry>> entries, Action<IMenuHost>? open) : IStartMenu
    {
        public PluginContext Owner => owner;
        public string OwnerId => owner.Id;
        public string Id => id;
        public int Order { get; set; } = order;
        public Action<IMenuHost>? Open => open;
        public bool Visible
        {
            get;
            set
            {
                screen.VerifyMenuAccess();
                field = value;
                if (!value) Close();
            }
        } = true;
        public bool Active => Visible && screen.menus.Contains(this);
        public void Close()
        {
            if (Open != null)
                foreach (var window in screen.Windows) window.ClosePalette(this);
        }
        public IReadOnlyList<LauncherEntry> Entries() => entries();

        public void Dispose()
        {
            screen.VerifyMenuAccess();
            if (screen.menus.Remove(this)) Close();
        }
    }

    private void VerifyMenuAccess()
    {
        if (!CheckAccess()) throw new InvalidOperationException("Use the owning screen thread.");
    }

    internal IStartMenu AddStartMenu(PluginContext owner, string id, int order,
        Func<IReadOnlyList<LauncherEntry>> entries, Action<IMenuHost>? open = null)
    {
        VerifyMenuAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(entries);
        var menu = new MenuContribution(this, owner, id, order, entries, open);
        menus.Add(menu);
        return menu;
    }

    internal void RemoveStartMenus(PluginContext owner)
    {
        foreach (var menu in menus.Where(m => m.Owner == owner).ToArray()) menu.Dispose();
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
            PalettePreview? preview = null)
        {
            if (menu.Active) bar.ShowPalette(button, search, theme, preview, menu);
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
                try
                {
                    menu.Open!(new MenuHost(this, menu, bar, button));
                    return true;
                }
                catch (Exception error) when (ReportFailure != null)
                {
                    menu.Close();
                    ReportFailure(menu.OwnerId, error);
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
            try
            {
                foreach (var entry in menu.Entries())
                    result.Add(entry with { Launch = () =>
                    {
                        if (!menu.Active) return;
                        try { entry.Launch(); }
                        catch (Exception e) when (ReportFailure != null) { ReportFailure(menu.OwnerId, e); }
                    } });
            }
            catch (Exception error) when (ReportFailure != null) { ReportFailure(menu.OwnerId, error); }
        }
        return result;
    }
}
