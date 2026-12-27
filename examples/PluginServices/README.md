# Plugin Services

[PluginServices.cs](PluginServices.cs) saves a separate count for each display.
It also answers requests for the current count through the plugin bus. The
example includes both ends of the conversation, so you only need one DLL.

## Build and run

From the repository root in PowerShell, with the .NET 10 SDK:

```powershell
dotnet build examples/PluginServices -c Release
dotnet publish TaskbarHost -c Release
$hostExe = (Resolve-Path .\TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe).Path
$plugin = (Resolve-Path .\examples\PluginServices\bin\Release\net10.0\PluginServices.dll).Path
& $hostExe register $plugin
```

Wait for **Ready** on the top bar, then click **+1** a few times. Once you
see **Saved**, click **Read via bus**. The reply should match the displayed
count. Disable and re-enable the plugin to check that it loads the saved value.

`Config.PerMonitor.Signal("count", 0, ...)` restores the count for this display
and saves each edit in order. The status callback reports when the initial
read finishes and when the latest edit has been saved. The sample ignores
clicks until the read succeeds so the first click adds to the saved value.

Disable the plugin with:

```powershell
& $hostExe disable sample.services
```

To request the count from another plugin on the same display, copy the
`ReadCount` and `CountReply` contracts and the `Bus.Send` call from
[PluginServices.cs](PluginServices.cs). See the [plugin API](../../docs/Plugins.md)
for how the bus checks messages.
