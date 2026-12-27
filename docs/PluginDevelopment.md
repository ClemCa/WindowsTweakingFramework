# Build your first plugin

The Greeting plugin puts a line of text at the top of each display. You’ll
build it, load it into TaskbarHost and add a button that changes the text.
Use the .NET 10 SDK on Windows and open a non-elevated PowerShell session
in the repository root.

## The entry point

Open [`Greeting.cs`](../examples/PluginServices/Greeting/Greeting.cs):

```csharp
using WindowsTweakingFramework;
using static WindowsTweakingFramework.UI;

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

The host creates a `GreetingPlugin` for each display and calls `Initialize`.
Each instance gets its own `message`. The lambda in `Text(() => message.Value)`
lets the widget read the current greeting whenever the signal changes.

If you’re starting your own project, copy the reference to
`WindowsTweakingFramework.Core` from [Greeting.csproj](../examples/PluginServices/Greeting/Greeting.csproj)
and adjust the relative path. Target `net10.0`. Give your plugin a unique ID
and keep it stable across builds. The host uses it to find your preferences.
The `core.` prefix belongs to the built-in plugins.

## Build and run

```powershell
dotnet build examples/PluginServices/Greeting -c Release
dotnet publish TaskbarHost -c Release
$hostExe = (Resolve-Path .\TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe).Path
$plugin = (Resolve-Path .\examples\PluginServices\Greeting\bin\Release\net10.0\Greeting.dll).Path
& $hostExe debug $plugin
```

Look for **Hello from my plugin** at the top of each display. If Windows
hides the taskbar automatically, move the pointer to the top edge.
`debug` asks the host to reload the DLL when you rebuild it.

## Change the greeting

Add this line of code after `region.Widget("greeting", ...)` in `Initialize`:

```csharp
region.Widget("change", Button(Text("Greet me"),
    () => message.Value = $"Hello from {Desktop.Monitor.Id}").Padding(8));
```

Run `dotnet build examples/PluginServices/Greeting -c Release` again.
Click **Greet me** on one display. The greeting on that display includes
its Windows display ID. If you have a second display, its text stays the same.

To disable the plugin:

```powershell
& $hostExe disable com.example.greeting
```

To put the button on an existing bar, see [Attaching to another plugin’s bar](Plugins.md#attaching-to-another-plugins-bar).
If the bar didn’t appear, see [Troubleshooting](UsingTaskbarHost.md#troubleshooting).
