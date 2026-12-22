# Running the shared host

This guide documents the supported plugin surface: `Plugin`, `Desktop` handles,
UI builders, and the extension APIs below. Names such as `WindowsHost`,
`ScreenThread`, `BarWindow`, `Engine`, and the renderer's `Widget` are host
implementation details, not plugin entry points. Use `region.Widget` or
`region.Icon` to register UI, and `Desktop`/`Monitor` services from `Initialize()`.

Publish with `dotnet publish TaskbarHost -c Release`. Keep the publish folder together. The default build uses the .NET 10 runtime; `-r win-x64 --self-contained true` bundles it. Run as the signed-in desktop user, without elevation.

| Command | Effect |
|---|---|
| `TaskbarHost.exe` | Start or contact the host, restoring enabled plugins on startup. |
| `TaskbarHost.exe register "C:\Plugins\Count\Count.dll"` | Start if needed, load the module on every screen and remember its path. |
| `TaskbarHost.exe debug "C:\Plugins\Count\Count.dll"` | Enable the plugin and watch this DLL for rebuilds. |
| `TaskbarHost.exe disable sample.count` | Unload the plugin and keep it disabled at startup. Re-enable it in **Manage Plugins** or register its DLL again. |
| `TaskbarHost.exe disable core.taskbar` | Remove the secondary bar and its subtree. |
| `TaskbarHost.exe enable core.taskbar` | Enable the built-in secondary bar. |
| `TaskbarHost.exe stop` | Request shutdown. Enabled plugins stay in the startup list. |

The launcher exits after the host replies. The first launch starts a supervisor (`--watch`) and a shared low-integrity process (`--runtime`); the supervisor restarts a failed runtime. Competing launches use a current-user named pipe scoped to the Windows session. Only one server owns the endpoint. Disabling the last external plugin leaves the runtime running. Restore happens when the host launches; there is no Windows login startup entry.

The secondary taskbar starts disabled unless explicitly enabled. To turn it on or manage other plugins, open the **Windows Taskbar Framework** notification-area icon and choose **Manage Plugins**. When the bar is enabled, the same command is available by right-clicking its Start or Actions button.

The runtime stores `settings-core.plugins.json` (registrations and enablement) and `host.log` in `LocalAppDataLow\WindowsTaskbarFramework`. It reads legacy settings from `%LOCALAPPDATA%\WindowsTaskbarFramework` if the corresponding file is missing. Supervisor and launcher errors go to `host.log` in that legacy directory. A failed restore is logged and skipped; the path remains available for a later retry. The launcher returns exit code 1 on error.

## One project for both launcher and module

Use a .NET 10 `WinExe` referencing `WindowsTaskbarFramework.Core`. The generated apphost runs `Main`; the host imports the corresponding managed DLL. Place `TaskbarHost.exe` and its dependencies alongside the launcher, or pass its absolute path as `hostPath`. A class library can omit `Main` and use the register command directly.

```csharp
using WindowsTaskbarFramework;
using WindowsTaskbarFramework.Hosting;
using static WindowsTaskbarFramework.UI;

[Plugin("sample.count", Name = "Window Count", Version = "1.0")]
public sealed class CountPlugin : Plugin
{
    public static Task Main() =>
        PluginLauncher.RegisterAsync(typeof(CountPlugin).Assembly.Location);

    public override void Initialize()
    {
        var tray = Desktop.FindBar("taskbar")?.FindRegion("tray");
        if (tray == null) return;
        var count = Signal(Applications.Count);
        DesktopChanged += () => count.Value = Applications.Count;
        tray.Widget("count", Text(() => $"{count.Value} windows").Padding(6)).Width(Auto);
    }
}
```

