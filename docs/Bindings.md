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
& $hostExe register (Resolve-Path frameworks/go/example/counter.taskbar.json).Path
```

For TypeScript, put Node.js on the host’s `PATH` before starting it. The example uses npm and runs the compiled JavaScript:

```powershell
npm.cmd --prefix frameworks/ts ci
npm.cmd --prefix frameworks/ts run build
& $hostExe register (Resolve-Path frameworks/ts/counter.taskbar.json).Path
```

In **Manage Plugins**, enable **Taskbar** if it’s off. Both counters use `WhenAvailable` so they can load before the taskbar exists.

Windows locks a running executable. Run `& $hostExe disable sample.go | Out-Null` before rebuilding the Go example. For TypeScript, use `sample.ts` to disable the example. Register the manifest again after rebuilding. In `debug` mode the host watches the manifest, so save it after changing the entry file.

## Write a plugin

Start with either counter. Give the plugin a unique ID and put a file ending in `.taskbar.json` beside your project:

```json
{
  "id": "sample.clock",
  "name": "Clock",
  "apiVersion": 1,
  "entry": "clock.exe"
}
```

`entry` is relative to the manifest. Use an `.exe` for Go or a `.js`, `.mjs` or `.cjs` file for Node. Match `apiVersion` to the [SDK](Compatibility.md). You can also set `author`, `description`, `version` and `website`.

The Go example imports the local module. For a separate module, point a `replace` directive for `windows-taskbar-framework/frameworks/go` at your checkout’s `frameworks/go` directory and run `go mod tidy`. For a separate TypeScript project, build the SDK first, install the local `frameworks/ts` directory with npm and import from `windows-taskbar-framework`.

## Calling the core

`tb.Run` and `run` receive a plugin instance for one display. The host starts a separate process for each instance. Keep standard output and standard input free for the host. Write diagnostics to standard error.

The C# core owns the widgets, layout, drawing, settings, bus and plugin lifecycle. The generated [Go](../frameworks/go/api.go) and [TypeScript](../frameworks/ts/src/api.ts) methods refer to those objects by handle. Keep handles within their originating instance. A pixel canvas is valid only during its paint callback.

- Properties become methods: `bar.Order()` and `bar.SetOrder(2)` in Go, `bar.order()` and `bar.setOrder(2)` in TypeScript. Overload names describe the argument that differs, as in `Text` and `TextDynamic`.
- Events return a subscription. Dispose it to stop listening early.
- Signals, configuration, shared data and bus messages use JSON values. Go decodes numbers in `any` as `float64`. Use strings for integers that need more than 53 bits of precision. Each registration has one shared JSON snapshot; put related values in an object.
- Contributions use a function that takes and returns JSON. A C# participant declares `Func<JsonElement, JsonElement>` for that contribution. For named messages with validated shapes, use the [plugin bus](Plugins.md).

The host queues initialization, events, query processing and rendering in order for each child. The display keeps processing input and paints while the child works. SDK calls inside a callback can still return a value directly. A successful load starts initialization; registrations become visible as the child makes them. Dynamic UI bindings initially use placeholders and invalidate when their values or drawing commands arrive.

Only query confidence (including `QueryMatch` selection) requires an immediate reply. Keep scoring local and short: the host allows 50 ms including nested calls. If a provider is busy, the search waits asynchronously for it before ranking. A regular exchange has a five-second timeout, including initialization and the handshake. A timeout or a backlog exceeding 256 callbacks unloads that child on its display.

In C#, use `await bus.SendAsync(request, reply, data)` for requests that may reach an external plugin, and `await PluginBus.InvokeAsync(handler, data)` for JSON contributions. Synchronous `Send` and direct delegate invocation only support managed handlers.

Use `RunAsync` in Go or `runAsync` in TypeScript for background work. The compute function returns JSON; the apply function runs back on the owning display. The widget form discards results when the widget goes away. In TypeScript, use asynchronous I/O or a worker for expensive work: a CPU-bound function still blocks Node’s event loop.

Go methods for host tasks take a completion callback. TypeScript methods return a promise. From a separate goroutine or after awaiting unrelated work, use `tb.Post` or `post` to schedule a function before touching framework objects. If you need the result, `tb.PostAsync` returns an error channel and `postAsync` returns a promise for the function’s return value. Never block a screen callback waiting for a posted function.

## Asynchronous queries

The palette asks for a confidence score immediately. It can keep accepting input while the selected processors look up results. Pass the context or abort signal to your lookup so it can stop when the query changes.

```go
p.QueryProcessorAsync("places", score, func(ctx context.Context, text string) (tb.QueryBuilder, error) {
    title, err := lookup(ctx, text)
    if err != nil {
        return nil, err
    }
    return tb.QueryText(title), nil
})
```

```ts
plugin.queryProcessorAsync('places', score, async (text, signal) => {
  const title = await lookup(text, signal);
  return title;
});
```

For a custom preview, return a function that creates a `QueryResult`. The framework calls it on the display where the search started. If you supply your own match function, use `tb.PluginMatchAsync` or `Plugin.matchAsync` to defer processing until the palette selects the match.

## Regenerating the bindings

Run these commands from the repository root after changing the public C# API:

```powershell
dotnet run --project frameworks/generate
gofmt -w frameworks/go/api.go
go -C frameworks/go test ./...
npm.cmd --prefix frameworks/ts run build
```

The [generator](../frameworks/generate/Program.cs) and host share the same [member list and type mappings](../TaskbarHost/Bindings/BindingApi.cs). Review the generated diff for changes to existing names and signatures. Keep both generated files in source control.

To exercise both languages, build both counters above, then run:

```powershell
go -C frameworks/go build -o testdata/probe.exe ./testdata
$env:WTF_BINDINGS = (Resolve-Path frameworks).Path
dotnet test tests/Core.Tests -c Release --filter FullyQualifiedName~BindingTests
```

These tests run actual plugin processes against a simulated display. They do not register plugins on your desktop.
