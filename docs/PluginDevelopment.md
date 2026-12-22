# Plugin development

This guide covers the public C# boundary for writing a plugin DLL. For host commands,
reload behavior, and runtime lifetime details, see [Plugins](Plugins.md). The runnable
samples are [HelloWorld](../examples/HelloWorld/README.md) and
[Plugin Services](../examples/PluginServices/README.md).

## Create a plugin

Target .NET 10 and reference `WindowsTaskbarFramework.Core`. A plugin is a public,
concrete `Plugin` subclass with a public parameterless constructor and exactly one
`[Plugin]` ID. IDs should be unique, use a reverse-domain-style prefix, and must not
use the reserved `core.` prefix.

```csharp
using WindowsTaskbarFramework;
using static WindowsTaskbarFramework.UI;

[Plugin("com.example.greeting", Name = "Greeting", Version = "1.0")]
public sealed class GreetingPlugin : Plugin
{
    public override void Initialize()
    {
        var message = Signal("Hello from my plugin");
        var region = Desktop.Bar(Id, Edge.Top, 36).Region("main", Fill);
        region.Widget("greeting", Text(() => message.Value).Padding(8));
    }
}
```

The same code is compiled by the separate
[`Greeting` sample project](../examples/PluginServices/Greeting/Greeting.csproj).

`PluginAttribute` is metadata, not the plugin instance. The host reads it before
constructing the class. The framework supplies `Metadata`, `Id`, `Desktop` and
`Plugins` before calling `Initialize`. `Desktop` and `Plugins` are protected and
available to subclasses; use them from `Initialize` onward, not in constructors.
`Initialize` is called once per screen. Keep resources that need cleanup on the
instance and release them in `Dispose`.