Export one public `Plugin` class with a public parameterless constructor and a unique `[Plugin]` ID outside `core.*`. `Name`, `Author`, `Description`, `Version` and `Website` are optional. `Metadata` and each registration's `Owner` expose immutable `PluginMetadata`. Inspect `Plugins.Registered` or `Plugins.Loaded` for snapshots, `Plugins.Get(id)` or `Plugins.Find(id)` for a registration, and `Plugins.IsRegistered(id)` or `Plugins.IsLoaded(id)` for membership. The host reads the ID before construction, creates one instance per monitor and supplies services before `Initialize()`. See [Hello World](../examples/HelloWorld/README.md) for a runnable class library.

Built-ins and external plugins use the same `Plugin` base class. Access `Desktop`, `Plugins`, `Monitor` and other services from `Initialize()` onward. Keep private dependencies alongside the DLL and locate assets through `PluginDirectory`. The host shares its core assembly and resolves other dependencies in the module's load context.

## Declaring and finding desktop items

| Declare a new resource | Require an existing one | Look up an optional one |
|---|---|---|
| `Desktop.Bar(id, edge, thickness)` | `Desktop.GetBar(id)` | `Desktop.FindBar(id)` |
| `bar.Region(id, size)` | `bar.GetRegion(id)` | `bar.FindRegion(id)` |
| `region.Widget(id, build)` or `region.Icon(id, build)` | `region.GetItem(id)` | `region.FindItem(id)` |

Declarations reject duplicate IDs within a parent. `Get…` throws `InvalidOperationException` for a missing ID. `Find…` returns `null` and checks only what's present at the time of the call. For example, this skips the icon if the tray hasn't loaded yet:

```csharp
Desktop.FindBar("taskbar")?.FindRegion("tray")?.Icon(Id, _ => Text("Hi"));
```

Pass a node directly for simple content. For local logic, the widget initializer runs once at registration:

```csharp
tray.Widget("counter", widget =>
{
    var clicks = Signal(0);
    widget.Width(Auto);
    return Button(Text(() => $"Clicks: {clicks.Value}"), () => clicks.Value++);
});
```

Use `Component(layout => ...)` when the tree itself depends on size or a signal.
Read `widget.Layout` in bindings after allocation. `widget.RunAsync(compute, apply)` runs work
off-thread and applies on the screen. `widget.Stopping` is canceled when the item or a parent
is removed. Creating a desktop handle doesn't create a native window; the first visible layout does.

## Debug builds and recovery

Call `PluginLauncher.DebugAsync(path)` or use the `debug` command once, then rebuild in place. The mode persists across host restarts. `IsDebug` exposes it to the plugin. Debug builds load managed assemblies and adjacent PDBs from streams, so `Assembly.Location` is empty. The host watches the main DLL, waits 400 ms for writes to settle, and creates a new load context, registration, shared data and instances. Changes to dependencies alone require rebuilding the main DLL or repeating `debug`. Native libraries can remain locked.

The host validates the module and ID before switching. If initialization fails, it tries to recreate the previous instances from the last working registration. Check `host.log` for reloads, failures and stack traces with source locations when matching symbols are available. The debug launcher returns full exception details. Use `register` to switch back to regular loading.

The host logs managed callback failures and restarts the affected plugin across screens. Concurrent reports during teardown count as one incident. Five incidents in a rolling 60 seconds disable that plugin in startup settings. Register it again (or `enable` a built-in) after fixing it. The supervisor restarts a host that exits with a nonzero code, stopping after five such exits in 60 seconds. A normal `stop` ends both processes. Process-wide crashes cannot always be attributed to an individual plugin.

## Contribution types and Quick Actions

A plugin declares a screen-local extension point with `ContributionType<T>("my.plugin.feature")`.
The returned reader's `Get()` takes a snapshot in registration order. Call `entry.TryInvoke(feature => ...)`
on the screen thread so unloaded entries are skipped and the host attributes failures to the provider.
Providers use `Contribute<T>("my.plugin.feature", implementation)` and may load before the owner.
Both sides must use the same contract type from a shared assembly. Dispose the returned registration to
withdraw early. Unloading removes that plugin's registrations automatically.

## Query processors

Import `WindowsTaskbarFramework.BuiltIn`, `.Queries` and `.Drawing` under the same root.
Declare a processor in `Initialize()` and optionally publish it to one or more groups:

