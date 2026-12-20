# Running the shared host

Publish with `dotnet publish TaskbarHost -c Release`. Keep the publish folder together. The default build uses the .NET 10 runtime; `-r win-x64 --self-contained true` bundles it. Run as the signed-in desktop user, without elevation.

| Command | Effect |
|---|---|
| `TaskbarHost.exe` | Start or contact the host, restoring enabled plugins on startup. |
| `TaskbarHost.exe register "C:\Plugins\Count\Count.dll"` | Start if needed, load the module on every screen and remember its path. |
| `TaskbarHost.exe disable sample.count` | Remove the plugin from startup and unload its instances. Register its DLL to enable it again. |
| `TaskbarHost.exe disable core.taskbar` | Remove the secondary bar and its subtree. |
| `TaskbarHost.exe enable core.taskbar` | Restore the built-in secondary bar. The same commands work with `core.startmenu`. |
| `TaskbarHost.exe stop` | Request shutdown. Enabled plugins stay in the startup list. |

The launcher exits after the host replies. The first launch starts a dedicated `TaskbarHost.exe --serve`; competing launches use a current-user named pipe scoped to the Windows session. Only one server owns the endpoint. Disabling the last external plugin leaves the host running. Restore happens when the host launches; there is no Windows login startup entry.

Files under `%LOCALAPPDATA%\WindowsTaskbarFramework` include `settings-core.plugins.json` (enabled DLLs in load order and disabled built-ins) and `host.log` (errors). A failed restore is logged and skipped; the path remains available for a later retry. Disable a missing plugin by ID to forget it. The launcher returns exit code 1 on error.

## One project for both launcher and module

Use a .NET 10 `WinExe` referencing `WindowsTaskbarFramework.Core`. The generated apphost runs `Main`; the host imports the corresponding managed DLL. Place `TaskbarHost.exe` and its dependencies alongside the launcher, or pass its absolute path as `hostPath`. A class library can omit `Main` and use the register command directly.

```csharp
using WindowsTaskbarFramework.Core;
using WindowsTaskbarFramework.Core.Interface;
using static WindowsTaskbarFramework.Core.Drawing.Components.UI;

public sealed class CountModule : IPluginModule
{
    public static Task Main() =>
        PluginLauncher.RegisterAsync(typeof(CountModule).Assembly.Location);

    public PluginRegistration Register() =>
        new("sample.count", (desktop, _) => new CountPlugin(desktop));
}

public sealed class CountPlugin(IDesktop desktop) : PluginBase
{
    public override string Id => "sample.count";

    public override void Initialize(PluginContext context)
    {
        var tray = desktop.GetBar("taskbar").GetRegion("tray");
        var count = Signal(context.Applications.Count);
        context.DesktopChanged += () => count.Value = context.Applications.Count;
        tray.RegisterWidget("count", layout =>
        {
            layout.RequestWidth(Auto);
            return Text(() => $"{count.Value} windows").Padding(6);
        });
    }
}
```

Export one public parameterless `IPluginModule`. `Register` runs once per assembly path. Use a unique ID outside `core.*` and return a fresh instance with that ID from each factory call. A launcher registration explicitly enables the plugin, regardless of `AutoLoad`. Keep private dependencies with the module and use paths relative to its assembly location for assets. The host shares its core assembly and resolves other dependencies in the module's load context.

## Lifetime and layout

- Each monitor has its own synchronous `IPluginManager`, desktop and plugin instances. Use the manager for screen-local changes. Launcher commands control persistent session-wide enablement. `PluginContext.Shared` holds shared snapshots for a registration.
- Create contributions in `Initialize`. The built-in bar is 40 logical pixels high at the bottom, follows Windows auto-hide, and has `start`, `applications` and `tray` regions. It leaves Explorer and Windows keys alone. Its Start button opens the combined plugin menu and requests native Start if there are no entries. The tray contains a clock and plugin items; it doesn't mirror Explorer notification icons.
- Bars stack by edge. `MonitorId` filters a screen-local instance; use `VisibleWhen` for changing monitor roles. Regions and items sort by `Order`, then creation time. `Auto` regions sum pixel requests, using the bar thickness for each icon or unresolved item. Unspecified widget dimensions fill available space. Size changes queue another layout pass. Read `Chain` after allocation.
- Registrations belong to the plugin that created them through its desktop handles, even inside another plugin's bar. Unload cancels work, detaches desktop notifications, removes menu sections and contributions, then calls `Dispose`. Removing a parent removes its subtree, including contributions from other plugins. Re-enable dependent plugins after recreating a parent.
- Call `context.PostAsync` to return to the screen thread. Avoid blocking it or calling the launcher synchronously from it. Handle external subscriptions and resources in `Dispose`.
- Only register trusted DLLs. A shared process cannot contain a native crash, an unhandled background exception or a hung callback. The host catches initialization failures, skips failing menu providers, and hides widgets that throw during rendering. Disabled registrations and their assemblies remain available for reload until host shutdown. Stop the host before replacing loaded binaries.
