using WindowsTweakingFramework.Animation;
using WindowsTweakingFramework.Windows;
using static WindowsTweakingFramework.UI;

namespace WindowsTweakingFramework.BuiltIn;

public static class Taskbar
{
    public const string Id = "core.taskbar";
    public const string DefaultTheme = Id + "/default";
    public const string CurrentTheme = Id + "/current";
    public const string Queries = "core.taskbar.query";
    public const string Bar = "taskbar";
    public const string Start = "start";
    public const string StartContext = "start.context";
    public const string Applications = "applications";
    public const string Tray = "tray";
}

[Plugin(Taskbar.Id, Name = "Taskbar")]
internal sealed class TaskbarPlugin : Plugin
{
    // Every display can open Settings, but only release a session started by this plugin.
    private static Rendering.ExplorerTaskbar? ownedSession;
    private static int changingSession;
    private static int preferenceRevision;
    private static readonly Typeface Symbols = new("Segoe Fluent Icons");
    private static readonly Typeface Semibold = new(Weight: 600);
    private Theme theme = Theme.Default;
    private Gradient Highlight(float amount) => Gradient.Linear(
        theme.Selection with { A = (byte)(255 * amount) }, theme.Tile with { A = (byte)(255 * amount) });

    public override void Initialize()
    {
        Themes.Add("default", "Default", Theme.Default);
        var themeFeedback = Signal("This display");
        var selected = Config.PerMonitor.Signal("theme", Taskbar.DefaultTheme,
            error => themeFeedback.Value = error == null ? "This display" : "Couldn’t access theme preference");
        theme = Themes.Get(() => string.IsNullOrWhiteSpace(selected.Value) || selected.Value == Taskbar.CurrentTheme
            ? Taskbar.DefaultTheme : selected.Value);
        Themes.Add("current", "Taskbar theme", theme);
        var bar = Desktop.Bar(Taskbar.Bar, Edge.Bottom, 40);
        Binding background = null!;
        background = new Binding(ApplyBackground);
        CurrentCleanup.Add(background.Dispose);
        ApplyBackground();
        void ApplyBackground()
        {
            if (!Stopping.IsCancellationRequested)
                bar.Background = background.Read(() => theme.Background) with { A = 251 };
        }
        bar.ContextMenuId = Taskbar.StartContext;
        var start = bar.Region(Taskbar.Start, Auto);
        var apps = bar.Region(Taskbar.Applications, Fill);
        var tray = bar.Region(Taskbar.Tray, Auto);
        var replacement = Signal(Desktop.TaskbarReplaced);
        var feedback = Signal("This display");
        var compact = Config.PerMonitor.Signal("compact", false,
            error => feedback.Value = error == null ? "This display" : "Couldn’t access preference");
        Binding thickness = null!;
        thickness = new(Style);
        CurrentCleanup.Add(thickness.Dispose);
        var pins = Signal<IReadOnlyList<ShellLink>>([]);
        HashSet<string> hidden = new(StringComparer.OrdinalIgnoreCase);
        TaskbarShellState.Snapshot? shell = null;
        var windows = Signal<IReadOnlyList<ApplicationWindow>>([]);
        var focused = Signal(Desktop.ForegroundWindow);
        var clock = Clock(minutes: 1);
        var status = Signal("");
        Style();
        Refresh();
        Desktop.Changed += Refresh;
        RegisterActions();
        RegisterSettings();
        RegisterThemeSetting(selected, themeFeedback);
        RegisterReplacementSetting(bar, replacement);
        CreateLauncher();
        CreateApplications();
        CreateTray();
        _ = WatchPins();

        void Refresh()
        {
            bool full = Desktop.TaskbarReplaced;
            if (replacement.Value != full)
            {
                replacement.Value = full;
                ApplyPins();
            }
            if (!full) return;
            focused.Value = Desktop.ForegroundWindow;
            var next = Desktop.Applications.Where(w => w.MonitorId == Desktop.Monitor.Id)
                .OrderBy(w => w.Handle).ToArray();
            if (!next.SequenceEqual(windows.Value)) windows.Value = next;
        }
        void Style()
        {
            bar.Thickness = thickness.Read(() => compact.Value ? 36 : replacement.Value ? 48 : 40);
        }

        void RegisterSettings()
        {
            Settings.Page(Taskbar.Id, "Taskbar").Widget("height", Row(
                Column(Text("Taskbar height"), Text(() => feedback.Value).FontSize(12).Color(Rendering.Chrome.Muted))
                    .Gap(3).Width(Fill),
                Button(Text(() => compact.Value ? "Compact" : "Standard"), Toggle).Color(Rendering.Chrome.Tile)
                    .ContentAlign(Alignment.Center).Width(120).Height(36))
                .ContentAlign(Alignment.Left).Size(Fill), height: 72);
            void Toggle() => compact.Value = !compact.Value;
        }

        void RegisterActions()
        {
            var processors = Query(Taskbar.Queries);
            Menu("actions", host => QuickActions.Open(host, Desktop.Applications, pins.Value,
                shell?.Recent ?? [], ShellLinks.Programs(), theme.Palette(), processors), int.MaxValue);
            Menu(AllApps.MenuId, host => AllApps.Open(host, ShellLinks.Programs(), theme.Palette()), int.MaxValue);
        }
        void CreateLauncher() => start.Widget("launcher", widget =>
        {
            bar.Hotkey(Key.A, () => widget.ShowMenu("actions"));
            widget.Width(() => replacement.Value ? 184 : 120);
            var motion = new Motion(whileHover: 1, whilePressed: .5f, durationMs: 110);
            var actions = Button(Row(Glyph("\uE945", 16).Color(() => theme.Accent), Caption("Actions").Font(Semibold).FontSize(13))
                    .Gap(8).ContentAlign(Alignment.Center),
                () => widget.ShowMenu("actions"), animation: motion)
                .Label("Actions")
                .Width(98).Height(30).ContentAlign(Alignment.Center)
                .Gradient(() => Highlight(motion.Value));
            return Component(() => replacement.Value
                ? Row(actions, Text(() => status.Value).Width(Fill).Color(() => theme.Muted).FontSize(11))
                    .Gap(8).Padding(8).Size(Fill).ContentAlign(Alignment.Left)
                : actions.Align(Alignment.Center)).Size(Fill);
        }).VisibleWhen = monitor => monitor.IsPerceived;
        void CreateApplications() => apps.Widget("windows", widget => Component(layout => replacement.Value
            ? Tasks(layout.Width, pins.Value, windows.Value, focused, status, widget, pin => Context(widget, pin))
            : Frequent(layout.Width, pins.Value, status, () => widget.ShowMenu(AllApps.MenuId),
                pin => Context(widget, pin))).Size(Fill));

        void Context(IItem widget, ShellLink pin) => widget.ShowMenu(Menu(pin, shell?.Usage ?? [],
            () => { hidden.Add(pin.Path); ApplyPins(); }));
        void CreateTray()
        {
            var trayControls = tray.Widget("clock", widget =>
            {
                widget.Width(() => replacement.Value ? 184 : 120);
                return Component(() => replacement.Value
                    ? SystemTray(clock, Desktop.Monitor)
                    : Tile(Glyph("\uE7F4", 17), ShellActions.ShowDesktop, label: "Show desktop").Width(44).Align(Alignment.Center)).Size(Fill);
            });
            trayControls.Order = int.MaxValue;
            trayControls.VisibleWhen = monitor => replacement.Value || monitor.IsPerceived;
        }

        void ApplyPins()
        {
            if (shell == null) return;
            var next = VisiblePins(replacement.Value ? shell.Pinned : shell.Frequent, hidden, replacement.Value);
            if (!pins.Value.SequenceEqual(next)) pins.Value = next;
        }

        async Task WatchPins()
        {
            var token = Stopping;
            try
            {
                await foreach (var snapshot in TaskbarShellState.WatchAsync(token))
                {
                    if (token.IsCancellationRequested) break;
                    shell = snapshot;
                    ApplyPins();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) when (!token.IsCancellationRequested) { Screen.ReportFailure?.Invoke(Id, error); }
        }

    }

    private void RegisterReplacementSetting(IBar bar, Signal<bool> replacement)
    {
        const string hint = "All displays";
        const string key = "removeOriginalTaskbar";
        var feedback = Signal(hint);
        if (Desktop.Monitor.IsMain && Screen.Display != null)
            _ = RestoreAsync(global::WindowsTweakingFramework.Desktop.WhenShown(bar));
        Settings.Page(Taskbar.Id, "Taskbar").Widget("remove-original", Row(
            Column(Text("Remove original taskbar"),
                Text(() => feedback.Value).FontSize(12).Color(Rendering.Chrome.Muted)).Gap(3).Width(Fill),
            Button(Text(() => replacement.Value ? "On" : "Off"), () => _ = ChangeAsync())
                .Color(() => replacement.Value ? Rendering.Chrome.Selected : Rendering.Chrome.Tile)
                .ContentAlign(Alignment.Center).Width(120).Height(36))
            .ContentAlign(Alignment.Left).Size(Fill), height: 72);

        async Task RestoreAsync(Task shown)
        {
            int revision = Volatile.Read(ref preferenceRevision);
            try
            {
                if (!await Config.ReadAsync(key, false)) return;
                await shown.WaitAsync(Stopping);
                await ChangeAsync(revision);
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (Exception) { feedback.Value = "Couldn’t load taskbar preference"; }
        }

        async Task ChangeAsync(int? restoreRevision = null)
        {
            if (Interlocked.Exchange(ref changingSession, 1) != 0) return;
            try
            {
                var current = Volatile.Read(ref ownedSession);
                if (restoreRevision.HasValue)
                {
                    if (restoreRevision.Value != Volatile.Read(ref preferenceRevision) ||
                        current != null || Desktop.TaskbarReplaced) return;
                }
                else Interlocked.Increment(ref preferenceRevision);

                if (current != null)
                {
                    feedback.Value = "Restoring Windows taskbars…";
                    await current.DisposeAsync();
                }
                else if (Desktop.TaskbarReplaced)
                {
                    feedback.Value = "Managed by another plugin";
                    return;
                }
                else
                {
                    feedback.Value = "Hiding Windows taskbars…";
                    var session = await bar.ReplaceExplorerAsync(Stopping);
                    Volatile.Write(ref ownedSession, session);
                    _ = ForgetOnExit(session);
                }
                if (!restoreRevision.HasValue)
                {
                    try { await Config.WriteAsync(key, current == null); }
                    catch (Exception) { feedback.Value = "Couldn’t save taskbar preference"; return; }
                }
                feedback.Value = hint;
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (Exception) { feedback.Value = "Couldn’t change Windows taskbar visibility"; }
            finally { Volatile.Write(ref changingSession, 0); }
        }

        static async Task ForgetOnExit(Rendering.ExplorerTaskbar session)
        {
            await session.Exited.ConfigureAwait(false);
            Interlocked.CompareExchange(ref ownedSession, null, session);
        }
    }

    private void RegisterThemeSetting(Signal<string> selected, Signal<string> feedback)
    {
        Settings.Page(Taskbar.Id, "Taskbar").Widget("theme", Row(
            Column(Text("Taskbar theme"), Text(() => feedback.Value).FontSize(12).Color(Rendering.Chrome.Muted))
                .Gap(3).Width(Fill),
            Arrow("\uE76B", "Previous theme", -1),
            Text(Label).Width(160).FontSize(13).ContentAlign(Alignment.Center),
            Arrow("\uE76C", "Next theme", 1)).Gap(8).ContentAlign(Alignment.Left).Size(Fill), height: 72);

        UiNode Arrow(string glyph, string label, int direction) =>
            Button(Text(glyph).Font(Symbols).FontSize(14), () => Move(direction)).Label(label).Color(Rendering.Chrome.Tile)
                .ContentAlign(Alignment.Center).Size(36);

        string Label()
        {
            string id = selected.Value;
            var item = Themes.Available.Value.FirstOrDefault(t => t.Id == id);
            return item == null ? "Default (unavailable)" : item.Id == Taskbar.DefaultTheme
                ? item.Name : $"{item.Name} · {item.Owner.Name}";
        }

        void Move(int direction)
        {
            var options = Themes.Available.Value.Where(t => t.Id != Taskbar.CurrentTheme).ToArray();
            if (options.Length == 0) return;
            int index = Array.FindIndex(options, t => t.Id == selected.Value);
            int next = index < 0 ? 0 : (index + direction + options.Length) % options.Length;
            selected.Value = options[next].Id;
        }
    }

    internal static AppMenu Menu(ShellLink pin, IReadOnlyList<StartUsage> history, Action hide)
    {
        var usage = history.FirstOrDefault(u => u.Link.Path.Equals(pin.Path, StringComparison.OrdinalIgnoreCase));
        string last = "Unknown";
        if (usage.LastLaunchFileTime is > 0 and <= 2650467743999999999)
            last = DateTime.FromFileTime(usage.LastLaunchFileTime).ToString("g");
        string? description = string.Equals(pin.Description, pin.Name, StringComparison.CurrentCultureIgnoreCase)
            ? null : pin.Description;
        return new(pin.Name, pin.Icon, description, last, usage.Launches == 0 ? "Unknown" : usage.Launches.ToString("N0"),
            pin.Installed?.ToString("d"), [
                new("Open file location", "", () => pin.OpenFileLocation(), "\uE838"),
                new("Properties", "", () => pin.ShowProperties(), "\uE946"),
                new("Hide for now", "", hide, "\uED1A")
            ]);
    }

    internal static ShellLink[] VisiblePins(IEnumerable<ShellLink> pins, HashSet<string> hidden, bool replacement) =>
        pins.Where(pin => !hidden.Contains(pin.Path)).Take(replacement ? int.MaxValue : 5).ToArray();

    private UiNode Frequent(float width, IReadOnlyList<ShellLink> pins, Signal<string> status, Action showAllApps,
        Action<ShellLink> context)
    {
        if (pins.Count == 0)
            return Tile(Row(Glyph(AllApps.Glyph), Caption(AllApps.Label)).Gap(8).ContentAlign(Alignment.Center),
                showAllApps, label: AllApps.Label).Width(112).Align(Alignment.Center);
        bool compact = width < 870;
        int capacity = Math.Max(0, (int)((width - 228) / 54));
        if (capacity == 0)
            return Tile(Glyph(AllApps.Glyph), showAllApps, label: AllApps.Label).Width(44).Align(Alignment.Center);
        var links = pins.Take(capacity).Select(pin =>
        {
            var icon = Icon(pin.Icon).Size(21);
            var content = compact ? icon : Row(icon, Caption(pin.Name).FontSize(13).Font(Semibold))
                .Gap(9).ContentAlign(Alignment.Center);
            return Tile(content, () => pin.Launch(), label: pin.Name, status: status)
                .ContextMenu(() => context(pin))
                .Padding(compact ? 4 : 6).Width(compact ? 46 : Auto);
        }).ToArray();
        var reveal = new Motion(whileHover: 1, durationMs: 200);
        var hover = new Motion(whileHover: 1, whilePressed: .4f, durationMs: 95);
        const float space = 106;
        var more = Button(Row(Glyph(AllApps.Glyph, 16).Color(() => theme.Accent),
                Caption(AllApps.Label).Font(Semibold).FontSize(13)).Gap(8).ContentAlign(Alignment.Center),
                showAllApps, animation: hover)
            .Label(AllApps.Label).Width(() => space * reveal.Value).Height(Percent(84))
            .ContentAlign(Alignment.Center).Gradient(() => Highlight((.38f + .62f * hover.Value) * reveal.Value));
        // Keep the entire button slot hoverable even when the button is collapsed.
        var slot = Row(more).Width(space).Height(Fill).ContentAlign(Alignment.Right);
        var strip = Row([slot, Row(links).Gap(8).Height(Fill).ContentAlign(Alignment.Center)], animation: reveal)
            .Gap(8).Height(Fill).ContentAlign(Alignment.Center);
        // Reserve equal space on both sides so revealing the button never moves a pin under the pointer.
        return Row(strip, Row().Width(space + 8))
            .Size(Fill).ContentAlign(Alignment.Center);
    }

    private UiNode Tasks(float width, IReadOnlyList<ShellLink> pins, IReadOnlyList<ApplicationWindow> windows,
        Signal<nint> focused, Signal<string> status, IItem item, Action<ShellLink> context)
    {
        List<UiNode> buttons =
        [
            Tile(Canvas(Logo).Size(23), item.ShowNativeStartMenu, label: "Start", status: status)
                .ContextMenu(() => item.ShowMenu(Taskbar.StartContext)),
            Tile(Glyph("\uE721"), ShellActions.Search, label: "Search", status: status),
            Tile(Glyph("\uE7C4"), ShellActions.TaskView, label: "Task view", status: status)
        ];
        var groups = windows.GroupBy(w => w.Executable ?? $"pid:{w.ProcessId}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.OrdinalIgnoreCase);
        foreach (var pin in pins)
        {
            if (pin.Target != null && groups.Remove(pin.Target, out var group)) AddGroup(group, pin.Icon, pin);
            else buttons.Add(Tile(Icon(pin.Icon).Size(24), () => pin.Launch(), label: pin.Name, status: status)
                .ContextMenu(() => context(pin)));
        }
        foreach (var (file, group) in groups) AddGroup(group, file.StartsWith("pid:", StringComparison.Ordinal) ? null : ShellLinks.Icon(file));
        foreach (var button in buttons) button.Width(Math.Min(44, Math.Max(0, width / buttons.Count - 3)));
        return Row(buttons.ToArray()).Gap(3).Size(Fill).ContentAlign(Alignment.Center);

        void AddGroup(ApplicationWindow[] group, string? source, ShellLink? pin = null)
        {
            bool Active() => Array.Exists(group, w => focused.Value == w.Handle);
            void Select()
            {
                if (group.Length == 1) group[0].Toggle();
                else item.ShowMenu(group.Select(w => new MenuEntry(w.Title, () => w.Activate())).ToArray());
            }
            string label = group.Length == 1 ? group[0].Title : $"{group.Length} windows · {group[0].Title}";
            var indicator = Canvas(c => c.Rectangle(c.Bounds, Active() ? theme.Accent : theme.Muted, cornerRadius: 2))
                .Height(3).Width(() => Active() ? 16 : group.Length > 1 ? 11 : 6);
            var button = Tile(Column(source == null ? Glyph("\uE737") : Icon(source).Size(24), indicator)
                .Gap(4).ContentAlign(Alignment.Center), Select, Active, label, status);
            buttons.Add(pin == null ? button : button.ContextMenu(() => context(pin)));
        }
    }

    private UiNode SystemTray(IReadOnlySignal<DateTime> clock, MonitorContext monitor) =>
        Row(Tile(Row(Glyph("\uE701", 15), Glyph("\uE767", 15)).Gap(7).ContentAlign(Alignment.Center),
                ShellActions.QuickSettings, label: "Quick settings").Width(58),
            Tile(Column(Text(() => clock.Value.ToShortTimeString()).Color(() => theme.Foreground).FontSize(12),
                    Text(() => clock.Value.ToShortDateString()).Color(() => theme.Foreground).FontSize(12)).ContentAlign(Alignment.Right),
                ShellActions.Notifications).Width(98),
            Show(() => monitor.IsPerceived, () =>
                Tile(Canvas(c => c.Fill(theme.Muted)).Width(1).Height(20), ShellActions.ShowDesktop, label: "Show desktop").Width(10)))
            .Gap(3).Size(Fill).ContentAlign(Alignment.Center);

    private UiNode Caption(string text) => Text(text).Color(() => theme.Foreground);
    private UiNode Glyph(string code, float size = 19) => Caption(code).Font(Symbols).FontSize(size);

    private void Logo(DrawContext canvas)
    {
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++)
                canvas.Rectangle(x * 12, y * 12, 11, 11, Gradient.Linear(theme.Accent, new(29, 137, 245), 75));
    }

    private UiNode Tile(UiNode child, Action click, Func<bool>? active = null,
        string? label = null, Signal<string>? status = null)
    {
        var motion = new Motion(whileHover: 1, whilePressed: .42f, durationMs: 95);
        var tile = Button(child, click, animation: motion, onHover: over =>
            {
                if (status != null) status.Value = over ? label ?? "" : "";
            }).Height(Percent(84)).ContentAlign(Alignment.Center)
            .Color(() => theme.Foreground with { A = (byte)((active?.Invoke() == true ? 32 : 4) + motion.Value * 36) });
        return string.IsNullOrWhiteSpace(label) ? tile : tile.Label(label);
    }
}
