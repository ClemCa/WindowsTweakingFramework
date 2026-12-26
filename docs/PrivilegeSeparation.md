# Plugin privileges

Only install plugins you trust. Windows restricts where a plugin can write, but it can still read much of your data, use the network, call native code and start other programs.

The low-integrity runtime loads C# plugins and the built-ins. It starts a child process for each Go or TypeScript plugin on each display. These children inherit the runtime’s low integrity. A plugin can change another plugin’s settings, block a display’s UI thread or crash the runtime. There are no per-plugin CPU or memory limits. Keep secrets out of plugin configuration.

## What runs under your account

Start [TaskbarHost](UsingTaskbarHost.md) from a regular Windows desktop session. The launcher and supervisor require medium integrity and reject elevated tokens, active administrator membership and UIAccess.

The [supervisor](../TaskbarHost/RuntimeProcess.cs) creates a restricted token with low integrity and the Windows no-write-up policy. It starts the runtime suspended, checks its token and job membership, then lets it run. The runtime checks its own token before loading any plugin DLLs. If a check fails, startup stops.

Windows normally prevents the runtime from writing to higher-integrity objects. It can also block attempts to control another application’s windows. Two operations that need the supervisor go through dedicated named pipes:

- [Shell requests](../TaskbarHost/ShellChannel.cs) read the auto-hide preference, reserve space for fixed bars and can keep a revealed Explorer taskbar open while the pointer or keyboard focus is on a bottom bar.
- [Guard requests](../TaskbarHost/GuardChannel.cs) start `TaskbarGuard.exe` when a plugin asks to replace Explorer’s taskbars.

Each launch uses new pipe names. The channels check process identity and accept a fixed set of requests. A plugin cannot use these channels to run an arbitrary command or write a file as the supervisor.

## Explorer compatibility

At startup and on `TaskbarCreated`, the [supervisor](../TaskbarHost/ExplorerIntegration.cs) verifies the shell process and checks the CodeView identifiers in `Taskbar.dll` and `Taskbar.View.dll`. Both identifiers must match a supported pair before the supervisor can hold a tray open. If Explorer is still starting or its process changes, a later hover or focus request can trigger another check. Bar placement follows Explorer’s window bounds on all builds.

On a verified build, the supervisor can attach the [tray hook](../TaskbarHost/Native/ExplorerTrayHook.c) to the Windows taskbar’s message queue for the duration of a hold. The request names only a visible, hovered or focused window owned by the runtime. The supervisor derives the monitor from that window and identifies Explorer’s tray on the same display. The hook skips that tray’s auto-hide timer while the supervisor owns a live hold. The auto-hide preference stays unchanged.

The supervisor shares holds per monitor and releases them on display changes, Explorer restart or shell channel shutdown. If the supervisor exits unexpectedly, the hook stops holding the tray when Windows destroys the supervisor’s hold window. Unrecognized builds use normal Explorer auto-hide.

## What happens after a failure

If a plugin callback fails, the runtime logs the error and tries to restart that plugin. Five failures for the same plugin within 60 seconds disable it. The runtime stops the plugin before saving that change. If the settings write fails, the plugin stays disabled for this session, but may start again on the next launch.

**Manage Plugins** shows **Starting** during initialization and **Enabled** once the plugin has initialized on every attached display. If a startup file is missing or a load fails, choose **Retry** after fixing the problem, or **Disable** to stop startup attempts.

If the whole runtime exits with an error, the supervisor starts a new one and reloads the saved catalog. After five such exits within 60 seconds, the supervisor stops retrying. Check `host.log` and start the host manually once you’ve corrected the problem.

Windows ends the runtime when the last handle to its job closes. The runtime owns a separate job for each Go or TypeScript plugin process, so Windows ends those processes even if the runtime crashes. Programs launched by plugins can stay open. The [Explorer guard](BarWindows.md#replacing-explorers-taskbar) runs independently so it can restore the Windows taskbars if the runtime exits.

## Where files go

The runtime writes to `WindowsTaskbarFramework` in the Windows `LocalAppDataLow` folder, usually `%USERPROFILE%\AppData\LocalLow\WindowsTaskbarFramework`.

| File | Contents |
| --- | --- |
| `settings-core.plugins.json` | Plugin paths, watch settings and which plugins start enabled |
| `settings-plugin-config.json` | Preferences grouped by plugin ID |
| `host.log` | Runtime errors and plugin diagnostics |

The launcher and supervisor write their own `host.log` under `%LOCALAPPDATA%\WindowsTaskbarFramework`. If a settings file is missing from `LocalAppDataLow`, the runtime also looks for it in this directory. Writes always go to `LocalAppDataLow`.

The [runtime recovery test](Testing.md#runtime-recovery) checks that preferences survive a forced restart.