Build a class library and pass its DLL path to `TaskbarHost.exe register`.
Alternatively, a launcher executable can call `PluginLauncher.RegisterAsync`.
See [Plugins](Plugins.md#one-project-for-both-launcher-and-module) for host
deployment and debugging.

## Public API shape

The supported extension surface is the `Plugin` base class and public contracts
such as `IDesktop`, `IBar`, `IRegion`, `IWidget`, `IPluginManager`, drawing/UI
types, contributions, and query APIs. Implementations and runtime machinery are
host-owned: do not cast service interfaces to implementation types or depend on
internal classes, reflection-discovered fields, or undocumented construction.

Use the declaration methods (`Bar`, `Region`, `Widget`, `Icon`) when creating
resources, `Get…` when absence is an error, and `Find…` when absence is expected.
IDs are unique under each parent. A registration created through your desktop
handles belongs to your plugin and is removed when it unloads.

Use `WhenAvailable` when another plugin owns the target. For example, with
`using WindowsTaskbarFramework.BuiltIn;`, add this to `Initialize`:

```csharp
var count = Signal(0);
Desktop.WhenAvailable(Taskbar.Bar, Taskbar.Tray, tray =>
    tray.Icon(Id, _ => Button(Text("+"), () => count.Value++)
        .Label("Increment counter")));
Settings.Widget("counter", Row(
    Text(() => $"Count: {count.Value}").Width(Fill),
    Button(Text("Reset"), () => count.Value = 0).Width(96).Height(36)
).Size(Fill));
```

The Settings row remains available while the taskbar is disabled. A hidden,
registered tray still accepts the icon. Removing the tray detaches the icon;
recreating it runs the callback again. Keep durable state outside the callback.
Give icon buttons a descriptive `Label` and use `ContextMenu` for actions that
should also be reachable with Shift+F10 or the Menu key.

`PluginMetadata` is an immutable snapshot. `Plugins.Registered` and `Plugins.Loaded`
return snapshots; `Find`/`Get` inspect registrations, while `IsLoaded` reports
current screen-local instances. `Load` and `Unload` affect only the current screen.

## Threading and lifecycle

Plugin initialization and UI callbacks run on a screen thread. Do not block that
thread on I/O or wait synchronously for launcher operations. Use `PostAsync` to
marshal work back to the screen thread, and `RunAsync` for widget work that should
compute off-thread and apply on-screen. Honor cancellation tokens and dispose
external subscriptions in `Dispose`.

The host runs plugins in a shared Windows low-integrity process. It exposes
the full plugin API but does not isolate plugins from one another; it is not secure
against other plugins. Exceptions are logged and managed callback failures are
handled by the host, but native crashes, hung callbacks, and process-wide failures
can affect the worker. For assembly reload,
dependency loading, and recovery behavior, see [Plugins](Plugins.md#debug-builds-and-recovery).

## Bus, persistent settings, and asynchronous work

The [Plugin Services sample](../examples/PluginServices/README.md) is a complete,
buildable project. It demonstrates a screen-local `BusContract` for publish/subscribe
and request/reply, plus the protected `Config` property for JSON persistence. Config keys
are shared across screens; this sample derives a separate key from each monitor ID.
It ignores edits until the initial read succeeds, serializes and coalesces saves per
instance, and never writes an old completion back into the current counter. Display
IDs can change, and pending work can be canceled on unload. Applications needing
stronger coordination across instances or processes must provide it separately.
Bus participants must agree on each contract ID and its JSON shape. The framework
compares shapes structurally, so independently declared contracts can interoperate
without sharing CLR types. Object property order does not matter. The flat
`BusField` syntax remains available for objects of required strings, Int64 integers,
finite numbers, and booleans. Use `BusShape` for nested objects, arrays, or other
JSON roots:

```csharp
var updated = new BusContract("demo.results.updated.v1", BusShape.Object(
    ("items", BusShape.Array(BusShape.Object(
        ("label", BusShape.String),
        ("detail", BusShape.Any.Optional())))),
    ("note", BusShape.String.Nullable().Optional())));

Bus.Publish(updated, updated.MessageFrom(new
{
    items = new[] { new { label = "Active", detail = new { visible = true } } }
}));
```

Declared objects reject unknown and duplicate properties. Use `Optional()` to
allow a property to be absent, `Nullable()` to allow explicit JSON `null`, and
`BusShape.Any` to allow any JSON value at that position, including `null` and
mixed arrays. `MessageFrom` serializes and validates a complete value, and
`Message(("key", value), ...)` builds a JSON object. You can also pass a
`JsonElement` directly to `Publish`, `Set`, or `Send`. Recipients receive JSON data;
functions and other values unsupported by `System.Text.Json` cannot be sent.
The framework validates messages, state, requests, and replies against their
contracts and keeps JSON snapshots independent of the sender.

For collectible plugins, pass source-generated `JsonTypeInfo<T>` as the second
argument to `MessageFrom`, or supply JSON directly, to avoid the runtime's shared
reflection serializer cache for plugin types.

`Config.ReadAsync`, `WriteAsync` and `RemoveAsync` accept cancellation tokens.
`Config` is a protected `PluginConfig` property available to plugin subclasses. It
stores all keys for a plugin in one fixed JSON file, shared across displays; keys
are data, never paths. The API performs asynchronous file I/O and can be used inside
`RunAsync`'s compute callback;
`RunAsync` applies the result on the owning screen. Bus callbacks also run on the
screen thread, so keep them brief. Registrations created during `Initialize` are
cleaned up automatically on unload; dispose a returned registration to withdraw it
earlier.

## Further examples

- [Hello World](../examples/HelloWorld/README.md): reactive UI, bar and tray
  contributions, Start menu entries, and a query processor.
- [Plugin Services](../examples/PluginServices/README.md): bus contracts,
  persistent settings, and asynchronous work.
- [Drawing](Drawing.md): drawing primitives and custom render callbacks.
- [Bar windows](BarWindows.md): bar layout and window integration.
- [Privilege separation](PrivilegeSeparation.md): runtime architecture and testing.
