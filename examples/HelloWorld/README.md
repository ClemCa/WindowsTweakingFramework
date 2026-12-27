# Hello World

In [HelloWorld.cs](HelloWorld.cs), the same `Greet` function handles a palette
entry, a named menu command, a query action and a taskbar button. It increments the count
on the display where you invoked it.

## Build and run

From the repository root in PowerShell, with the .NET 10 SDK:

```powershell
dotnet build examples/HelloWorld -c Release
dotnet publish TaskbarHost -c Release
$hostExe = (Resolve-Path .\TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe).Path
$plugin = (Resolve-Path .\examples\HelloWorld\bin\Release\net10.0\HelloWorld.dll).Path
& $hostExe register $plugin
```

Click **Say hello** on the top bar to open the palette. Choose **Say hello**
to increment the count or **Reset** to clear it.

Open **Manage Plugins** from the framework tray menu and enable **Taskbar**.
The **Hi** button appears in the new bar. Disable **Taskbar** and the greeting
at the top keeps working. `Desktop.WhenAvailable` handles the button each
time the built-in tray appears.

Disable the plugin with:

```powershell
& $hostExe disable sample.hello
```

For automatic reloads while you edit the sample, follow the [quick start](../../README.md#run-hello-world).