```csharp
QueryProcessor("example.time",
    query => query.Equals("time", StringComparison.OrdinalIgnoreCase) ? 1 : 0,
    _ => new QueryResult("Local time", area => area.Text(DateTime.Now.ToString("T"),
        40, Colors.White, alignment: Alignment.Center)))
    .ContributeTo(Taskbar.Queries);
```

Any plugin can call `var session = Queries(["example.time", Taskbar.Queries], maxResults: 2);`.
On the screen thread, `session.Search(text)` returns the completed results so far.
Render each with `result.Render(area)` in its own `DrawContext`. Read `session.Results` in
a reactive binding or listen to `session.Changed` for asynchronous completions and provider changes.
The session considers each processor once, ranks scores in `(0, 1]` and processes only the top N.
Ties follow source order then registration order. Return zero to abstain.

To share parsing between scoring and processing, use `QueryProcessor(id, text => { ... })`.
Return `null` for no match or `Match(score, () => Compute(parsed))` to defer work until selection.
For asynchronous processing use `Match(score, async token => ...)` or the two-argument
`async (text, token) => ...` processing callback. Scoring and synchronous processing run on the
screen thread. Move expensive CPU work to `Task.Run` and honor the token.
Repeated searches for the same text reuse the current results. New text, `Reset()`, provider changes
and disposal cancel pending work and invalidate old callbacks. Use one session per independent
consumer. Dispose short-lived sessions; plugin unload disposes the rest.

Pass `queries: session` to `ShowPalette` to place the selected previews automatically. Quick Actions uses
`Queries(Taskbar.Queries)` (default limit one). The palette trims the query and inserts each preview
after search entries with equal or higher confidence. When other results match, each preview gets
one row (44 logical pixels); otherwise it gets the entire result area. Adapt via `area.Height`.

For example, `Example 2-2` scores 0.8 for either `2` or `2-2`. The calculator scores 0.2 for a
number alone, 0.9 for an expression, and 1 for an explicit calculation such as `=2`.

An optional `Action: action => ...` callback on `QueryResult` handles Enter or a click on the preview.
Return `true` to close or `false` to redraw and keep the query. Set `action.Feedback` for a message
in the footer and `ActionLabel` on the processor for the default hint. The calculator calls
`action.CopyText` with the displayed value. `action.CopyImage()` copies the preview at monitor resolution.
The graph supplies a drawing callback to `CopyImage` to render a full-size plot even from a compact row.
Both show **Copied!** on success and stay open.

`Input: new QueryInput(RightDrag: ..., Scroll: ..., Hint: ...)` lets the winning processor
handle right-button drag deltas in logical pixels and wheel movement in fractional notches.
The palette redraws just that preview without running the search again. Drags must start
on the preview; scrolling elsewhere still navigates the list.

Two independently enabled built-ins share the same expression syntax:

- `core.calculator`: try `2(3 + 4)`, `3.pow(2)`, `3 pow(2)`, `pow(3, 2)`, `3^2`, `3²`,
  `√9`, `√(9)`, `sqrt 9` or `sqrt(9)`. A leading `=` is optional.
- `core.graph`: try `2x`, `y²`, `y = √x`, `sin(y)`, `f(y) = 2y + 1` or `plot 3`. Use either
  `x` or `y` for a 2D curve. Expressions with both variables, like `2x+y` or `sin(x)*cos(y)`,
  give a 3D surface. `z = 2x+y` and `f(x,y) = 2x+y` also work. Each input ranges over `[-10, 10]`
  initially and the vertical range adjusts to the samples. Trigonometric functions use radians.
  Scroll over either graph to zoom around its center. Right-drag a 3D surface to orbit.
  Copy preserves the view; changing the expression resets it.

## Lifetime and layout

