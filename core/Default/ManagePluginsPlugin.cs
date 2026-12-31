using System.ComponentModel;
using WindowsTweakingFramework.Rendering;
using static WindowsTweakingFramework.UI;

namespace WindowsTweakingFramework.BuiltIn;

[Plugin(ManagePluginsPlugin.PluginId, Name = Title)]
internal sealed class ManagePluginsPlugin : Plugin
{
    private const string PluginId = "core.plugin-manager";
    private const string Title = "Manage Plugins";
    private PaletteWindow? palette;
    private MarketplaceBrowser? marketplace;
    private SettingsWindow? settings;
    private nint anchor;
    private bool updating;
    private Action? refresh;
    private Action? refreshCli;

    public override void Initialize()
    {
        if (Screen.Display == null) return;
        Menu("actions", Entries);
        Menu(Taskbar.StartContext, Entries);
        if (Screen.PluginManagement is { } management)
        {
            RegisterStartup(management);
            RegisterCli(management);
            TrayIcon("Windows Tweaking Framework", Environment.ProcessPath, () => MenuEntries(Taskbar.StartContext));
        }
    }

    private void RegisterCli(IPluginManagement management)
    {
        var status = Signal(management.Cli);
        var feedback = Signal("");
        var busy = Signal(false);
        refreshCli = () => { if (!busy.Value) { status.Value = management.Cli; feedback.Value = ""; } };
        var page = Settings.Page("core.cli", "CLI");
        page.Widget("path", Column(
            Column(
                Text("WTF command-line tool").Font(Chrome.Semibold).FontSize(15),
                Text("Create, build and sign plugins from your terminal.").Color(Chrome.Muted).FontSize(13)
            ).Gap(4).Width(Fill),
            Row(
                Text(() => feedback.Value.Length > 0 ? feedback.Value : status.Value switch
                {
                    CliStatus.Missing => "Not installed",
                    CliStatus.Available => "Ready to add to your PATH",
                    _ => "Run wtf --version in a new terminal."
                }).FontSize(12).Color(() => feedback.Value.Length > 0 ? Chrome.Foreground : Chrome.Muted)
                    .ContentAlign(Alignment.Left).Width(Fill),
                Button(Text(() => busy.Value ? "Working…" : status.Value switch
                {
                    CliStatus.Missing => "Install CLI",
                    CliStatus.Available => "Add to PATH",
                    _ => "Refresh status"
                }).Font(Chrome.Semibold).FontSize(13), () => _ = AddAsync())
                    .Color(() => busy.Value || status.Value == CliStatus.OnPath ? Chrome.Tile : Chrome.Selected)
                    .ContentAlign(Alignment.Center).Width(124).Height(34)
            ).Gap(12).ContentAlign(Alignment.Left).Width(Fill)
        ).Gap(14).ContentAlign(Alignment.Left).Size(Fill), height: 120);

        async Task AddAsync()
        {
            if (busy.Value) return;
            refreshCli();
            if (status.Value == CliStatus.OnPath) return;
            busy.Value = true;
            feedback.Value = "Confirm setup in the host window.";
            try { feedback.Value = await management.AddCliAsync(Stopping); }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (Exception) { feedback.Value = "CLI setup failed. Please try again."; }
            finally { status.Value = management.Cli; busy.Value = false; }
        }
    }

