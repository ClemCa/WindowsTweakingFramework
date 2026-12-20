using WindowsTaskbarFramework.Core.Interface;

namespace WindowsTaskbarFramework.Core;

public sealed partial class ScreenThread
{
    private readonly List<MenuContribution> menus = [];

    private sealed class MenuContribution(ScreenThread screen, PluginContext owner, string id,
        int order, Func<IReadOnlyList<LauncherEntry>> entries) : IStartMenu
    {
        public PluginContext Owner => owner;
        public string OwnerId => owner.Id;
        public string Id => id;
        public int Order { get; set; } = order;
        public bool Visible { get; set; } = true;
        public IReadOnlyList<LauncherEntry> Entries() => entries();

        public void Dispose()
        {
            screen.VerifyMenuAccess();
            screen.menus.Remove(this);
        }
    }

    private void VerifyMenuAccess()
    {
        if (!CheckAccess()) throw new InvalidOperationException("Use the owning screen thread.");
    }

    internal IStartMenu AddStartMenu(PluginContext owner, string id, int order,
        Func<IReadOnlyList<LauncherEntry>> entries)
    {
        VerifyMenuAccess();
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(entries);
        var menu = new MenuContribution(this, owner, id, order, entries);
        menus.Add(menu);
        return menu;
    }

    internal void RemoveStartMenus(PluginContext owner) => menus.RemoveAll(menu => menu.Owner == owner);

    /// <summary>Snapshot visible contributions in order, breaking ties by registration time.</summary>
    public IReadOnlyList<LauncherEntry> GetStartMenuEntries(string id = IStartMenu.DefaultId)
    {
        VerifyMenuAccess();
        List<LauncherEntry> result = [];
        foreach (var menu in menus.Where(menu => menu.Id == id && menu.Visible).OrderBy(menu => menu.Order))
        {
            try
            {
                foreach (var entry in menu.Entries())
                    result.Add(entry with { Launch = () =>
                    {
                        try { entry.Launch(); }
                        catch (Exception e) when (ReportFailure != null) { ReportFailure(menu.OwnerId, e); }
                    } });
            }
            catch (Exception error) when (ReportFailure != null) { ReportFailure(menu.OwnerId, error); }
        }
        return result;
    }
}
