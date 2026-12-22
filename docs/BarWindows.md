# Bar rendering internals

`BarWindow`, `ScreenThread`, `Engine`, and `Widget` are framework implementation
types, not plugin APIs. Plugins should create bars and items through `Desktop`
handles (`Desktop.Bar`, `bar.Region`, and `region.Widget`/`region.Icon`); see
[Plugins.md](Plugins.md). The host examples and rendering behavior below document
the framework's own window layer and are not copy/paste plugin entry points.

Use one `ScreenThread` per monitor and one `BarWindow` per bar. Supply any physical
desktop point on that monitor, including negative coordinates. The window reads the
monitor's full bounds and DPI and updates the engine's logical screen dimensions.
Thickness is in logical pixels. Visible bars stack inward on each edge of the
monitor's Windows work area, after any space reserved by Explorer or other
appbars. Fixed bars come first, then auto-hiding bars. Within each group lower
`Order` values are closest to the edge; equal values follow creation order.
The host can pass `order: registration.Order, autoHide: registration.AutoHide`.

```csharp
using WindowsTaskbarFramework.Drawing;
using WindowsTaskbarFramework;
using WindowsTaskbarFramework.Hosting;
using WindowsTaskbarFramework.Rendering;
using static WindowsTaskbarFramework.UI;

var engine = Engine.Instance;
engine.SetScreen("primary", 1, 1); // initial root; BarWindow supplies the actual size
await using var screen = engine.StartScreenThread("primary");
var (window, widget) = await screen.InvokeAsync(() =>
{
    var window = new BarWindow(screen, 0, 0, Edge.Top, 32);
    window.Failed += error => Console.Error.WriteLine(error);
    var count = new Signal<int>(0);
    var widget = new Widget(_ => Button(Text(() => $"Clicks: {count.Value}"),
        () => count.Value++).Size(Fill), window.MeasureText);
    window.Add(widget, bar => bar.Child(new Rect(0, 0, 120, 32)));
    window.Show();
    return (window, widget);
});

// Keep the host alive here. Run subsequent updates on screen.InvokeAsync.
await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
await screen.InvokeAsync(() =>
{
    window.Dispose();
    widget.Dispose();
});
```

`Add` takes an allocation function, evaluated in paint order. Return `null` to
omit an item. Call `Invalidate()` after changing external layout or visibility
state. Widget invalidations and monitor role changes schedule a frame automatically.
`Hide()` releases the whole surface. `Remove()` detaches a widget; its owner
disposes it. Screen shutdown unloads plugins and then destroys remaining windows.
`Resize(edge, thickness)`, changes to `Order`, showing, hiding and disposing a
bar automatically reflow the affected stacks. Display/DPI and work-area notifications
trigger a new layout, and device loss triggers one retry. Check `Failed` or
`LastError` if presentation fails.

## Keeping Windows components

Creating bars and loading menu providers leave Explorer and the Windows key
alone. To add a second bottom bar, use `new BarWindow(screen, x, y, Edge.Bottom, 32)`
and call `Show()`. Windows auto-hide may leave no reserved space when the
native bar is hidden.

`AutoHide` defaults to `null`, following the Windows taskbar auto-hide preference.
Set it to `false` for a fixed bar or `true` for an overlay. Assign `null` to
resume following Windows. `EffectiveAutoHide` reports the resolved behavior.
While the Explorer guard is active, bars inherit the preference from before suppression.

When Explorer auto-hides, its taskbar and the bars on the same monitor and edge
form a stack. Explorer's window movement reveals the overlays and moves the stack
inward by the visible portion of the native taskbar. Fixed bars keep their original
desktop reservation during the slide. Hovering any framework bar, including a
fixed bar, keeps the entire stack on that monitor edge open and in place.
Explorer may retract independently, leaving a temporary gap where its taskbar
was. Moving between framework bars keeps the stack pinned. Leaving the stack
resumes following Explorer. The host listens for window events;
it does not poll Explorer while idle.

