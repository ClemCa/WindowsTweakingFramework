# WindowsTaskbarFramework

Build taskbars, widgets and Settings pages in C# on Windows. The host runs a plugin instance on each display. Explorer stays available by default.

## Run the sample

Use the .NET 10 SDK and a non-elevated PowerShell session in the repository root.

```powershell
dotnet publish TaskbarHost -c Release
dotnet build examples/HelloWorld -c Release
$hostExe = Resolve-Path TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe
$sample = Resolve-Path examples\HelloWorld\bin\Release\net10.0\HelloWorld.dll
& $hostExe debug $sample
```

`debug` registers the DLL and watches for rebuilds. Use `register` for a regular installation. **Only install DLLs you trust.** Plugins can read user data and affect each other.

`TaskbarHost --watch` supervises one Windows low-integrity runtime for all plugins. Built-ins and extensions use the same C# API. TaskbarHost rejects elevated launches. See [privilege separation](docs/PrivilegeSeparation.md) for details.

Click **Say hello** on the top bar. Open **Settings → Hello World** from the framework tray menu to reset the counter. To attach the sample's **Hi** button to the built-in taskbar, enable `core.taskbar` in **Manage Plugins** or run `& $hostExe enable core.taskbar`.

```powershell
& $hostExe disable sample.hello
& $hostExe stop
```

Registrations persist across launches. Run `& $hostExe` to start again. Runtime logs and settings live under `%LOCALAPPDATA%\..\LocalLow\WindowsTaskbarFramework` (`LocalAppDataLow`), with legacy-file fallback. Supervisor logs remain under normal `%LOCALAPPDATA%\WindowsTaskbarFramework`. This is not secure against other plugins in the shared worker.

## Write a plugin

See the [plugin development guide](docs/PluginDevelopment.md) for complete examples.

Reference [the core project](core/WindowsTaskbarFramework.Core.csproj) from a `net10.0` class library. Export exactly one public `[Plugin]` class per DLL, with a stable ID and a public parameterless constructor.

```csharp
using WindowsTaskbarFramework;
using WindowsTaskbarFramework.BuiltIn;
using static WindowsTaskbarFramework.UI;

[Plugin("demo.counter", Name = "Counter")]
public sealed class Counter : Plugin
{
    public override void Initialize()
    {
        var count = Signal(0);
        string Value() => $"Clicks: {count.Value}";

        Desktop.WhenAvailable(Taskbar.Bar, Taskbar.Tray, tray =>
            tray.Icon(Id, _ => Button(Text("+"), () => count.Value++)));

        Settings.Widget("counter", Row(
            Text(Value).Width(Fill),
            Button(Text("Reset"), () => count.Value = 0).Width(96).Height(36)
        ).Size(Fill));
    }
}
```

`WhenAvailable` runs when the target is registered, including hidden targets. It runs again if the target is recreated. Dispose the returned subscription to detach. Registrations and property overrides made in the callback are removed on detach; unloading the plugin removes its remaining contributions. Use `FindBar` for a one-time lookup or `GetBar` when absence is an error.

### Settings

- `Settings.Widget(id, content, height: 56, order: 0)` adds a row to your plugin's page. Pass a node or `layout => ...` to build on demand. Heights are device-independent pixels. Smaller orders appear first.
- `Settings.Widget(...)` adds a row to your plugin’s own page. To share, name a page with `SettingsPage("core.taskbar", "Taskbar")`. Other plugins join with `SettingsPage("core.taskbar").Widget(...)`. The matching plugin’s title takes priority, then another active contributor’s title, then the shared ID. Private pages stay separate even if their plugin ID matches a shared ID. Row IDs are unique per plugin and page. Dispose the registration to remove a row early.
- Share signals between widgets and Settings. For persistence, use the protected `Config` property (`ReadAsync`, `WriteAsync`, `RemoveAsync`). Keys are scoped to your plugin and shared across displays. Include a display identifier in the key for separate preferences.
- Buttons inherit their accessible names from rendered text. Give icon buttons a name with `.Label("Reset counter")`. Windows UI Automation exposes visible text and buttons.
- Settings follows Windows contrast themes for page navigation, text, buttons, tinted icons and progress bars. Custom canvas drawing and embedded images keep their own colors.
- **↑/↓** changes pages, **Page Up/Down** scrolls, **Tab/Shift+Tab** cycles visible buttons including Close, **Enter/Space** activates and **Esc** closes.

### Threads and communication

Initialize, render and change signals on the owning screen thread. Ordinary `await` captures its synchronization context. Pass `Stopping` to asynchronous operations and check cancellation before applying results. Use `RunAsync(compute, apply)` for background work or `PostAsync` to return from an external callback.

