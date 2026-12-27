# Bars and menus

To put a bar at the top of each display, add this to your plugin’s `Initialize` method. The examples use `using static WindowsTweakingFramework.UI;`.

```csharp
var bar = Desktop.Bar(Id, Edge.Top, 36);
bar.AutoHide = false;
var region = bar.Region("main", Fill);
region.Widget("display", Text(Desktop.Monitor.Id).Padding(8));
```

The bar reserves 36 logical pixels at the top of the display. Its one region takes the full width. Add more regions with `Fill` to divide the available space equally, or use `Flex(2)` for a region that takes twice the share of a `Fill` region. On a left or right edge, regions divide the height.

## Placement and visibility

`bar.AutoHide` controls what happens when you maximize an application:

| Value | Behavior |
| --- | --- |
| `false` | Windows reserves space for the bar. Maximized windows stop at its edge. |
| `true` | The bar slides over application windows when revealed. |
| `null` (default) | The bar follows the Windows taskbar’s auto-hide preference. |

On each edge, fixed bars come first, followed by bars that hide automatically. Within each group, lower `Order` values sit closer to the edge. Ties follow creation order. Move the pointer to the strip just inside the fixed bars to reveal the whole auto-hide group.

Change `Edge` or `Thickness` to move or resize a bar. Set `Visible = false` to hide it while keeping its regions and widgets registered. For example, `bar.VisibleWhen = monitor => monitor.IsMain` limits the bar to the primary display. `Remove()` removes the bar and everything in it, including items contributed by other plugins.

See [Drawing and layout](Drawing.md) for sizing widgets and [the plugin API](Plugins.md) for attaching to another plugin’s bar.

## Menus

`Menu` adds commands to a named menu. The button below opens a menu called `tools`. `BuildProject` is the action you want to run.

```csharp
Menu("tools", () => [new MenuEntry("Build", "Tool", BuildProject)]);
region.Widget("tools", item =>
    Button(Text("Tools"), () => item.ShowMenu("tools")));
```

Several plugins can contribute to the same menu. When it opens, the framework asks each provider for entries in ascending `order`. Dispose the returned `IMenu` to withdraw a section early.

### Windows Start

```csharp
var now = Clock(seconds: 1);
StartMenu(Text(() => now.Value.ToString("T")).Padding(10));
StartMenu(Text("Work").Padding(8), StartAnchor.ScreenTopRight);
```

`StartMenu` takes a UI node and an optional preferred anchor. The host measures
content when Windows Start opens and again when a signal changes. `Above`
is the default; `Below`, `Left` and `Right` also follow Start. `Screen…`
anchors refer to the current display’s work area.

The host places panels in registration order. It avoids native Start, visible
framework bars and earlier panels. If the preferred position is occupied, the
host finds the nearest space that fits, constrains oversized content, and hides
a panel if no space remains. Panels are display-only and leave focus with
Windows. They disappear when Start closes. Dispose a registration to remove it early.

See [Start clock](../core/Default/StartClockPlugin.cs), disabled by default. A replacement Start button can request Windows Start with `item.ShowNativeStartMenu()`. No button or taskbar plugin is required for the drawing.

### Show a menu as a searchable palette

The presenter overload of `Menu` lets a plugin decide how a named menu opens. This example filters the **Tools** entries as you type:

```csharp
Menu("tools", host =>
{
    var entries = host.Items;
    host.ShowPalette(query => entries
        .Where(e => e.Label.Contains(query, StringComparison.OrdinalIgnoreCase))
        .ToArray());
});
```

The first visible presenter by `Order` handles the request. Ties follow registration order. `host.Items` returns the menu’s `MenuEntry` objects. A presenter can call `host.ShowMenu(entries)` for a popup or `host.ShowMenu(id)` for another named menu.

## Replacing Explorer’s taskbar

Ask the user before replacing the Windows taskbar. **One replacement session covers every display.** Once your bar is visible, call `await bar.ReplaceExplorerAsync(Stopping)` from just one plugin instance, for example the one on the primary display. Keep the returned session for as long as you want the replacement to last.

`TaskbarGuard.exe` hides Explorer’s taskbar windows and watches for new ones if Explorer restarts. Explorer itself keeps running. The guard can temporarily enable auto-hide to free the work area.

Call `await session.DisposeAsync()` to restore the taskbars. Removing the bar or unloading the plugin also releases the session. If the runtime exits, the guard restores the auto-hide setting it changed and shows the windows it hid after checking their process IDs.

**Ctrl+Alt+Shift+F10** requests emergency restoration while the guard is active. The guard relies on undocumented Explorer window classes, so Windows updates can affect detection. See [Testing](Testing.md#on-the-desktop) to check recovery on your system.
