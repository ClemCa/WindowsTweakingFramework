# Go and TypeScript plugins

The [Go counter](../frameworks/go/example/main.go) and [TypeScript counter](../frameworks/ts/src/example.ts) add a button to the built-in taskbar. Click it to increment the count on that display. Open the plugin’s Settings page to reset it.

## Run a counter

From the repository root in a non-elevated PowerShell session, publish the host with the .NET 10 SDK:

```powershell
dotnet publish TaskbarHost -c Release
$hostExe = (Resolve-Path TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe).Path
```

For Go, use Go 1.26 or later:

```powershell
go -C frameworks/go build -o example/counter.exe ./example
& $hostExe debug (Resolve-Path frameworks/go/example/counter.exe).Path
```

For TypeScript, put Node.js on the host’s `PATH` before starting it. The example uses npm and runs the compiled JavaScript:

```powershell
npm.cmd --prefix frameworks/ts ci
npm.cmd --prefix frameworks/ts run build
& $hostExe debug (Resolve-Path frameworks/ts/dist/example.js).Path
```

In **Manage Plugins**, enable **Taskbar** if it’s off. Both counters use `WhenAvailable` so they can load before the taskbar exists.

Run `& $hostExe disable sample.go` before rebuilding a running Go executable, then run `debug` again. The TypeScript counter’s ID is `sample.ts`. Debug sessions watch the entry file and end when the runtime stops.

## Write a plugin

Pass a unique ID and your initialization function to the SDK:

```go
tb.Run(tb.Metadata{ID: "sample.clock", Name: "Clock"}, initialize)
```

```ts
run({ id: 'sample.clock', name: 'Clock' }, initialize);
```