    private void RegisterStartup(IPluginManagement management)
    {
        var feedback = Signal("For this Windows account");
        var enabled = Signal(management.StartWithWindows);
        var automatic = Signal(management.AutomaticUpdates);
        var updateFeedback = Signal("");
        var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(ManagePluginsPlugin).Assembly.Location);
        bool busy = false;
        Settings.Page("core.general", "General").Widget("startup", Row(
            Column(Text("Start with Windows"), Text(() => feedback.Value).FontSize(12).Color(Chrome.Muted)).Gap(4).Width(Fill),
            Button(Text(() => enabled.Value ? "On" : "Off"), () => _ = ChangeAsync())
                .Color(() => enabled.Value ? Chrome.Selected : Chrome.Tile)
                .ContentAlign(Alignment.Center).Width(104).Height(34))
            .ContentAlign(Alignment.Left).Size(Fill), height: 72);
        Settings.Page("core.general", "General").Widget("updates", Row(
            Column(Text("Framework updates"),
                Text(() => updateFeedback.Value.Length > 0 ? updateFeedback.Value :
                    $"Version {version.FileMajorPart}.{version.FileMinorPart}.{version.FileBuildPart}")
                .FontSize(12).Color(Chrome.Muted)).Gap(4).Width(Fill),
            Button(Text("Check for updates"), () => _ = UpdateAsync(false))
                .ContentAlign(Alignment.Center).Width(164).Height(34))
            .ContentAlign(Alignment.Left).Size(Fill), height: 72);
        Settings.Page("core.general", "General").Widget("automatic-updates", Row(
            Text("Automatically check for updates").Width(Fill),
            Button(Text(() => automatic.Value ? "On" : "Off"), () => _ = UpdateAsync(true))
                .Color(() => automatic.Value ? Chrome.Selected : Chrome.Tile)
                .ContentAlign(Alignment.Center).Width(104).Height(34))
            .ContentAlign(Alignment.Left).Size(Fill), height: 56);

        async Task UpdateAsync(bool toggle)
        {
            if (busy) return;
            busy = true;
            updateFeedback.Value = toggle ? "Saving…" : "Checking for updates…";
            try
            {
                if (toggle) await management.SetAutomaticUpdatesAsync(!automatic.Value);
                else await management.CheckForUpdatesAsync(Stopping);
                updateFeedback.Value = "";
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (Exception) { updateFeedback.Value = "Update service unavailable"; }
            finally { busy = false; }
        }

        void Refresh() => Screen.PostWindowAction(() =>
        {
            if (Stopping.IsCancellationRequested) return;
            enabled.Value = management.StartWithWindows;
            automatic.Value = management.AutomaticUpdates;
        });
        management.Changed += Refresh;
        Stopping.Register(() => management.Changed -= Refresh);

        async Task ChangeAsync()
        {
            if (busy) return;
            busy = true;
            feedback.Value = "Confirm the change in Windows";
            try
            {
                await management.SetStartWithWindowsAsync(!enabled.Value);
                feedback.Value = "For this Windows account";
            }
            catch (Exception e) { feedback.Value = e.Message; }
            finally { busy = false; }
        }
    }

    private MenuEntry Marketplace => new(MarketplaceBrowser.Title, "Action", OpenMarketplace, MarketplaceBrowser.Glyph);

    private IReadOnlyList<MenuEntry> Entries() =>
        [new("Settings", "Action", OpenSettings, "\uE713"), new(Title, "Action", Open, "\uEA86"),
            .. Screen.PluginManagement == null ? Array.Empty<MenuEntry>() : [Marketplace]];

    private void OpenSettings()
    {
        settings?.Dispose();
        refreshCli?.Invoke();
        settings = new(Screen, error => Screen.ReportFailure?.Invoke(Id, error));
        settings.Open();
    }

    private void CreateAnchor(string title)
    {
        palette?.Dispose();
        var display = Screen.Display!;
        // Independent of the framework bar: disabling the bar must leave the manager open.
        anchor = NativeWindow.CreateWindowExW(0x08000080, "STATIC", title, 0x80000000,
            display.X, display.Y, 1, 1, 0, 0, 0, 0);
        if (anchor == 0) throw new Win32Exception();
    }

    private void OpenMarketplace()
    {
        if (Screen.PluginManagement is not { } catalog) return;
        CreateAnchor(MarketplaceBrowser.Title);
        var browser = marketplace = new(catalog.SearchMarketplaceAsync, catalog.InstallAsync, item => OpenManager(item.LocalId ?? item.Id),
            message => palette?.Update(message), Stopping);
        var popup = new PaletteWindow(Screen, null, PaletteTheme.Default, query =>
        {
            var entries = browser.Filter(query);
            palette!.EmptyMessage = browser.EmptyMessage;
            palette.NavigationHint = browser.NavigationHint;
            // The supervisor owns the consent dialog. Keep the results and
            // search text when the user gives that window keyboard focus.
            palette.DismissOnDeactivate = !browser.Installing;
            return entries;
        }, null, null, ClosePalette, error => Screen.ReportFailure?.Invoke(Id, error), MarketplaceBrowser.Title,
            "Search by plugin name, author or description", keepOpen: true) { RowHeight = 74 };
        palette = popup;
        try { popup.Open(anchor); }
        catch { popup.Dispose(); throw; }
    }

