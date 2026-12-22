# Windows host lifecycle internals

`WindowsHost` and `ScreenThread` are framework implementation types, not supported
plugin APIs. Plugins are loaded by `TaskbarHost` and should use the services on
their `Plugin` instance (`Desktop`, `Monitor`, and events); see
[Plugins.md](Plugins.md). This page describes the host layer for framework
development and integration.

The [shared host](Plugins.md) starts one `WindowsHost` per interactive session and attaches the plugin runtime. The lower-level `WindowsHost` owns display discovery, monitor roles, screen threads and shutdown. Used directly, it creates no visible UI by default. This example adds a secondary bar and leaves Explorer and the Windows key alone.

```csharp
using WindowsTaskbarFramework.Drawing;
using WindowsTaskbarFramework;
using WindowsTaskbarFramework.Hosting;
using WindowsTaskbarFramework.Rendering;
using WindowsTaskbarFramework.Windows;
using static WindowsTaskbarFramework.UI;

await using var host = await WindowsHost.StartAsync(screen => screen.InvokeAsync(() =>
{
    var window = new BarWindow(screen, Edge.Top, 32, autoHide: true);
    var count = Signal(screen.Applications.Count);
    screen.DesktopChanged += () => count.Value = screen.Applications.Count;
    var widget = new Widget(_ => Text(() => $"{count.Value} windows")
        .Align(Alignment.Center), window.MeasureText);
    window.Add(widget, bar => bar);
    window.Show();
    screen.Stopping += widget.Dispose;
}), stoppingToken);
await host.Completion;
```

`StartAsync` waits for initialization on every connected display. The callback also runs on hotplug. Return `screen.InvokeAsync(...)` for screen-owned work, or pass `runtime.AttachAsync` as the callback to attach a `PluginRuntime` to each screen. Avoid synchronous waits on the worker. Keep initialization short and pass cancellation through to any external work. Initialization failure tears down the host and faults startup or `Completion`.

Use `host.Screens` for a snapshot of workers. Read `Display`, `ForegroundWindow`, `IsFullscreen` and `Applications` on the worker. `DesktopChanged` publishes the latest snapshot; intermediate updates may be coalesced. `MonitorRolesChanged` covers primary, foreground and pointer monitor changes. Windows display names identify current display routes and can change after reconnection. Coordinates in `DisplayInfo` are physical; bar thickness is in logical pixels.

The application list is desktop-wide. Filter by `MonitorId` for a per-display view. It excludes hidden, cloaked, untitled and host-process windows and most owned/tool windows. `Activate()` requests restoration and foreground activation, subject to Windows restrictions. Fullscreen detection uses the foreground client area; covered displays lower their bars while keeping existing work-area reservations.

Call `host.Stop()`, cancel the token, or dispose asynchronously. On removal or shutdown each worker calls `Stopping`, unloads plugins and releases remaining windows. The host forgets retired screen roots. Await shutdown from outside the worker. The session mutex prevents multiple owners. `TaskbarHost` handles launcher registration separately. No plugin directory scanning or automatic shell suppression is involved.

## Settings

Plugin settings use the protected `Plugin.Config` property (`PluginConfig.ReadAsync`,
`WriteAsync` and `RemoveAsync`). The API stores per-plugin keys in a fixed JSON file
shared across screens; keys are data, never paths. The reduced-integrity runtime
stores settings and its logs under `%LOCALAPPDATA%\..\LocalLow\WindowsTaskbarFramework`
(`LocalAppDataLow`), with legacy-file fallback. Supervisor logs remain under normal
`%LOCALAPPDATA%\WindowsTaskbarFramework`.
