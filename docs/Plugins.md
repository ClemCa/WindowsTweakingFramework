# Running the shared host

Publish with `dotnet publish TaskbarHost -c Release`. Keep the publish folder together. The default build uses the .NET 10 runtime; `-r win-x64 --self-contained true` bundles it. Run as the signed-in desktop user, without elevation.

| Command | Effect |
|---|---|
| `TaskbarHost.exe` | Start or contact the host, restoring enabled plugins on startup. |
| `TaskbarHost.exe register "C:\Plugins\Count\Count.dll"` | Start if needed, load the module on every screen and remember its path. |
| `TaskbarHost.exe debug "C:\Plugins\Count\Count.dll"` | Enable the plugin and watch this DLL for rebuilds. |
| `TaskbarHost.exe disable sample.count` | Remove the plugin from startup and unload its instances. Register its DLL to enable it again. |
| `TaskbarHost.exe disable core.taskbar` | Remove the secondary bar and its subtree. |
| `TaskbarHost.exe enable core.taskbar` | Restore the built-in secondary bar. The same commands work with `core.startmenu`. |
| `TaskbarHost.exe stop` | Request shutdown. Enabled plugins stay in the startup list. |

The launcher exits after the host replies. The first launch starts a supervisor (`--watch`) and a dedicated host (`--serve`); competing launches use a current-user named pipe scoped to the Windows session. Only one server owns the endpoint. Disabling the last external plugin leaves the host running. Restore happens when the host launches; there is no Windows login startup entry.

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

Export one public parameterless `IPluginModule`. `Register` runs once per assembly load. Use a unique ID outside `core.*` and return a fresh instance with that ID from each factory call. A launcher registration explicitly enables the plugin, regardless of `AutoLoad`. Keep private dependencies with the module and use `context.PluginDirectory` for assets. The host shares its core assembly and resolves other dependencies in the module's load context.

## Debug builds and recovery

Call `PluginLauncher.DebugAsync(path)` or use the `debug` command once, then rebuild in place. The mode persists across host restarts. `context.IsDebug` exposes it to the plugin. Debug builds load managed assemblies and adjacent PDBs from streams, so `Assembly.Location` is empty. The host watches the main DLL, waits 400 ms for writes to settle, and creates a new load context, registration, shared data and instances. Changes to dependencies alone require rebuilding the main DLL or repeating `debug`. Native libraries can remain locked.

The host validates the module and ID before switching. If initialization fails, it tries to recreate the previous instances from the last working registration. Check `host.log` for reloads, failures and stack traces with source locations when matching symbols are available. The debug launcher returns full exception details. Use `register` to switch back to regular loading.

The host logs managed callback failures and restarts the affected plugin across screens. Concurrent reports during teardown count as one incident. Five incidents in a rolling 60 seconds disable that plugin in startup settings. Register it again (or `enable` a built-in) after fixing it. The supervisor restarts a host that exits with a nonzero code, stopping after five such exits in 60 seconds. A normal `stop` ends both processes. Process-wide crashes cannot always be attributed to an individual plugin.

## Lifetime and layout

- Each monitor has its own synchronous `IPluginManager`, desktop and plugin instances. Use the manager for screen-local changes. Launcher commands control persistent session-wide enablement. `PluginContext.Shared` holds shared snapshots for a registration.
- One plugin can contribute several features in `Initialize`. For example, [`core.taskbar`](../core/Default/Taskbar/Plugin.cs) creates a bar, its `start`, `applications` and `tray` regions, their widgets, and the standalone `actions` menu. The [Quick Actions helper](../core/Default/Taskbar/QuickActions.cs) belongs to that same plugin. Disabling `core.taskbar` removes all these contributions together. The `core.startmenu` plugin is independent.
- The Actions button opens the palette on that monitor. It searches actions, pinned links, open windows and installed shortcuts. Select **Open Start menu** to open Start with its extensions, falling back to native Start when empty. No shortcut is registered.
- The palette promotes the last three distinct selections across monitors for this host session. Recent Start pins fill any remaining slots. Typing ranks all results by fuzzy match.
- Alongside Explorer, the 40 DIP bar shows the five most frequently launched Start pins, breaking ties by recency then pin order. `ShellLinks.StartUsageAsync()` uses Windows PowerShell's `Export-StartLayout` and `Get-StartApps`, caches the layout in memory and checks matching UserAssist counts and timestamps locally. Windows may omit launches or disable tracking. Framework launches count during this session. The bar falls back to All apps when export is unavailable. `ShellLinks.WaitForChangeAsync` watches for updates; use these APIs off the screen thread.
- Replacement is opt-in. After a successful frame, a plugin can call `await bar.ReplaceExplorerAsync(token)` once on a screen thread. Retain the returned guard and dispose it asynchronously to restore Explorer. `context.TaskbarReplaced` and `DesktopChanged` reflect the guard across screens, including emergency restoration. Normal Explorer auto-hide doesn't switch modes.
- The 48 DIP replacement groups windows by executable on each screen, uses desktop shortcuts from the Windows taskbar pins folder, and shows a picker for multiple windows via `IItem.ShowMenu`. The network and volume glyphs open Quick Settings; the clock opens notifications. `ShellActions` sends Windows shortcuts, so keyboard remapping applies. Native notification icons, live device status, jump lists, thumbnails, packaged taskbar pins and Explorer's pin order are not mirrored.
- Bars stack by edge. `MonitorId` filters a screen-local instance; use `VisibleWhen` for changing monitor roles. Regions and items sort by `Order`, then creation time. `Auto` regions sum pixel requests, using the bar thickness for each icon or unresolved item. Unspecified widget dimensions fill available space. Size changes queue another layout pass. Read `Chain` after allocation.
- Registrations belong to the plugin that created them through its desktop handles, even inside another plugin's bar. Unload cancels work, detaches desktop notifications, removes menu sections and contributions, then calls `Dispose`. Removing a parent removes its subtree, including contributions from other plugins. Re-enable dependent plugins after recreating a parent.
- Call `context.PostAsync` to return to the screen thread. Avoid blocking it or calling the launcher synchronously from it. Handle external subscriptions and resources in `Dispose`.
- `disable` removes external registrations from all screens immediately. Registering the same path in regular mode within five minutes reuses the regular factory and shared data with fresh instances. Debug registration always reads the latest build. After five minutes the host drops its cache entry and calls `AssemblyLoadContext.Unload()`. The next registration loads the DLL again. Screen-local `Unload` and built-ins do not use this timer.
- .NET releases the assembly and file locks when garbage collection reclaims the load context. Running plugin code or external references can delay that. Stop the host if you need to replace a DLL that's still locked.
- Only register trusted DLLs. A shared process cannot contain a native crash, an unhandled background exception or a hung callback. The host catches initialization failures, skips failing menu providers, and hides widgets that throw during rendering.