    private void Open() => OpenManager("");

    private void OpenManager(string initialQuery)
    {
        CreateAnchor(Title);
        IReadOnlyList<MenuEntry> entries = [];
        int revision = 0;
        var popup = new PaletteWindow(Screen, null, PaletteTheme.Default, query =>
            entries.Any(row => row.Id == query) ? entries.Where(row => row.Id == query).ToArray() : QuickActions.Match(entries, query),
            null, null, ClosePalette, error => Screen.ReportFailure?.Invoke(Id, error), Title, "Search plugins", keepOpen: true)
            { InitialQuery = initialQuery };
        palette = popup;
        if (Screen.PluginManagement is { } catalog)
        {
            refresh = () => Screen.PostWindowAction(() =>
            {
                if (palette == popup && !updating) _ = RefreshAsync();
            });
            catalog.Changed += refresh;
        }
        try
        {
            popup.Open(anchor);
            _ = RefreshAsync();
        }
        catch { popup.Dispose(); throw; }

        async Task RefreshAsync(PluginStatus? toggle = null, bool enable = false)
        {
            if (toggle != null)
            {
                if (updating) return;
                updating = true;
            }
            int request = ++revision;
            string? feedback = null;
            IReadOnlyList<PluginStatus>? plugins = null;
            try
            {
                if (Screen.PluginManagement is { } management)
                {
                    if (toggle != null)
                    {
                        try { await management.SetEnabledAsync(toggle.Id, enable).ConfigureAwait(false); }
                        catch (Exception error) { feedback = $"Could not update {toggle.Name}: {error.Message}"; }
                    }
                    plugins = await management.ListAsync().ConfigureAwait(false);
                }
                else
                {
                    if (toggle != null)
                    {
                        if (enable) Plugins.Load(toggle.Id);
                        else Plugins.Unload(toggle.Id);
                    }
                    plugins = Plugins.Registered.Select(p => new PluginStatus(p.Id, p.Name,
                        Plugins.IsLoaded(p.Id) ? PluginState.Enabled : PluginState.Disabled)).ToArray();
                }
            }
            catch (Exception error)
            {
                feedback = toggle == null ? $"Could not read plugin list: {error.Message}"
                    : $"Could not update {toggle.Name}: {error.Message}";
            }
            try
            {
                await PostAsync(() =>
                {
                    if (toggle != null) updating = false;
                    if (palette != popup || request != revision) return;
                    if (plugins != null)
                        entries = [.. Screen.PluginManagement == null ? Array.Empty<MenuEntry>() : [Marketplace],
                            .. plugins.Where(p => p.Id != Id).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
                                .SelectMany(Actions)];
                    popup.Update(feedback);
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
        }
        IEnumerable<MenuEntry> Actions(PluginStatus plugin)
        {
            var state = plugin.State.ToString();
            if (plugin.State is PluginState.Failed or PluginState.Disabled)
                yield return new($"{(plugin.State == PluginState.Failed ? "Retry" : "Enable")} {plugin.Name}",
                    state, () => _ = RefreshAsync(plugin, true)) { Id = plugin.Id };
            if (plugin.State != PluginState.Disabled)
                yield return new($"Disable {plugin.Name}", state, () => _ = RefreshAsync(plugin)) { Id = plugin.Id };
        }
    }

    private void ClosePalette()
    {
        marketplace?.Dispose();
        marketplace = null;
        if (refresh != null && Screen.PluginManagement is { } catalog) catalog.Changed -= refresh;
        refresh = null;
        palette = null;
        if (anchor != 0) NativeWindow.DestroyWindow(anchor);
        anchor = 0;
    }

    public override void Dispose()
    {
        settings?.Dispose();
        palette?.Dispose();
    }
}
