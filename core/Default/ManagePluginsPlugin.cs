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
    private SettingsWindow? settings;
    private nint anchor;
    private bool updating;
    private Action? refresh;

    public override void Initialize()
    {
        if (Screen.Display == null) return;
        Menu("actions", Entries);
        Menu(Taskbar.StartContext, Entries);
        if (Screen.PluginManagement is { } management)
        {
            RegisterStartup(management);
            TrayIcon("Windows Tweaking Framework", Environment.ProcessPath, () => MenuEntries(Taskbar.StartContext));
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

    private IReadOnlyList<MenuEntry> Entries() =>
        [new("Settings", "Action", OpenSettings, "\uE713"), new(Title, "Action", Open, "\uEA86")];

    private void OpenSettings()
    {
        settings?.Dispose();
        settings = new(Screen, error => Screen.ReportFailure?.Invoke(Id, error));
        settings.Open();
    }

    private void Open()
    {
        palette?.Dispose();
        var display = Screen.Display!;
        // Independent of the framework bar: disabling the bar must leave the manager open.
        anchor = NativeWindow.CreateWindowExW(0x08000080, "STATIC", Title, 0x80000000,
            display.X, display.Y, 1, 1, 0, 0, 0, 0);
        if (anchor == 0) throw new Win32Exception();
        IReadOnlyList<MenuEntry> entries = [];
        int revision = 0;
        var popup = new PaletteWindow(Screen, null, PaletteTheme.Default, query => QuickActions.Match(entries, query),
            null, null, ClosePalette, error => Screen.ReportFailure?.Invoke(Id, error), Title, "Search plugins", keepOpen: true);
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
                        entries = [.. plugins.Where(p => p.Id != Id).OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase)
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
                    state, () => _ = RefreshAsync(plugin, true));
            if (plugin.State != PluginState.Disabled)
                yield return new($"Disable {plugin.Name}", state, () => _ = RefreshAsync(plugin));
        }
    }

    private void ClosePalette()
    {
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
