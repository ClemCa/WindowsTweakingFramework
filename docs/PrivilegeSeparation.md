# Plugin privileges

Only install plugins you trust. Windows restricts where a plugin can write, but it can still read much of your data, use the network, call native code and start other programs.

The low-integrity runtime loads C# display plugins and the built-ins. It starts a child process for each Go or TypeScript display plugin on each display. These children inherit the runtime’s low integrity. A plugin can change another plugin’s settings, block a display’s UI thread or crash the runtime. There are no per-plugin CPU or memory limits. Keep secrets out of plugin configuration.

## What runs under your account

Start [TaskbarHost](UsingTaskbarHost.md) from a regular Windows desktop session. The launcher and supervisor require medium integrity and reject elevated tokens, active administrator membership and UIAccess.

The [supervisor](../TaskbarHost/RuntimeProcess.cs) creates a restricted token with low integrity and the Windows no-write-up policy. It starts the runtime suspended, checks its token and job membership, then lets it run. The runtime checks its own token before loading any plugin DLLs. If a check fails, startup stops.

Windows normally prevents the runtime from writing to higher-integrity objects. It can also block attempts to control another application’s windows. The supervisor handles these requests over dedicated pipes:

- [Shell requests](../TaskbarHost/ShellChannel.cs) read the auto-hide preference, reserve space for fixed bars and can keep a revealed Explorer taskbar open while the pointer or keyboard focus is on a bottom bar.
- [Guard requests](../TaskbarHost/GuardChannel.cs) start `TaskbarGuard.exe` when a plugin asks to replace Explorer’s taskbars.
- The supervisor registers tray icons, confirms sign-in changes and manages approved desktop processes.
- A Marketplace install request contains only a plugin ID and version. The supervisor downloads from its configured origin, checks [the signature and signer history](PluginSigning.md#installation-and-updates) and asks for confirmation. The runtime cannot supply a path, root, URL or consent decision.
- During [migration from 1.0.x](UsingTaskbarHost.md#install-and-update-plugins), the supervisor checks the old desktop grant and file hash before asking to keep a build. For a display plugin it records the reviewed path and hash; only the low-integrity runtime opens the file. **Switch** can change the update provider without running new code or granting trust to a signing key. A local approval is specific to the reviewed build.
- The runtime can request a core update check or change its schedule. Only the supervisor downloads releases from the fixed HTTPS origin, verifies the manifest against its pinned public key, asks for consent and installs the verified ZIP. The runtime cannot supply a URL, executable path or approval. A dedicated pipe tells the runtime when to shut down for a verified update.
- Start requests return pins, packaged apps and usage data. The supervisor matches requests against Start and taskbar entries and checks the shortcut file before passing it to Windows. Windows resolves the target, arguments, working directory and file association stored in the shortcut. Plugins cannot supply additional arguments, but can trigger a known shortcut without a click. Only keep shortcuts you trust in these locations. The supervisor can also reveal files in Explorer or open their Windows properties.

Each launch uses new pipe names. The channels check process identity and accept a fixed set of requests. A plugin cannot use these channels to run an arbitrary command or write a file as the supervisor.

## Desktop plugins

For a window manager that needs to control other windows, declare desktop access on the plugin class:

```csharp
[Plugin("example.windows", Name = "Example", Permissions = PluginPermissions.Desktop)]
public sealed class Example : DesktopPlugin
{
    private bool paused;
    public override void Initialize() =>
        TrayIcon("Example", null, () => [
            new(paused ? "Resume" : "Pause", () => paused = !paused),
            new("Exit", Disable)
        ]);
}
```

Use `TaskbarHost.exe debug-desktop Example.dll` for a one-time development run. For distribution, [sign the DLL or EXE](../cli/README.md#sign-and-publish) and run `TaskbarHost.exe register <signed-file>`. To [ship a single EXE](ExecutablePlugins.md), publish a bundle or implement the independent executable protocol. The host reads DLL metadata without loading the assembly. It asks independent executables to describe themselves at low integrity. Review the verified namespace, source and hash before choosing **Allow**. Desktop access grants full standard-user permissions, including file access and launching programs. Choose **Do not run** if unsure.

The supervisor checks the private copy against the approved SHA-256 before launching each desktop plugin. Bundle resources in that single file. Install updates explicitly; live reload is unavailable. **Disable** stops the process and keeps the approval for later use. Grants and signing keys’ fingerprints are stored under `%LOCALAPPDATA%\WindowsTweakingFramework\App\Installed`, outside the runtime’s writable settings folder. Standard-user software, including an approved desktop plugin, can modify files at that integrity level.

For [Go and TypeScript desktop plugins](Bindings.md#desktop-plugins), approval covers the package DLL, including its embedded entry file and any embedded SDK modules. `TaskbarDesktop` extracts them into the build directory and starts a job-managed child with the same standard-user permissions. Node itself comes from the machine’s installation. Ordinary display plugins continue to run at low integrity.

`TaskbarDesktop.exe` supplies an STA thread and a Windows Forms message loop. `DesktopPlugin.TrayIcon` takes a tooltip, embedded PNG resource name or null, a menu callback evaluated on each opening, and an optional left-click callback. Ordinary display plugins can also use `Plugin.TrayIcon` with an icon path at low integrity.

Both tray menus use the framework’s default menu styling and respect Windows contrast themes. Plugin menus show just the actions, with the tooltip as the accessible name. Return an empty list to skip opening the menu.

Display plugins can use [Hotkey and ShowOverlay](Plugins.md#global-shortcuts-and-overlays) at low integrity. Their global shortcuts register directly with Windows on the primary display thread and are subject to Windows integrity restrictions.

In a desktop plugin, `Keyboard.Hotkey(Key.K, ToggleSearch, Modifiers.Win | Modifiers.Ctrl)` registers a desktop shortcut. Check the returned handle's `IsRegistered` for conflicts and dispose it to release the shortcut early. `Keyboard.Listen` observes key transitions only in the plugin's focused windows. Both registrations belong to the plugin's UI thread.

On a bar, `bar.Hotkey(Key.A, () => widget.ShowMenu("actions"))` is active during hover or keyboard focus and pauses during a popup. The supervisor handles plain **A** because Windows can suppress low-integrity shortcuts while a desktop app has focus. It checks the runtime's window ownership and hover or focus before registration and delivery, and releases the key independently if the pointer leaves. Other bar shortcuts register directly in the runtime and can be subject to Windows integrity restrictions. `bar.Listen` only observes focused input.

### Styling a desktop palette

```csharp
var theme = PaletteTheme.Default.Unstyled()
    .Backdrop(new Color(0, 0, 0, 128))
    .SearchBox(.4f, .2f, Colors.Black, new("Arial"), 48, radius: .3f)
    .Results(Colors.Black, new("Arial", 700), 21, 30, gap: .1f)
    .TextColors(Colors.White, new(255, 221, 87), new Color(255, 255, 255, 70));
TogglePalette(search, theme);
```

Import `WindowsTweakingFramework.Drawing` for the drawing types. `Unstyled()` removes the window chrome, background, logo and selection decoration. It keeps plain black text, keyboard navigation, search and accessibility. Windows high contrast takes precedence. Box dimensions are fractions of the display; radius, logo size and gap are fractions of the box height. Fonts and row heights use logical pixels. `Logo(stream, size)` reads and closes the stream. `ShowOverlay(draw, duration)` draws a temporary click-through layer per display; call `HideOverlay()` to remove it early.

## Explorer compatibility

At startup and on `TaskbarCreated`, the [supervisor](../TaskbarHost/ExplorerIntegration.cs) verifies the shell process and checks the CodeView identifiers in `Taskbar.dll` and `Taskbar.View.dll`. Both identifiers must match a supported pair before the supervisor can hold a tray open. If Explorer is still starting or its process changes, a later hover or focus request can trigger another check. Bar placement follows Explorer’s window bounds on all builds.

On a verified build, the supervisor can attach the [tray hook](../TaskbarHost/Native/ExplorerTrayHook.c) to the Windows taskbar’s message queue for the duration of a hold. The request names only a visible, hovered or focused window owned by the runtime. The supervisor derives the monitor from that window and identifies Explorer’s tray on the same display. The hook skips that tray’s auto-hide timer while the supervisor owns a live hold. The auto-hide preference stays unchanged.

The supervisor shares holds per monitor and releases them on display changes, Explorer restart or shell channel shutdown. If the supervisor exits unexpectedly, the hook stops holding the tray when Windows destroys the supervisor’s hold window. Unrecognized builds use normal Explorer auto-hide.

## What happens after a failure

If a plugin callback fails, the runtime logs the error and tries to restart that plugin. Five failures for the same plugin within 60 seconds disable it. The runtime stops the plugin before saving that change. If the settings write fails, the plugin stays disabled for this session, but may start again on the next launch.

**Manage Plugins** shows **Starting** during initialization and **Enabled** once the plugin has initialized on every attached display. If a startup file is missing or a load fails, choose **Retry** after fixing the problem, or **Disable** to stop startup attempts.

If the whole runtime exits with an error, the supervisor starts a new one and reloads the saved catalog. After five such exits within 60 seconds, the supervisor stops retrying. Check `host.log` and start the host manually once you’ve corrected the problem.

Windows ends the runtime when the last handle to its job closes. The runtime owns a separate job for each Go or TypeScript display plugin process, so Windows ends those processes even if the runtime crashes. `TaskbarDesktop` owns the corresponding job for an SDK desktop package. Programs launched by plugins can stay open. The [Explorer guard](BarWindows.md#replacing-explorers-taskbar) runs independently so it can restore the Windows taskbars if the runtime exits.

## Where files go

The runtime writes to `WindowsTweakingFramework` in the Windows `LocalAppDataLow` folder, usually `%USERPROFILE%\AppData\LocalLow\WindowsTweakingFramework`.

| File | Contents |
| --- | --- |
| `settings-core.plugins.json` | Installed IDs and which plugins start enabled |
| `settings-plugin-config.json` | Preferences grouped by plugin ID |
| `host.log` | Runtime errors and plugin diagnostics |

The launcher and supervisor write their own `host.log` under `%LOCALAPPDATA%\WindowsTweakingFramework`. If a settings file is missing from `LocalAppDataLow`, the runtime also looks for it in this directory. Writes always go to `LocalAppDataLow`.

The [runtime recovery test](Testing.md#runtime-recovery) checks that preferences survive a forced restart.
