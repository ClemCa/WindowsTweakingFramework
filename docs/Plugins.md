# Plugin runtime and API reference

For a working example, [build the C# Greeting plugin](PluginDevelopment.md) or try the [Go and TypeScript counters](Bindings.md).
For installation and launcher commands, see [Using TaskbarHost](UsingTaskbarHost.md).

This guide covers display plugins. For direct Windows interaction requiring
standard-user permissions, see [desktop plugins](PrivilegeSeparation.md#desktop-plugins).

## C# module and metadata

The host reads the ID from exactly one public `[Plugin]` class before creating
instances. The type must be concrete and have a public parameterless
constructor. IDs must be unique; `core.*` is reserved. Optional attribute
metadata includes `Name`, `Author`, `Description`, `Version`, and `Website`.
`ApiVersion` selects the [framework API](Compatibility.md) the plugin requires. It defaults to 1.

The host creates one plugin instance per display. Use `Initialize` for work
that needs `Desktop`, `Config` or other plugin services. They become available
after the constructor returns. Override `Dispose` to release resources you
acquired yourself, such as timers and subscriptions to external events.

Private dependencies should be deployed beside the module. The host shares its
core assembly and resolves other dependencies in the module's load context.
`PluginDirectory` identifies the module directory (or the application base
directory when none is recorded).

## Start apps

```csharp
var apps = await ShellLinks.StartAsync(Stopping);
var pins = apps.Pinned;                  // Start layout order
var recent = apps.Recent.Take(3);        // newest first
var popular = apps.Popular.Take(5);      // most launches first
```

`ShellLinks` lives in `WindowsTweakingFramework.Windows`. Recent and popular rank
Start pins with known activity. Call `link.Launch()` to open one. The Windows
shell opens the original item and handles errors, including missing targets.
Success means Windows accepted the request; opening a folder or activating an
existing window may not start a new process. Windows
UserAssist data is optional and incomplete. Only records for the shortcut itself
count. Executable and app-ID totals can include other links, so pins identified
by app ID use only direct framework launches. The framework remembers successful
launches of known pins locally in `settings-start-history.json`, keeping a count
and last launch time per path. It takes the higher count when Windows reports
the same launch. `ShellLinks.Programs()` lists Start shortcuts plus packaged apps
discovered during the Start refresh. `ShellLinks.TaskbarPins()` reads Explorer’s
separate taskbar shortcuts.

`apps.Usage` pairs each link with its launch count and last launch time (Windows
file time). Zero means unknown. A link can have a `Description` and `Installed`
date; packaged apps report the installation date of the current package.
`link.OpenFileLocation()` and `link.ShowProperties()` ask TaskbarHost to inspect
a known app. If a shortcut has no accessible executable, Windows shows the
shortcut itself.

## Registration and screen state

`Plugins.Registered` lists the plugins available on this display.
`Plugins.Loaded` lists the ones running here. Both return snapshots.
Use `Plugins.Find(id)` or `Plugins.Get(id)` to inspect metadata and
`Plugins.IsLoaded(id)` to check whether the instance is running.
`Plugins.Load` and `Plugins.Unload` affect only this display. Use the host
commands to change which plugins start on all displays.

Use instance fields for state that belongs to one display. `Shared` holds
one value per type across all instances of the same registration.
`Shared.Read<T>(initial)` returns the current value or the supplied default.
Pass immutable values to `Shared.Update<T>(initial, update)` and keep side
effects out of `update`: competing writes can cause it to run more than once.

## Desktop lookup

| Interface | Create | Require | Optional lookup |
|---|---|---|---|
| `IDesktop` | `Bar(id, edge, thickness)` | `GetBar(id)` | `FindBar(id)` |
| `IBar` | `Region(id, size)` | `GetRegion(id)` | `FindRegion(id)` |
| `IRegion` | `Widget(id, build)` / `Icon(id, build)` | `GetItem(id)` | `FindItem(id)` |

IDs must be unique within a parent. If the target is missing, the `Get` methods throw
`InvalidOperationException` and the `Find` methods return `null`. Both check once.

`Widget(id, initialize)` calls the initializer once. Use `Component(...)`
inside the widget to rebuild part of the [layout](Drawing.md) when its
dependencies change.

Use `OnDemand` for a visual that takes time to load:

```csharp
return OnDemand(async token => Text(await ReadStatusAsync(token)), Text("Loading…"));
```

The callback runs once when the node enters layout. The placeholder stays
visible until the callback returns a `UiNode`. Removing the node cancels the
token and discards late results. The callback starts on the screen thread;
use asynchronous I/O or `Task.Run` for expensive work. Keep the node instance
to reuse its result across renders. A callback without a token also works.

## Attaching to another plugin’s bar

`Desktop.WhenAvailable` works whichever plugin loads first. This example
uses `Taskbar` from `WindowsTweakingFramework.BuiltIn`:

```csharp
var clicks = Signal(0);
var subscription = Desktop.WhenAvailable(Taskbar.Bar, Taskbar.Tray, tray =>
    tray.Icon(Id, _ => Button(Text("+"), () => clicks.Value++).Label("Increment")));
```

The callback runs as soon as the region is registered, even if it’s hidden.
If the taskbar disappears and comes back, the callback runs again. Keeping
`clicks` outside the callback preserves the count across those changes.

Each subscription owns the items and property overrides it adds. If two
callbacks change the same property, removing the most recent override exposes
the previous value. Call `subscription.Dispose()` to undo your changes and
stop listening. Removing the target ends the current attachment; unloading
your plugin also ends the subscription. The host attributes callback failures
to the plugin that registered the callback.

Read `Desktop.Monitor`, `Desktop.Applications`, `Desktop.ForegroundWindow` and `Desktop.TaskbarReplaced` for the current desktop state. Subscribe to `Desktop.Changed` to refresh derived state. The subscription ends with its attachment or plugin.

## Clocks and recurring work

The examples here use C#. See [reactive settings and time](Bindings.md#reactive-settings-and-time) for Go and TypeScript.

```csharp
var now = Clock(seconds: 1);
StartMenu(Text(() => now.Value.ToString("T")).Padding(10));

Clock.Every(minutes: 5, async token =>
{
    weather.Value = await FetchWeather(token);
});
```

`Clock()` is a read-only signal of local time. It refreshes on minute boundaries
by default. Pass `seconds:`, `minutes:`, `hours:` or a `TimeSpan` to change the interval.
`Clock.Every` starts immediately on the screen thread, waits for completion,
then waits one interval before running again. For seconds or hours, put the callback
first: `Clock.Every(RefreshAsync, seconds: 30)`. `Clock.Every(RefreshAsync)` uses
one minute and emits compiler warning `WTF001`. Both clocks and recurring work
stop when their attachment ends or the plugin unloads. Dispose the registration
returned by `Every` to cancel earlier. Pass the token through to any pending work.

## Async and cancellation

Change signals and UI on the display’s screen thread. A normal `await` in
a screen callback resumes there. Pass `Stopping` to asynchronous operations
and check cancellation before applying a result. For example, inside an
async method:

```csharp
var apps = await ShellLinks.StartAsync(Stopping);
Stopping.ThrowIfCancellationRequested();
pinCount.Value = apps.Pinned.Count;
```

Use `PostAsync(Action)` to return from a callback on another thread.
`RunAsync(compute, apply)` runs `compute` on a worker and posts the result
back to the screen. If the work only matters while a widget exists, use
`widget.RunAsync` and `widget.Stopping`. Removing the widget cancels that
work even if the plugin stays loaded.

## Contributions

Use `ContributionType<T>(id)` to invite other plugins on this display to
supply implementations of `T`. Providers call `Contribute<T>(id, implementation)`
and can load first. Both sides need the same CLR type. Two private copies of
a contract assembly can produce distinct types, even with identical source.
For plugins that only need to exchange data, use the [bus](#plugin-bus).

Call `Get()` on the reader to take a snapshot in registration order. Then call
`entry.TryInvoke(feature => ...)` on the screen thread. If the provider has
unloaded, the call returns `false`. The host attributes exceptions in your
`TryInvoke` callback to your plugin. Providers can dispose their registration
to withdraw it before unload.

## Themes

Screen plugins can publish any number of themes. `Themes.Add` prefixes the local ID
with the plugin ID. For example, a plugin named `example` can publish `example/ocean`:

```csharp
var ocean = Themes.Add("ocean", "Ocean", new Theme { Accent = new(56, 189, 248) });
ocean.Update(t => t with { Accent = new(20, 180, 210) });
```

Only the returned handle can update or withdraw that contribution. Dispose it to
withdraw early; unloading the plugin also removes it. Omitted colors use `Theme.Default`.

```csharp
var selected = Signal("example/ocean");
var theme = Themes.Get(() => selected.Value);
var label = UI.Text("Status").Color(() => theme.Foreground);
selected.Value = "core.taskbar/current";
```

Keep the `Theme` and read its properties inside reactive getters or drawing callbacks.
Each color updates independently. `Themes.Get("core.taskbar/current")` follows the
taskbar selection on this display. `core.taskbar/default` provides the built-in colors.
Plugins choose their own selection and persistence; `Themes.Available.Value` lists
IDs, names and owners for a picker. Missing themes fall back to default colors and
reconnect when available.

Passing a live theme to `Themes.Add` forwards changes. A `with` expression makes an
independent snapshot; updating a forwarder with a snapshot ends forwarding. Cycles
resolve to default colors. `theme.Palette()` creates a palette snapshot for opening a menu.

## Query API

The framework asks each processor how well it matches the search text.
Only the highest scoring matches get to build a result. For example, this
processor contributes to the built-in taskbar’s query group and shows the
local time when you type `time`:

```csharp
QueryProcessor("acme.time", text =>
{
    if (!text.Equals("time", StringComparison.OrdinalIgnoreCase)) return null;
    return new(1, () => new("Local time", area =>
        area.Text(DateTime.Now.ToString("T"), 24, Colors.White)));
}).ContributeTo(Taskbar.Queries);
```

Return `null` to skip a query or a plan with confidence above zero and up to one
to compete for a result. Ties follow group order, then registration order.
Keep scoring cheap: it runs on the screen thread for every search.

Parse once in the outer callback. `return new(confidence, Calculate);` can
capture that input in a local `QueryResult Calculate()` function. For an
asynchronous calculation use `new(confidence, async token => ...)`. The
session cancels the token when the query changes.

To run a search, create a session with `Query(Taskbar.Queries, maxResults: 2)`
and call `session.Search(text)` on the screen thread. Read `session.Results`
or subscribe to `session.Changed` for results that arrive asynchronously.
Repeating the same search reuses its results. Changing the text or providers,
calling `Reset()` or disposing the session cancels pending work.

Pass `queries: session` to `ShowPalette` to display previews. `QueryResult`
can supply an action for Enter or click, and `QueryInput` can handle right-drag
and scroll events. Both types live in `WindowsTweakingFramework.Queries`.
See [HelloWorld.cs](../examples/HelloWorld/HelloWorld.cs) for a result with an action.

## Global shortcuts and overlays

Display plugins can register a global shortcut and draw a temporary click-through
layer without desktop approval. In `Initialize`, for example:

```csharp
Hotkey(Key.K, () => ShowOverlay((draw, x, y) =>
    draw.Text("Ready", 28, WindowsTweakingFramework.Drawing.Colors.White),
    TimeSpan.FromSeconds(2)), Modifiers.Ctrl | Modifiers.Shift);
```

Only the primary display instance registers the shortcut. Its handle exposes
`IsRegistered`; dispose it to release the shortcut early. Windows can suppress
low-integrity shortcuts when another application has focus. Use `bar.Hotkey`
for a shortcut that only applies during bar hover or focus.

`ShowOverlay` draws on the calling instance’s display. The origin `(x, y)` is
in physical desktop pixels. Calling it again replaces that instance’s layer.
Use `HideOverlay()` to dismiss it early. Calling `ShowOverlay` directly in
`Initialize` draws once on each display.

## Settings pages

`Settings.Widget(id, content, height: 56, order: 0)` adds a row to your
plugin’s own page. Pass a UI node or a `layout => ...` builder. Heights are
in logical pixels and smaller orders appear first. Row IDs must be unique
within your plugin on that page. Dispose the returned registration to remove
a row before unload.

To share a page, give it an ID. Only the plugin naming the page needs to
supply a title:

```csharp
// In the app plugin:
Settings.Page("acme", "Acme").Widget("account",
    Text(() => $"Account: {account.Value}"));

// In the companion plugin:
Settings.Page("acme").Widget("sync", Button(Text("Sync now"), Sync));
```

The title from the plugin whose ID matches the page ID takes precedence.
Otherwise Settings uses another active contributor’s title, then the ID itself.
Your own page stays separate even if its ID matches a shared page.

## Saving preferences

```csharp
var compact = Config.PerMonitor.Signal("compact", false);
Settings.Widget("height", Button(Text(() => compact.Value ? "Compact" : "Standard"),
    () => compact.Value = !compact.Value));
```

The signal starts with the fallback and restores the saved value asynchronously.
Assigning `Value` before restore completes wins, even if you assign the fallback.
Each signal queues its writes in order. An optional third argument receives
the latest error, or `null` on success. Pending work is cancelled at plugin unload.
`Config.Signal` shares the storage key across displays. Each instance reads it
once; changes are local until another instance reloads. `Config.PerMonitor.Signal`
stores the value under `key/{Desktop.Monitor.Id}`.

For explicit storage operations, `Config.ReadAsync(key, fallback)`, `WriteAsync(key, value)` and
`RemoveAsync(key)` accept an optional cancellation token. The framework
stores JSON values under your plugin ID. Keys never become file paths.

## Plugin bus

Plugins on the same display can exchange JSON without referencing one
another’s assemblies. Both sides declare the same contract ID and shape.
The bus validates messages and replies on the screen thread.

- `Publish` calls managed subscribers synchronously and queues callbacks for
  Go and TypeScript subscribers. `Subscribe` returns a disposable registration.
- `Set` stores a value that `Get` can read later. `Get` returns `null`
  when no active provider has set a value.
- `Handle` registers one handler per request ID. Use `await Bus.SendAsync(request, reply, data)`
  for handlers in any language. C# `Send` requires a managed handler. Both return
  `null` if there's no handler or the host catches an error from it.

```csharp
var changed = new BusContract("acme.count.v1", ("count", BusField.Integer));
Bus.Subscribe(changed, data => count.Value = data.GetProperty("count").GetInt32());
Bus.Publish(changed, changed.Message(("count", 1)));
```

Use `BusShape` for nested data. Here each item needs a `label`, `detail` can
contain any JSON value, and the sender can omit `note` or set it to `null`:

```csharp
var updated = new BusContract("acme.results.updated.v1", BusShape.Object(
    ("items", BusShape.Array(BusShape.Object(
        ("label", BusShape.String),
        ("detail", BusShape.Any.Optional())))),
    ("note", BusShape.String.Nullable().Optional())));

var payload = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(
    """{"items":[{"label":"Active","detail":{"visible":true}}]}""");
Bus.Publish(updated, payload);
```

`BusShape.Object` rejects unknown or duplicate properties. Field order
doesn’t matter. Choose a new contract ID if you change the shape.

`MessageFrom(value)` serializes and validates a complete JSON value. For
types defined in a reloadable DLL, use `MessageFrom(value, typeInfo)` with
source-generated `JsonTypeInfo<T>` or pass a `JsonElement` directly. Shared
reflection caches can keep plugin types alive after unload.

## Reloading a plugin

The `debug` command watches the main DLL. Rebuild it after changing a
dependency. Once the build finishes writing the DLL, the host loads it into
a new assembly load context and creates fresh plugin instances. If initialization
fails, the host tries to restore the working registration. Check
[the runtime log](PrivilegeSeparation.md#where-files-go) for errors.

The host reads managed assemblies from streams, so `Assembly.Location` is
empty. Use `PluginDirectory` to find files beside the DLL. In debug mode the
host also loads adjacent PDBs. Native libraries can stay locked until you stop
the host. Debug sessions end when the runtime stops. To install a release,
disable the debug session and [register the signed file](UsingTaskbarHost.md#install-and-update-plugins).
Embed assets in that file; the installer does not copy adjacent files.
