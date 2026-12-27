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
    private static readonly Typeface Symbols = new("Segoe Fluent Icons");
    private static readonly Typeface Semibold = new(Weight: 600);
    private Theme theme = Theme.Default;
    private Gradient Highlight(float amount) => Gradient.Linear(
        theme.Selection with { A = (byte)(255 * amount) }, theme.Tile with { A = (byte)(255 * amount) });

    public override void Initialize()
    {
        Themes.Add("default", "Default", Theme.Default);
        var selected = Signal(Taskbar.DefaultTheme);
        theme = Themes.Get(() => selected.Value);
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
        var replacement = Signal(TaskbarReplaced);
        var compact = Signal(false);
        var pins = Signal<IReadOnlyList<ShellLink>>([]);
        HashSet<string> hidden = new(StringComparer.OrdinalIgnoreCase);
        TaskbarShellState.Snapshot? shell = null;
        var windows = Signal<IReadOnlyList<ApplicationWindow>>([]);
        var focused = Signal(ForegroundWindow);
        var clock = Signal(DateTime.Now);
        var status = Signal("");
        var clockModeChanged = new SemaphoreSlim(0, 1);
        Style();
        Refresh();
        DesktopChanged += OnDesktopChanged;
        RegisterActions();
        RegisterSettings();
        RegisterThemeSetting(selected);
        CreateLauncher();
        CreateApplications();
        CreateTray();
        _ = WatchPins();
        _ = UpdateClock();

        void Refresh()
        {
            bool full = TaskbarReplaced;
            if (replacement.Value != full)
            {
                replacement.Value = full;
                ApplyPins();
                if (clockModeChanged.CurrentCount == 0) clockModeChanged.Release();
            }
            if (!full) return;
            focused.Value = ForegroundWindow;
            var next = Applications.Where(w => w.MonitorId == Monitor.Id)
                .OrderBy(w => w.Handle).ToArray();
            if (!next.SequenceEqual(windows.Value)) windows.Value = next;
        }
        void Style()
        {
            bar.Thickness = compact.Value ? 36 : replacement.Value ? 48 : 40;
        }
        void OnDesktopChanged()
        {
            bool previous = replacement.Value;
            Refresh();
            if (previous != replacement.Value) Style();
        }

        void RegisterSettings()
        {
            string key = $"compact/{Monitor.Id}";
            var feedback = Signal("This display");
            Task writes = Task.CompletedTask;
            bool edited = false;
            SettingsPage(Taskbar.Id, "Taskbar").Widget("height", Row(
                Column(Text("Taskbar height"), Text(() => feedback.Value).FontSize(12).Color(Rendering.Chrome.Muted))
                    .Gap(3).Width(Fill),
                Button(Text(() => compact.Value ? "Compact" : "Standard"), Toggle).Color(Rendering.Chrome.Tile)
                    .ContentAlign(Alignment.Center).Width(120).Height(36))
                .ContentAlign(Alignment.Left).Size(Fill), height: 72);
            _ = Restore();

            void Toggle()
            {
                edited = true;
                compact.Value = !compact.Value;
                Style();
                writes = Save(writes, compact.Value);
            }

            async Task Restore()
            {
                try
                {
                    bool saved = await Config.ReadAsync(key, false);
                    if (edited || Stopping.IsCancellationRequested || !saved) return;
                    compact.Value = true;
                    Style();
                }
                catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    if (!edited && !Stopping.IsCancellationRequested) feedback.Value = "Couldn’t load preference";
                }
            }

            async Task Save(Task previous, bool value)
            {
                try
                {
                    await previous;
                    await Config.WriteAsync(key, value);
                    if (!Stopping.IsCancellationRequested) feedback.Value = "This display";
                }
                catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
                {
                    if (!Stopping.IsCancellationRequested) feedback.Value = "Couldn’t save preference";
                }
            }
        }

        void RegisterActions()
        {
            var processors = Queries(Taskbar.Queries);
            StandaloneMenu("actions", host => QuickActions.Open(host, Applications, pins.Value,
                shell?.Recent ?? [], ShellLinks.Programs(), theme.Palette(), processors), int.MaxValue);
            StandaloneMenu(AllApps.MenuId, host => AllApps.Open(host, ShellLinks.Programs(), theme.Palette()), int.MaxValue);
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
                    ? SystemTray(clock, Monitor)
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

        async Task UpdateClock()
        {
            try
            {
                while (!Stopping.IsCancellationRequested)
                {
                    if (!replacement.Value)
                    {
                        await clockModeChanged.WaitAsync(Stopping);
                        continue;
                    }
                    var now = clock.Value = DateTime.Now;
                    await clockModeChanged.WaitAsync(
                        TimeSpan.FromTicks(TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute), Stopping);
                }
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
        }
    }

    private void RegisterThemeSetting(Signal<string> selected)
    {
        string key = $"theme/{Monitor.Id}";
        var feedback = Signal("This display");
        Task writes = Task.CompletedTask;
        bool edited = false;
        SettingsPage(Taskbar.Id, "Taskbar").Widget("theme", Row(
            Column(Text("Taskbar theme"), Text(() => feedback.Value).FontSize(12).Color(Rendering.Chrome.Muted))
                .Gap(3).Width(Fill),
            Arrow("‹", "Previous theme", -1),
            Text(Label).Width(160).FontSize(13),
            Arrow("›", "Next theme", 1)).Gap(8).ContentAlign(Alignment.Left).Size(Fill), height: 72);
        _ = Restore();

        UiNode Arrow(string glyph, string label, int direction) =>
            Button(Text(glyph), () => Move(direction)).Label(label).Color(Rendering.Chrome.Tile)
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
            edited = true;
            selected.Value = options[next].Id;
            writes = Save(writes, selected.Value);
        }

        async Task Restore()
        {
            try
            {
                string id = await Config.ReadAsync(key, Taskbar.DefaultTheme);
                if (!edited && !Stopping.IsCancellationRequested && !string.IsNullOrWhiteSpace(id) && id != Taskbar.CurrentTheme)
                    selected.Value = id;
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                if (!edited && !Stopping.IsCancellationRequested) feedback.Value = "Couldn’t load theme";
            }
        }

        async Task Save(Task previous, string id)
        {
            try
            {
                await previous;
                await Config.WriteAsync(key, id);
                if (!Stopping.IsCancellationRequested) feedback.Value = "This display";
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                if (!Stopping.IsCancellationRequested) feedback.Value = "Couldn’t save theme";
            }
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
            Tile(Canvas(Logo).Size(23), () => item.ShowStartMenu(), label: "Start", status: status)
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
                else item.ShowMenu(group.Select(w => new LauncherEntry(w.Title, () => w.Activate())).ToArray());
            }
            string label = group.Length == 1 ? group[0].Title : $"{group.Length} windows · {group[0].Title}";
            var indicator = Canvas(c => c.Rectangle(c.Bounds, Active() ? theme.Accent : theme.Muted, cornerRadius: 2))
                .Height(3).Width(() => Active() ? 16 : group.Length > 1 ? 11 : 6);
            var button = Tile(Column(source == null ? Glyph("\uE737") : Icon(source).Size(24), indicator)
                .Gap(4).ContentAlign(Alignment.Center), Select, Active, label, status);
            buttons.Add(pin == null ? button : button.ContextMenu(() => context(pin)));
        }
    }

    private UiNode SystemTray(Signal<DateTime> clock, MonitorContext monitor) =>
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