- Each monitor has its own synchronous `IPluginManager`, desktop and plugin instances. Use `Plugins.Load(id)` and `Plugins.Unload(id)` for screen-local changes. Launcher commands control persistent session-wide enablement. `Shared` holds shared snapshots for a registration.
- One plugin can contribute several features in `Initialize`. For example, [`core.taskbar`](../core/Default/Taskbar/Plugin.cs) creates a bar, its `start`, `applications` and `tray` regions, their widgets, and the standalone `actions` menu. The [Quick Actions helper](../core/Default/Taskbar/QuickActions.cs) belongs to that same plugin. Disabling `core.taskbar` removes all these contributions together.
- Any plugin can call `ShellLinks.Programs()` from `WindowsTaskbarFramework.Windows` to list user and shared Start shortcuts. Each `ShellLink` exposes `Name`, `Path`, `Icon` and `Launch()`. Listing shortcuts registers no menu.
- Actions and Show Desktop appear only on the monitor under the pointer. The Actions button opens the palette on that monitor. It searches actions, pinned links, open windows and installed shortcuts. Select **Open Start menu** to open Start with its extensions, falling back to native Start when empty. No shortcut is registered.
- The palette promotes the last three distinct selections across monitors for this host session. Recent Start pins fill any remaining slots. Typing ranks all results by fuzzy match.
- Alongside Explorer, the 40 DIP bar shows the five most frequently launched Start pins, breaking ties by recency then pin order. `ShellLinks.StartUsageAsync()` uses Windows PowerShell's `Export-StartLayout` and `Get-StartApps`, caches the layout in memory and checks matching UserAssist counts and timestamps locally. Windows may omit launches or disable tracking. Framework launches count during this session. The bar falls back to All apps when export is unavailable. `ShellLinks.WaitForChangeAsync` watches for updates; use these APIs off the screen thread.
- A trusted plugin can call `await bar.ReplaceExplorerAsync(Stopping)` on a visible `IBar` after an explicit user opt-in. Start one session across all monitors. Dispose the returned session to restore Explorer. The framework also releases it on bar removal or plugin unload. **Ctrl+Alt+Shift+F10** requests emergency restoration. See [guard behavior](BarWindows.md).
- The 48 DIP replacement groups windows by executable on each screen, uses desktop shortcuts from the Windows taskbar pins folder, and shows a picker for multiple windows via `IItem.ShowMenu`. The network and volume glyphs open Quick Settings; the clock opens notifications. `ShellActions` sends Windows shortcuts, so keyboard remapping applies. Native notification icons, live device status, jump lists, thumbnails, packaged taskbar pins and Explorer's pin order are not mirrored.
- Bars stack by edge. `MonitorId` filters a screen-local instance; use `VisibleWhen` for changing monitor roles. Regions and items sort by `Order`, then creation time. `Auto` regions sum pixel requests, using the bar thickness for each icon or unresolved item. Unspecified widget dimensions fill available space. Size changes queue another layout pass. Read `Chain` after allocation.
- Registrations belong to the plugin that created them through its desktop handles, even inside another plugin's bar. Unload cancels work, detaches desktop notifications, removes menu sections and contributions, then calls `Dispose`. Removing a parent removes its subtree, including contributions from other plugins. Re-enable dependent plugins after recreating a parent.
- Call `PostAsync` to return to the screen thread. Avoid blocking it or calling the launcher synchronously from it. Handle external subscriptions and resources in `Dispose`.
- `disable` removes external registrations from all screens immediately. Registering the same path in regular mode within five minutes reuses the regular factory and shared data with fresh instances. Debug registration always reads the latest build. After five minutes the host drops its cache entry and calls `AssemblyLoadContext.Unload()`. The next registration loads the DLL again. Screen-local `Unload` and built-ins do not use this timer.
- .NET releases the assembly and file locks when garbage collection reclaims the load context. Running plugin code or external references can delay that. Stop the host if you need to replace a DLL that's still locked.
- Only register trusted DLLs. A shared process cannot contain a native crash, an unhandled background exception or a hung callback. The host catches initialization failures, skips failing menu providers, and hides widgets that throw during rendering.
