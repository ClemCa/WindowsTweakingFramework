# How the host tracks the Windows desktop

When you connect a display, the framework starts a thread for it and loads a fresh instance of each enabled display plugin. Unplugging the display unloads those instances. The other displays and [desktop plugins](PrivilegeSeparation.md#desktop-plugins) keep running.

Two parts of the runtime handle that work. [`WindowsHost`](../core/Windows/WindowsHost.cs) listens for changes to the desktop. Each `ScreenThread` owns the windows, plugin instances and input for one display. Plugins read the current state through [`Desktop`](Plugins.md).

## From a Windows event to a plugin callback

The desktop thread listens for display changes, power notifications and window events. It groups pending changes before updating the screen threads, so a `Desktop.Changed` handler can see several changes at once. Read the current state in the handler instead of counting events.

`Desktop.Monitor.IsMain` identifies the primary display, `Desktop.Monitor.IsActive` the one containing the foreground window and `Desktop.Monitor.IsPerceived` the one under the pointer. A launcher that follows the pointer can use `IsPerceived` even when the foreground window stays on another display.

`Desktop.Applications` covers the whole desktop. To list windows on just the current display, filter by `Desktop.Monitor.Id` as the [built-in taskbar](../core/Default/Taskbar/Plugin.cs) does:

```csharp
var localWindows = Desktop.Applications.Where(window => window.MonitorId == Desktop.Monitor.Id).ToArray();
```

The list excludes hidden, cloaked and untitled windows, the host’s own windows and most tool and owned windows. `ApplicationWindow.Activate()` asks Windows to restore a window and bring it to the foreground. Windows can deny the request.

## Placement and scaling

Windows reports display bounds in physical pixels. The framework divides the width and height by the display scale before laying out a bar. A bar 40 logical pixels thick occupies 50 physical pixels at 125% scale.

The host places bars behind a fullscreen foreground window on its display. A maximized window with a resizable frame still counts as a desktop window even if its client area fills the display. On resume, the host checks the connected displays again and refreshes the shell state on surviving screens.

Display IDs come from Windows and can change after reconnection. A preference keyed by `Desktop.Monitor.Id` may therefore fall back to its default after a display moves to another port.

## Startup and shutdown

`WindowsHost.StartAsync` acquires a mutex for the Windows session and sets up the desktop message loop. It waits for the initialization callback on every connected display. The [catalog](../TaskbarHost/Catalog.cs) uses `PluginRuntime.AttachAsync` to attach each screen. The same callback runs for new displays. An exception there fails startup or faults `Completion` if the host is already running.

Framework code that needs a screen’s current state should use `screen.InvokeAsync`. `WindowsHost.Screens` gives a snapshot of the workers at the time of the read.

`Stop()`, cancellation of the startup token and asynchronous disposal all request shutdown. The host stops the screen threads, clears monitor roles and releases the mutex. Await `Completion` or disposal from outside the screen threads, since shutdown waits for them to exit.

For the processes that supervise the runtime and restore Explorer, see [Privilege separation](PrivilegeSeparation.md). The [desktop checks](Testing.md#on-the-desktop) exercise placement, focus and recovery.
