# Counter

[Counter.cs](Counter.cs) uses one signal for both the bar and the Settings page.
Each display has its own count, which starts at zero whenever the plugin loads.

## Build and run

From the repository root in PowerShell, with the .NET 10 SDK:

```powershell
dotnet build examples/Counter -c Release
dotnet publish TaskbarHost -c Release
$hostExe = (Resolve-Path .\TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe).Path
$plugin = (Resolve-Path .\examples\Counter\bin\Release\net10.0\Counter.dll).Path
& $hostExe register $plugin
```

On the primary display, click **Increment** on the top bar. Open **Settings →
Counter** from the framework tray menu. The page should show **Count: 1**.
Click **Increment** there and watch the bar update.

Disable the plugin with:

```powershell
& $hostExe disable org.windowstweakingframework.examples.counter
```

See [Using TaskbarHost](../../docs/UsingTaskbarHost.md) for launcher commands.
