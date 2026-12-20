using WindowsTaskbarFramework.Core.Interface;
using WindowsTaskbarFramework.Core.Drawing;
using WindowsTaskbarFramework.Core.Drawing.Components;
using static WindowsTaskbarFramework.Core.Drawing.Components.UI;

namespace WindowsTaskbarFramework.Core.Default;

/// <summary>Secondary bar using the same desktop API as external plugins.</summary>
public sealed class TaskbarPlugin(IDesktop desktop) : PluginBase
{
    public const string PluginId = "core.taskbar";
    public override string Id => PluginId;

    public const string BarId = "taskbar";
    public const string StartRegionId = "start";
    public const string ApplicationsRegionId = "applications";
    public const string TrayRegionId = "tray";

    private static readonly Typeface Semibold = new(Weight: 600);
    private static readonly Color Accent = new(119, 215, 255);
    private static readonly Color Muted = new(174, 189, 209);

    public override void Initialize(PluginContext context)
    {
        var bar = desktop.CreateBar(BarId, Edge.Bottom, 40);
        bar.Background = new Color(19, 25, 36, 248);
        var start = bar.CreateRegion(StartRegionId, 84);
        var apps = bar.CreateRegion(ApplicationsRegionId, Fill);
        var tray = bar.CreateRegion(TrayRegionId, Auto);
        IWidget? button = null;
        button = start.RegisterWidget("launcher", _ =>
            Row(BarButton(Row(Canvas(DrawLauncher).Size(14), Text("Start").Font(Semibold).FontSize(13))
                .Gap(7).ContentAlign(Alignment.Center), () => button!.ShowStartMenu(), () => true))
                .Size(Fill).Padding(4));

        var windows = Signal(context.Applications);
        var focused = Signal(context.ForegroundWindow);
        context.DesktopChanged += () =>
        {
            windows.Value = context.Applications;
            focused.Value = context.ForegroundWindow;
        };
        apps.RegisterWidget("windows", _ =>
        {
            var buttons = windows.Value.Where(w => w.MonitorId == context.Monitor.Id)
                .Select(w => WindowButton(w.Title, () => w.Activate(), () => focused.Value == w.Handle))
                .ToArray();
            return Row(buttons).Gap(4).Padding(4).Height(Fill).Width(8 + buttons.Length * 204);
        });

        var clock = Signal(DateTime.Now);
        tray.RegisterWidget("clock", layout =>
        {
            layout.RequestWidth(Auto);
            return Row(
                Canvas(c => c.Fill(new Color(255, 255, 255, 40))).Width(1).Height(20),
                Column(
                    Text(() => clock.Value.ToShortTimeString()).Font(Semibold).FontSize(13),
                    Text(() => clock.Value.ToString("ddd, MMM d")).FontSize(11).Color(Muted))
                    .ContentAlign(Alignment.Right))
                .Gap(10).Padding(3).ContentAlign(Alignment.Center).Align(Alignment.Center);
        }).Order = int.MaxValue;
        _ = UpdateClock();
        async Task UpdateClock()
        {
            try
            {
                while (!context.Stopping.IsCancellationRequested)
                {
                    var now = DateTime.Now;
                    await Task.Delay(TimeSpan.FromTicks(TimeSpan.TicksPerMinute - now.Ticks % TimeSpan.TicksPerMinute),
                        context.Stopping).ConfigureAwait(false);
                    await context.PostAsync(() => clock.Value = DateTime.Now).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (context.Stopping.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
        }
    }

    private static void DrawLauncher(DrawContext canvas)
    {
        for (int y = 0; y < 3; y++)
            for (int x = 0; x < 3; x++)
                canvas.Rectangle(x * 5, y * 5, 4, 4, x == 1 && y == 1 ? Colors.White : Accent, cornerRadius: 1);
    }

    private static UiNode WindowButton(string title, Action activate, Func<bool> active)
    {
        var marker = Canvas(c => c.Rectangle(c.Bounds, active() ? Accent : Muted, cornerRadius: 2))
            .Width(3).Height(() => active() ? 16 : 5);
        var label = Text(title).Width(Fill).FontSize(13).Color(() => active() ? Colors.White : new Color(217, 226, 238));
        return BarButton(Row(marker, label).Width(Fill).Gap(8).ContentAlign(Alignment.Left), activate, active);
    }

    private static UiNode BarButton(UiNode content, Action click, Func<bool> active)
    {
        var hovered = Signal(false);
        var pressed = Signal(false);
        return Button(content, click, onHover: value => hovered.Value = value,
                onPressed: value => pressed.Value = value)
            .Size(Fill).Padding(7).ContentAlign(Alignment.Center)
            .Color(() => pressed.Value ? new Color(29, 57, 78)
                : active() ? hovered.Value ? new Color(48, 86, 115) : new Color(35, 65, 89)
                : hovered.Value ? new Color(48, 59, 76) : new Color(31, 39, 53));
    }
}
