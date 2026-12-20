using WindowsTaskbarFramework.Core.Interface;
using WindowsTaskbarFramework.Core.Drawing;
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

    public override void Initialize(PluginContext context)
    {
        var bar = desktop.CreateBar(BarId, Edge.Bottom, 40);
        bar.Background = new Color(28, 29, 34, 248);
        var start = bar.CreateRegion(StartRegionId, 72);
        var apps = bar.CreateRegion(ApplicationsRegionId, Fill);
        var tray = bar.CreateRegion(TrayRegionId, Auto);
        IWidget? button = null;
        button = start.RegisterWidget("launcher", _ =>
            Button(Text("Start"), () => button!.ShowStartMenu()).Size(Fill).ContentAlign(Alignment.Center));

        var windows = Signal(context.Applications);
        var focused = Signal(context.ForegroundWindow);
        context.DesktopChanged += () =>
        {
            windows.Value = context.Applications;
            focused.Value = context.ForegroundWindow;
        };
        apps.RegisterWidget("windows", _ => Row(windows.Value
            .Where(w => w.MonitorId == context.Monitor.Id)
            .Select(w => Button(Text(w.Title).Width(Fill), () => w.Activate())
                .Color(() => focused.Value == w.Handle ? new Color(55, 87, 124) : new Color(45, 46, 52))
                .Size(Fill).Padding(6)).ToArray()).Size(Fill).Gap(3));

        var clock = Signal(DateTime.Now.ToShortTimeString());
        tray.RegisterWidget("clock", layout =>
        {
            layout.RequestWidth(84);
            return Text(() => clock.Value).Align(Alignment.Center);
        });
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
                    await context.PostAsync(() => clock.Value = DateTime.Now.ToShortTimeString()).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (context.Stopping.IsCancellationRequested) { }
            catch (ObjectDisposedException) { }
        }
    }
}