Fixed bars share one [appbar reservation](https://learn.microsoft.com/windows/win32/shell/application-desktop-toolbars)
per monitor edge, sized to their combined thickness. Maximized windows use the
remaining space. Hiding or removing the last fixed bar releases that reservation.

Use `autoHide: true` or set `window.AutoHide` on the worker to overlay applications
without reserving space. Moving the pointer onto the shared one-physical-pixel
strip just inside the fixed bars reveals the whole auto-hiding group. Leaving
the group slides each bar toward the edge, clipped to its window. DirectComposition
animates the last frame. Auto-hide keeps a full-size surface per bar ready for
the next reveal and defers widget redraws while collapsed. The strip stays visible
to the Explorer guard. Explicit `Hide()` removes the bar and releases the surface.

Choose the action independently for each button: `window.ShowNativeStartMenu`
requests Windows Start at its system placement, while `() => window.ShowStartMenu(start)`
opens the plugin menu. Either can be used with or without Explorer suppression.

## Replacing Explorer's taskbar

Show the replacement first. On the host, after the `InvokeAsync` that calls
`Show()`, wait for the queued draw to finish. Acquire **one** session for the
whole desktop, even with multiple screen workers:

```csharp
await screen.InvokeAsync(() =>
{
    if (window.LastError is { } error) throw error;
});
await using (var shell = await ExplorerTaskbar.HideAsync(window, stoppingToken))
{
    await Task.WhenAny(shell.Exited, Task.Delay(Timeout.Infinite, stoppingToken));
}
// Dispose the window and widgets on their worker here.
```

`TaskbarGuard.exe` temporarily enables auto-hide if needed, hides Explorer's
primary and secondary taskbars, and listens for window show events to hide them
again. The startup handshake checks visibility. Explorer stays running.
**Ctrl+Alt+Shift+F10** ends suppression. The guard also restores the windows it
hid and the auto-hide bit it changed on session disposal, host exit or loss of
the replacement window. Keep the designated window visible. If the guard itself
is killed, restart Explorer and check the auto-hide preference in Settings.

The class names `Shell_TrayWnd` and `Shell_SecondaryTrayWnd` are undocumented.
An Explorer update or restart can interrupt suppression or briefly expose a bar.
Test this in a separate desktop session before relying on it. Run the guard
with `--inspect` for a read-only count and auto-hide status.

## Start button

On the worker, attach a launcher to a widget. The popup follows the widget's
last rendered position and the bar's current inner edge on all four sides.

```csharp
Widget start = null!;
start = new Widget(_ => Button(Text("Start"), () => window.ShowStartMenu(start, nativeFallback: true)).Size(Fill),
    window.MeasureText);
window.Add(start, bar => bar.Child(new Rect(0, 0, 72, bar.Bounds.Height)));
```

The taskbar uses Windows Start when no plugin supplies a presenter or entries.
`IItem.ShowStartMenu()` enables this fallback automatically for `start`.
Any plugin can add its own section in `Initialize()`:

```csharp
StartMenu(() => [new LauncherEntry("Settings", OpenSettings)], order: -10);
StartMenu(() => [new LauncherEntry("Build", BuildProject)], id: "tools");
StartMenu(() => ShellLinks.Programs()
    .Select(link => new LauncherEntry(link.Name, () => link.Launch())).ToArray());
```

The default ID is `start`. Use `window.ShowStartMenu(start, "tools")` for the
second menu. Providers run on the screen thread at open, lowest order first.
Keep the returned `IStartMenu` to change order, hide or dispose that section.
Unloading a plugin removes its sections. The native popup runs a
modal menu loop until dismissed. Windows still handles the Windows key, search
and its own Start menu.

### Standalone menus

`StartMenu` adds entries. `StandaloneMenu` lets a plugin decide how
to display a named menu when an item calls `item.ShowMenu("tools")`:

```csharp
StandaloneMenu("tools", host =>
{
    var tools = host.Entries;
    host.ShowPalette(query => tools
        .Where(e => e.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
        .Select(e => new PaletteEntry(e.Label, "Tool", e.Launch))
        .ToArray());
});
```

`host.Entries` snapshots extensions for this ID on first access. A provider can
also call `host.ShowMenu(entries)` for a native popup, open its own UI, or
delegate to another ID via `host.ShowStartMenu()`. Avoid recursive requests.
The first visible standalone provider by ascending order, then registration time,
handles the request. The shared host logs opening errors and tries the next
provider. With none available the framework displays the contributed entries.
`item.ShowStartMenu()` falls back to Windows Start if `start` is empty.

The default taskbar opens `actions` explicitly. Its provider uses `int.MaxValue`
so plugins can take over at normal priority. Contribute with
`StartMenu(() => [new LauncherEntry("Build", BuildProject)], "actions")`.
Start extensions stay in `start`. Palettes center on the requesting monitor,
accept mouse and keyboard input, and close on Escape, focus loss, removal of
the invoking item, or hiding or unloading the provider. Custom windows remain
the provider's responsibility.

[TranslucentTB's worker](https://github.com/TranslucentTB/TranslucentTB/blob/release/TranslucentTB/taskbar/taskbarattributeworker.cpp)
listens for `TaskbarCreated` and window show/hide events. Its
[XAML service](https://github.com/TranslucentTB/TranslucentTB/blob/release/ExplorerTAP/taskbarappearanceservice.cpp)
changes the background and border. Transparency leaves buttons, hit testing and
the shell's work area intact.

Its Start visibility listener updates appearance. Positioning Windows' own Start
panel depends on the shell version and internal layout. The launcher above owns
its placement independently.
