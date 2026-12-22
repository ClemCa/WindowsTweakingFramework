# Plugin Services

From the repository root in PowerShell, with .NET 10:

```powershell
dotnet build examples/PluginServices
dotnet publish TaskbarHost -c Release
$hostExe = ".\TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe"
& $hostExe register (Resolve-Path .\examples\PluginServices\bin\Debug\net10.0\PluginServices.dll).Path
```

The top bar stores a per-monitor counter through the plugin's protected `Config` property
(`PluginConfig`), loads and saves it asynchronously,
publishes updates on the screen-local plugin bus, and exposes a request/reply bus
handler. Another plugin can interoperate by declaring matching `BusContract` IDs
and field types. The sample logs its own status subscription to demonstrate delivery.
Changes are ignored until the initial load succeeds; saves are serialized and
intermediate values coalesced. Failed loads and saves are displayed. A later click
retries a failed save. Pending writes may be canceled when the plugin unloads.
Settings follow the host-reported monitor ID, which can change with display configuration.

The separate `Greeting` project compiles the introductory example in
[Plugin development](../../docs/PluginDevelopment.md):

```powershell
dotnet build examples/PluginServices/Greeting
```

Remove it with `& $hostExe disable sample.services`.