Use `debug` for a Go `.exe` or a `.js`, `.mjs`, `.cjs` or `.ts` entry file. For distribution, [sign the Go EXE or a single bundled `.mjs`](../cli/README.md#sign-and-publish) and install it with `register` or Marketplace. The host runs the entry with `--taskbar-describe` to read the metadata and [SDK API version](Compatibility.md). The SDK exits before calling `initialize`, so keep startup work inside that callback. Optional fields include name, author, description, version and website.

Scripts use Node.js by default. An exact first line of `#!/usr/bin/env bun` selects Bun for registration and execution. Put the runtime on the host’s `PATH`. The [CLI](../cli/README.md) writes this line for `--runtime bun`. For `.ts` with Node.js, use Node.js 22.18+ and erasable types. Debug the `.ts` entry and keep its SDK and package files alongside it.

The Go example imports the local module. For a separate module, point a `replace` directive for `windows-tweaking-framework/frameworks/go` at your checkout’s `frameworks/go` directory and run `go mod tidy`. For a separate TypeScript project, build the SDK first, install the local `frameworks/ts` directory with npm and import from `windows-tweaking-framework`.

## Calling the core

The host starts one process per display. The initializer receives that display’s plugin instance. Reserve standard input and output for the host. Write diagnostics to standard error.

The C# core owns the widgets, layout, drawing, settings, bus and plugin lifecycle. The generated [Go](../frameworks/go/api.go) and [TypeScript](../frameworks/ts/src/api.ts) methods refer to those objects by handle. Keep handles within their originating instance. A pixel canvas is valid only during its paint callback.

- Properties become methods: `bar.Order()` and `bar.SetOrder(2)` in Go, `bar.order()` and `bar.setOrder(2)` in TypeScript. Overload names describe the argument that differs, as in `Text` and `TextDynamic`.
- Events return a subscription. Dispose it to stop listening early.
- C# init-only properties have copy methods. For example, `entry.WithConfidence(.8)` or `entry.withConfidence(.8)` returns a new menu entry. Keep the returned handle.
- Durations use milliseconds. Clock values are ISO timestamps, calendar dates use `YYYY-MM-DD`, and stream inputs take base64 strings. Go uses `*string` for nullable strings.
- Signals, configuration, shared data and bus messages use JSON values. Go decodes numbers in `any` as `float64`. Use strings for integers that need more than 53 bits of precision. Each registration has one shared JSON snapshot; put related values in an object.
- Contributions use a function that takes and returns JSON. A C# participant declares `Func<JsonElement, JsonElement>` for that contribution. For named messages with validated shapes, use the [plugin bus](Plugins.md).

The host queues initialization, events, query processing and rendering in order for each child. The display keeps processing input and paints while the child works. SDK calls inside a callback can still return a value directly. A successful load starts initialization; registrations become visible as the child makes them. Dynamic UI bindings initially use placeholders and invalidate when their values or drawing commands arrive.

Query preparation, menu entries, palette searches and palette previews require immediate replies. Keep these callbacks local and short: the display host allows 50 ms including nested calls. If a provider is busy, query ranking waits asynchronously. A busy menu provider can reuse its last result for the same search or return an empty list. A busy preview provider skips that preview. A regular exchange has a five-second timeout, including initialization and the handshake. A timeout or a backlog exceeding 256 callbacks unloads that child on its display.

In C#, use `await bus.SendAsync(request, reply, data)` for requests that may reach an external plugin, and `await PluginBus.InvokeAsync(handler, data)` for JSON contributions. Synchronous `Send` and direct delegate invocation only support managed handlers.

Use `RunAsync` in Go or `runAsync` in TypeScript for background work. The compute function returns JSON; the apply function runs back on the owning display. The widget form discards results when the widget goes away. In TypeScript, use asynchronous I/O or a worker for expensive work: a CPU-bound function still blocks Node’s event loop.

Go methods for host tasks take a completion callback. TypeScript methods return a promise. Cancellable operations take a Go context first or an optional TypeScript abort signal last, for example `tb.ShellLinksWaitForChangeAsync(ctx, done)` or `ShellLinks.waitForChangeAsync(signal)`. Use `bus.SendAsync` or `bus.sendAsync` to queue a request without waiting inside the current callback.

From a separate goroutine or after awaiting unrelated work, use `tb.Post` or `post` to schedule a function before touching framework objects. If you need the result, `tb.PostAsync` returns an error channel and `postAsync` returns a promise for the function’s return value. Never block a screen callback waiting for a posted function.

## Reactive settings and time

```go
compact := p.Config().PerMonitor().Signal("compact", false)
now := p.Clock()
label := tb.TextDynamic(func() string { return now.Value() })
```

```ts
const compact = plugin.config().perMonitor().signal('compact', false);
const now = plugin.clock(1000);
const label = UI.textDynamic(() => new Date(now.value()).toLocaleTimeString());
```

Set the signal value to save an edit. Omit `PerMonitor()` / `perMonitor()` to share the storage key across displays. Each instance restores the value once; an edit on one display does not update another running instance. `SignalWithStatus` / `signalWithStatus` reports a nullable error message on restore and save. Theme choices are reactive too: read `plugin.themes().available().value()` inside a binding.

The default clock ticks once a minute. For periodic work, `p.Every(5000, work)` or `plugin.every(5000, work)` starts immediately and waits five seconds after each completion. Dispose the returned subscription to cancel it. `Every`, `RunAsync` and on-demand loaders receive a context or abort signal. For lazy UI, return a builder so framework calls run on the display:

```go
tb.OnDemand(func(ctx context.Context) (tb.UiBuilder, error) {
    title, err := lookup(ctx)
    if err != nil { return nil, err }
    return func() *tb.UiNode { return tb.Text(title) }, nil
}, tb.Text("Loading…"))
```

```ts
UI.onDemand(async signal => {
  const title = await lookup(signal);
  return () => UI.text(title);
}, UI.text('Loading…'));
```

## Desktop plugins

Use `DesktopPlugin` for direct Windows interaction requiring standard-user permissions. [Global shortcuts and overlays](Plugins.md#global-shortcuts-and-overlays) also work on display plugins: Go exposes `HotkeyWithOptions` and `ShowOverlay`, and TypeScript exposes `hotkey` and `showOverlay`. Durations are in milliseconds. The [Go probe](../frameworks/go/testdata/desktop/main.go) and [Node probe](../frameworks/ts/desktop.mjs) show both entry points.

```go
tb.RunDesktop(func(p *tb.DesktopPlugin) {
    p.TrayIcon("Example", nil, func() []*tb.MenuEntry {
        return []*tb.MenuEntry{tb.NewMenuEntryAction("Exit", p.Disable)}
    })
})
```

```ts
import { runDesktop, MenuEntry } from './dist/index.js';

runDesktop(p => p.trayIcon('Example', null, () => [
  MenuEntry.createAction('Exit', () => p.disable())
]));
```

Build a standalone Go `.exe` or compile TypeScript to a single `.mjs` that imports `./dist/index.js`. For Node, build `frameworks/ts` first and put Node on `PATH`. The packager embeds the entry file and the compiled SDK modules for Node. Bundle any additional dependencies into the entry file.

```powershell
$entry = (Resolve-Path .\example.mjs).Path  # or .\example.exe
dotnet build frameworks/desktop/Desktop.csproj -c Release "-p:Entry=$entry" -p:PluginId=sample.desktop -p:PluginName=Example
if ($LASTEXITCODE) { throw 'Packaging failed' }
& $hostExe debug-desktop (Resolve-Path frameworks/desktop/bin/Release/net10.0/Desktop.dll).Path
```

This asks for [desktop approval](PrivilegeSeparation.md#desktop-plugins) for one run. `PluginVersion` defaults to `1.0`. Optionally pass `-p:TrayIcon=<absolute PNG path>` and use `tray.png` as the icon resource name. For installation, sign the complete package DLL. Desktop callbacks run synchronously on the desktop UI thread; keep them short and post results from background work.

## Asynchronous queries

The palette asks for a confidence score immediately. It can keep accepting input while the selected processors look up results. Pass the context or abort signal to your lookup so it can stop when the query changes.

```go
p.QueryProcessor("places", func(text string) *tb.QueryPlan {
    return tb.NewQueryPlanAsync(score(text), func(ctx context.Context) (tb.QueryBuilder, error) {
        title, err := lookup(ctx, text)
        if err != nil {
            return nil, err
        }
        return tb.QueryText(title), nil
    })
})
```

```ts
plugin.queryProcessor('places', text =>
  QueryPlan.createAsync(score(text), signal => lookup(text, signal)));
```

For a custom preview, return a function that creates a `QueryResult`. The framework calls it on the display where the search started. Return `nil` or `null` during preparation to skip a query.

## Regenerating the bindings

Run these commands from the repository root after changing the public C# API:

```powershell
dotnet run --project frameworks/generate
gofmt -w frameworks/go/api.go
go -C frameworks/go test ./...
npm.cmd --prefix frameworks/ts run build
```

The [generator](../frameworks/generate/Program.cs) and host share the same [member list and type mappings](../TaskbarHost/Bindings/BindingApi.cs). Unsupported member signatures fail generation. CLR-specific features such as serializer metadata, arbitrary generic object sharing and managed assembly launch helpers stay outside the wire API. Review the generated diff for changes to existing names and signatures. Keep both generated files in source control.

Follow the [automated test instructions](Testing.md#automated-tests) to build and exercise both languages against a simulated display. Add `--filter FullyQualifiedName~BindingTests` to the `dotnet test` command to run only the binding tests.