Use the screen-local bus to exchange data across plugin assemblies:

```csharp
var changed = new BusContract("demo.counter.changed.v1", ("count", BusField.Integer));
Bus.Subscribe(changed, data => count.Value = data.GetProperty("count").GetInt32());
Bus.Publish(changed, changed.Message(("count", 1)));
```

Both sides declare the same ID and shape. For nested objects, arrays, optional fields or arbitrary JSON values, declare a [`BusShape`](docs/PluginDevelopment.md#bus-persistent-settings-and-asynchronous-work). `Publish` delivers synchronously to active subscribers. `Set` and `Get` share current state. `Handle` registers a single request handler; `Send` validates the request and response and returns `null` if no handler is available.

See [HelloWorld](examples/HelloWorld/HelloWorld.cs) for a standalone bar, menus, a palette and a query processor. Query confidence is evaluated separately from processing; keep scoring inexpensive.

## Keyboard and accessibility

Use **Show taskbar** in Windows UI Automation to reveal a collapsed bar, or focus a visible button directly. Once focused, use **Tab/Shift+Tab** or arrow keys to move, **Home/End** to jump, **Enter/Space** to activate, **Shift+F10** or the **Menu** key to open a button's context menu, and **Esc** to return to the previous window. Windows handles navigation inside native popup menus.

Use `.Label("Task view")` for icon-only buttons. Attach `.ContextMenu(() => ...)` to a button for both right-click and keyboard access. Taskbars expose visible controls to Windows UI Automation and use Windows contrast colors for standard controls.

In the command palette, type in the search field, move through results with **↑/↓** or **Page Up/Down**, and press **Enter** to run a result or **Esc** to close. The search field uses the native Windows edit control.

## Recovery and testing

Explorer replacement is opt-in. Call `ReplaceExplorerAsync` once after a replacement bar is visible. The guard covers all displays. Dispose the session to restore Explorer. **Ctrl+Alt+Shift+F10** requests emergency restoration while the guard is active.

```powershell
dotnet test tests/Core.Tests -c Release
$env:WTF_SOAK_SECONDS = '180'
dotnet test tests/Core.Tests -c Release --filter FullyQualifiedName~SustainedSoftwareRendering --logger 'console;verbosity=detailed'
Remove-Item Env:WTF_SOAK_SECONDS
$env:WTF_RELOAD_CYCLES = '1000'
dotnet test tests/Core.Tests -c Release --filter FullyQualifiedName~CachedSnapshots
Remove-Item Env:WTF_RELOAD_CYCLES
```

The opt-in test paces offscreen software rendering at 60 fps, changes text once per second and reports CPU, allocations, private memory and handles. Resource thresholds produce warnings.

**Isolated accessibility test:** `dotnet run --project tests/LiveDesktop -c Release -- --check-accessibility` uses hidden windows. It checks taskbar keyboard navigation, command palette results, UI Automation focus and invocation, and Settings name and page-change events with simulated light and dark contrast palettes. It leaves Narrator and Windows settings unchanged.

**Live desktop tests:** stop the host first. Run these only in an interactive session where opening Settings on each display is acceptable.

- `dotnet run --project tests/LiveDesktop -c Release -- --check-focus` simulates a zero-distance mouse move before requesting focus through UI Automation, selects a native menu command and checks that Esc restores the previous window. It also opens a temporary command palette and checks search focus and the visible results tree.
- `dotnet run --project tests/LiveDesktop -c Release -- --check-ui` checks native window placement, per-monitor DPI, UI Automation labels, bounds, focus, invocation, mouse input, keyboard navigation and scrolling. It uses the current display scales and leaves Explorer visible. For mixed DPI, use different Windows scaling settings on two displays.
- `dotnet run --project tests/LiveDesktop -c Release -- --verify-live` also temporarily hides Explorer and checks restoration after orderly and abrupt process exits.
- `--check-narrator` runs the focus check with pauses on “First” and “Second” so you can listen with Narrator already running. `--watch-shell` temporarily hides Explorer and waits up to 35 seconds for you to restart Windows Explorer from Task Manager. Restarting Explorer can close folder windows.
- `.\tests\LiveDesktop\Counter.ps1` registers the counter, invokes Increment through Windows UI Automation and verifies removal after `disable`. Build `examples/Counter` and publish `TaskbarHost` in Release first. Run with the host stopped. The check can focus a hidden bar.
- `.\tests\LiveDesktop\RuntimeProbe.ps1` checks Explorer recovery and saved preferences across a forced runtime restart. See the [test profile requirements](docs/PrivilegeSeparation.md#live-recovery-check) before running it.
