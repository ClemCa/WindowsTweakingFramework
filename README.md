# Windows Tweaking Framework (WTF)

Customize the Windows desktop with plugins in C#, Go or TypeScript. Build a taskbar, add a widget to an existing bar, or register commands in the command palette. You can run a bar alongside the Windows taskbar or opt into replacing it across all displays.

**Display plugins** run once per display at low integrity. **Desktop plugins** run once for the whole desktop and require your approval for direct interaction with Windows using your account’s permissions. Both can register shortcuts and draw overlays.

Use the [WTF CLI](cli/README.md) to create and build plugins, sign releases locally and verify a downloaded file before running it.

Open [Marketplace](docs/UsingTaskbarHost.md#install-and-update-plugins) from the tray, Quick Actions or Manage Plugins to find and install plugins. TaskbarHost checks [signed releases](docs/PluginSigning.md) against a trusted marketplace root and asks before accepting a changed author or plugin key. The [Go service](marketplace/README.md) uses ClemSSO and Turso.

## Run Hello World

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows. Open a **non-elevated PowerShell** session in the repository root.

```powershell
dotnet publish TaskbarHost -c Release
dotnet build examples/HelloWorld -c Release
$hostExe = (Resolve-Path TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe).Path
$sample = (Resolve-Path examples\HelloWorld\bin\Release\net10.0\HelloWorld.dll).Path
& $hostExe debug $sample
```

1. Move the pointer to the top edge of a display. Click **Say hello** on the bar, then choose **Say hello** in the command palette. The count on that display increases.
2. On the primary display, open the **Windows Tweaking Framework** tray menu. Choose **Settings → Hello World → Reset** to reset that display’s count.
3. Edit the greeting in [HelloWorld.cs](examples/HelloWorld/HelloWorld.cs) and run `dotnet build examples/HelloWorld -c Release` again. The host watches the DLL and reloads the plugin.

To disable the sample and stop the host:

```powershell
& $hostExe disable sample.hello | Out-Null
& $hostExe stop
```

Choose **Settings → General → Start with Windows** to install a per-user copy of the host. Signed plugins are already stored per user. Debug sessions end when the runtime stops. See [Using TaskbarHost](docs/UsingTaskbarHost.md#start-with-windows).

**Only load plugins you trust.** Plugins normally run at low integrity and can read user data and interfere with one another. Approving a [desktop plugin](docs/PrivilegeSeparation.md#desktop-plugins) gives that build your normal Windows account permissions.

## Build a plugin

For a display plugin, start with [C#](docs/PluginDevelopment.md) or [Go and TypeScript](docs/Bindings.md). For desktop access, see the [C# desktop example](docs/PrivilegeSeparation.md#desktop-plugins) or [Go and TypeScript packaging instructions](docs/Bindings.md#desktop-plugins). Framework 1.0.2 and both SDKs use [API 1](docs/Compatibility.md).

| Example | What to look for |
| --- | --- |
| [Counter](examples/Counter/README.md) | A button and a live count on each display |
| [Hello World](examples/HelloWorld/README.md) | A standalone bar, a Settings row and a button that attaches to the built-in taskbar |
| [Plugin Services](examples/PluginServices/README.md) | Saving a count between launches and reading it through the plugin bus |

## Guides

| Guide | Topics |
| --- | --- |
| [Using TaskbarHost](docs/UsingTaskbarHost.md) | Commands, plugin management, keyboard controls and troubleshooting |
| [Plugin API](docs/Plugins.md) | Lifecycle, ownership and communication |
| [Executable plugins](docs/ExecutablePlugins.md) | Shipping a C# desktop plugin as a single EXE or registering an independent process |
| [Bar windows](docs/BarWindows.md) | Placing bars and working with Windows taskbars |
| [Drawing](docs/Drawing.md) | Layout, rendering and input |
| [Windows host](docs/WindowsHost.md) | Displays, screen threads and Explorer integration |
| [Privilege separation](docs/PrivilegeSeparation.md) | Processes, permissions and storage |
| [Testing](docs/Testing.md) | Automated tests, performance measurements and live desktop checks |
