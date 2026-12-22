using WindowsTaskbarFramework.Animation;
using WindowsTaskbarFramework.Windows;
using static WindowsTaskbarFramework.UI;

namespace WindowsTaskbarFramework.BuiltIn;

public static class Taskbar
{
    public const string Id = "core.taskbar";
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
    private static readonly Color Accent = new(98, 205, 255);
    private static readonly Color Muted = new(183, 197, 216);
    private static Gradient Highlight(float amount) => Gradient.Linear(
        new(43, 122, 165, (byte)(100 * amount)), new(70, 91, 156, (byte)(72 * amount)));

    public override void Initialize()
    {
        var bar = Desktop.Bar(Taskbar.Bar, Edge.Bottom, 40);
        var start = bar.Region(Taskbar.Start, Auto);
        var apps = bar.Region(Taskbar.Applications, Fill);
        var tray = bar.Region(Taskbar.Tray, Auto);
        var replacement = Signal(TaskbarReplaced);
        var compact = Signal(false);
        var pins = Signal<IReadOnlyList<ShellLink>>([]);
        IReadOnlyList<ShellLink> recent = [];
        var windows = Signal<IReadOnlyList<ApplicationWindow>>([]);
        var focused = Signal(ForegroundWindow);
        var clock = Signal(DateTime.Now);
        var status = Signal("");
        var changes = new SemaphoreSlim(0, 1);
        Style();
        Refresh();
        DesktopChanged += OnDesktopChanged;
        RegisterActions();
        RegisterSettings();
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
                pins.Value = [];
                if (changes.CurrentCount == 0) changes.Release();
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
            bar.Background = replacement.Value ? new(31, 32, 36, 251) : new(17, 24, 37, 251);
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
                Column(Text("Taskbar height"), Text(() => feedback.Value).FontSize(12).Color(Muted))
                    .Gap(3).Width(Fill),
                Button(Text(() => compact.Value ? "Compact" : "Standard"), Toggle)
                    .ContentAlign(Alignment.Center).Width(120).Height(36))
                .ContentAlign(Alignment.Left).Size(Fill));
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
            StandaloneMenu("actions", host =>
            {
                var input = replacement.Value ? new Color(40, 42, 48) : new Color(24, 34, 51);
                var theme = new PaletteTheme(bar.Background with { A = 255 }, input, Accent, Muted, Highlight(1));
                QuickActions.Open(host, Applications, pins.Value, recent, theme, processors);
            }, int.MaxValue);
        }
        void CreateLauncher() => start.Widget("launcher", widget =>
        {
            widget.Width(() => replacement.Value ? 184 : 120);
            var motion = new Motion(whileHover: 1, whilePressed: .5f, durationMs: 110);
            var actions = Button(Row(Glyph("\uE945", 16).Color(Accent), Text("Actions").Font(Semibold).FontSize(13))
                    .Gap(8).ContentAlign(Alignment.Center),
                () => widget.ShowMenu("actions"), animation: motion)
                 .Label("Actions").ContextMenu(() => widget.ShowMenu(Taskbar.StartContext))
                .Width(98).Height(30).ContentAlign(Alignment.Center)
                .Gradient(() => Highlight(motion.Value));
            return Component(() => replacement.Value
                ? Row(actions, Text(() => status.Value).Width(Fill).Color(Muted).FontSize(11))
                    .Gap(8).Padding(8).Size(Fill).ContentAlign(Alignment.Left)
                : actions.Align(Alignment.Center)).Size(Fill);
        }).VisibleWhen = monitor => monitor.IsPerceived;
        void CreateApplications() => apps.Widget("windows", widget => Component(layout => replacement.Value
            ? Tasks(layout.Width, pins.Value, windows.Value, focused, status, widget)
            : Frequent(layout.Width, pins.Value, status)).Size(Fill));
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

        async Task WatchPins()
        {
            var token = Stopping;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    bool full = TaskbarReplaced;
                    using var cycle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    var edited = ShellLinks.WaitForChangeAsync(cycle.Token);
                    var switched = changes.WaitAsync(cycle.Token);
                    await RunAsync(async ct =>
                    {
                        var usage = await ShellLinks.StartUsageAsync(ct).ConfigureAwait(false);
                        var latest = usage.OrderByDescending(p => p.LastLaunchFileTime).ToArray();
                        var top = full ? ShellLinks.TaskbarPins() :
                            latest.OrderByDescending(p => p.Launches).Take(5).Select(p => p.Link).ToArray();
                        return (top, latest: latest.Where(p => p.LastLaunchFileTime > 0).Take(3).Select(p => p.Link).ToArray());
                    }, result =>
                    {
                        recent = result.latest;
                        if (full == replacement.Value && !pins.Value.SequenceEqual(result.top)) pins.Value = result.top;
                    }).ConfigureAwait(false);
                    var first = await Task.WhenAny(edited, switched).ConfigureAwait(false);
                    cycle.Cancel();
                    await first.ConfigureAwait(false);
                    await Task.Delay(350, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
        }

        async Task UpdateClock()
        {
            try
            {
                while (!Stopping.IsCancellationRequested)
                {
                    var now = DateTime.Now;
                    await Task.Delay(TimeSpan.FromTicks(TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute),
                        Stopping);
                    clock.Value = DateTime.Now;
                }
            }
            catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
        }
    }

    private static UiNode Frequent(float width, IReadOnlyList<ShellLink> pins, Signal<string> status)
    {
        if (pins.Count == 0)
            return Tile(Row(Glyph("\uE71D"), Text("All apps")).Gap(8).ContentAlign(Alignment.Center),
                () => new ShellLink("All apps", "shell:AppsFolder").Launch(), label: "All apps").Width(112).Align(Alignment.Center);
        bool compact = width < 680;
        var links = pins.Select(pin =>
        {
            var icon = Icon(pin.Icon).Size(21);
            var content = compact ? icon : Row(icon, Text(pin.Name).FontSize(13).Font(Semibold))
                .Gap(9).ContentAlign(Alignment.Center);
            return Tile(content, () => pin.Launch(), label: pin.Name, status: status)
                .Padding(compact ? 4 : 6).Width(compact ? 46 : Auto);
        }).ToArray();
        var strip = Row(links).Height(Fill).Gap(8).ContentAlign(Alignment.Center);
        return Row(strip).Size(Fill).ContentAlign(Alignment.Center);
    }

    private static UiNode Tasks(float width, IReadOnlyList<ShellLink> pins, IReadOnlyList<ApplicationWindow> windows,
        Signal<nint> focused, Signal<string> status, IItem item)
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
            if (pin.Target != null && groups.Remove(pin.Target, out var group)) AddGroup(group, pin.Icon);
            else buttons.Add(Tile(Icon(pin.Icon).Size(24), () => pin.Launch(), label: pin.Name, status: status));
        }
        foreach (var (file, group) in groups) AddGroup(group, file.StartsWith("pid:", StringComparison.Ordinal) ? null : ShellLinks.Icon(file));
        foreach (var button in buttons) button.Width(Math.Min(44, Math.Max(0, width / buttons.Count - 3)));
        return Row(buttons.ToArray()).Gap(3).Size(Fill).ContentAlign(Alignment.Center);

        void AddGroup(ApplicationWindow[] group, string? source)
        {
            bool Active() => Array.Exists(group, w => focused.Value == w.Handle);
            void Select()
            {
                if (group.Length == 1) group[0].Toggle();
                else item.ShowMenu(group.Select(w => new LauncherEntry(w.Title, () => w.Activate())).ToArray());
            }
            string label = group.Length == 1 ? group[0].Title : $"{group.Length} windows · {group[0].Title}";
            var indicator = Canvas(c => c.Rectangle(c.Bounds, Active() ? Accent : Muted, cornerRadius: 2))
                .Height(3).Width(() => Active() ? 16 : group.Length > 1 ? 11 : 6);
            buttons.Add(Tile(Column(source == null ? Glyph("\uE737") : Icon(source).Size(24), indicator)
                .Gap(4).ContentAlign(Alignment.Center), Select, Active, label, status));
        }
    }

    private static UiNode SystemTray(Signal<DateTime> clock, MonitorContext monitor) =>
        Row(Tile(Row(Glyph("\uE701", 15), Glyph("\uE767", 15)).Gap(7).ContentAlign(Alignment.Center),
                ShellActions.QuickSettings, label: "Quick settings").Width(58),
            Tile(Column(Text(() => clock.Value.ToShortTimeString()).FontSize(12),
                    Text(() => clock.Value.ToShortDateString()).FontSize(12)).ContentAlign(Alignment.Right),
                ShellActions.Notifications).Width(98),
            Show(() => monitor.IsPerceived, () =>
                Tile(Canvas(c => c.Fill(Muted)).Width(1).Height(20), ShellActions.ShowDesktop, label: "Show desktop").Width(10)))
            .Gap(3).Size(Fill).ContentAlign(Alignment.Center);

    private static UiNode Glyph(string code, float size = 19) => Text(code).Font(Symbols).FontSize(size);

    private static void Logo(DrawContext canvas)
    {
        for (int y = 0; y < 2; y++)
            for (int x = 0; x < 2; x++)
                canvas.Rectangle(x * 12, y * 12, 11, 11, Gradient.Linear(Accent, new(29, 137, 245), 75));
    }

    private static UiNode Tile(UiNode child, Action click, Func<bool>? active = null,
        string? label = null, Signal<string>? status = null)
    {
        var motion = new Motion(whileHover: 1, whilePressed: .42f, durationMs: 95);
        var tile = Button(child, click, animation: motion, onHover: over =>
            {
                if (status != null) status.Value = over ? label ?? "" : "";
            }).Height(Percent(84)).ContentAlign(Alignment.Center)
            .Color(() => new Color(195, 220, 255, (byte)((active?.Invoke() == true ? 32 : 4) + motion.Value * 36)));
        return string.IsNullOrWhiteSpace(label) ? tile : tile.Label(label);
    }
}
