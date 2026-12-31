# Using TaskbarHost

Publish the host from the repository root in a non-elevated PowerShell session:

```powershell
dotnet publish TaskbarHost -c Release
$hostExe = (Resolve-Path TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe).Path
& $hostExe
```

The host runs in the background. On a fresh profile, look for **Windows Tweaking Framework** in the notification area on the primary display. The icon may be in the overflow menu. The built-in taskbar is off by default.

## Start with Windows

Open **Settings → General → Start with Windows** and confirm the change. If you’re running the portable version, the dialog shows where the framework will copy the host. Your portable files stay in place. Windows launches the installed copy at sign-in using your account’s `Run` key. The host lives under `%LOCALAPPDATA%\WindowsTweakingFramework\App\<build>`. Turning startup off leaves your copies and preferences in place.

## Install and update plugins

**Upgrading from 1.0.x:** Review each existing plugin once. **Keep plugin** approves that specific local build. Declining leaves it disabled; choose **Enable** in Manage Plugins to review it again. Desktop copies must match their previous Windows approval. After acceptance the host removes matching old copies from its managed `App\Plugins` folders. Display plugins stay at the reviewed path. For development, use `TaskbarHost.exe debug <file>` or `TaskbarHost.exe debug-desktop <file>`.

Marketplace uses `https://wtf-marketplace.clemcastuff.com` by default. Set `WTF_MARKETPLACE_URL` to use another origin.

To install plugins, obtain the public `root.pem` from your [marketplace operator](../marketplace/README.md) through a trusted channel. Check its fingerprint independently. Keep it outside plugin folders in a location that low-integrity processes cannot change. Set its absolute path before starting the host:

```powershell
$env:WTF_MARKETPLACE_ROOT = 'C:\Trusted\WTF\root.pem'
& $hostExe
```

For launches from Explorer or at sign-in, set the variables in your Windows user environment. When the host has no process-level root setting it checks the Windows user setting at installation time. The framework never obtains its trust root from a downloaded plugin.

Open **Marketplace** from the tray, Quick Actions or **Manage Plugins**. With the search box empty, installed plugins with a newer compatible version appear first. Search by name, ID, author or description for the usual alphabetical results. Each result shows the permission level, version and available action. Select **Install** or **Update** and review the verified identity in the host window. **Manage** opens an installed plugin. **Review** lets you compare an older or different build. Use **Next page** and **Previous page** to browse more results.

**Switch** selects Marketplace for future updates to a local installation. Check the author and both IDs before confirming. For the same version, an approved unsigned copy stays local and unsigned; a signed copy can be reused when its payload and signing keys match. Neither needs a download or restart. Replacements go through the normal signature and permission checks.

For a local [signed release](PluginSigning.md), run `& $hostExe register 'C:\Downloads\example.weather.exe'`. This works for a single `.dll`, `.exe` or bundled `.mjs`. A [C# bundle](ExecutablePlugins.md) also registers itself when run directly. For a downloaded EXE, use a trusted host’s `register` command to check the file before running any code in it. The CLI’s `wtf verify` also works without an installed host.

Every installation checks the certificate chain, author’s delegation to this plugin ID, signature and file digest. Marketplace installs always check for revocation online. Local registration works offline by default and cannot detect revocations. To require an online check for local files too, explicitly set `WTF_MARKETPLACE_URL` to the marketplace origin.

The host remembers both signing keys by plugin ID, even across renames, different download folders and disabled plugins. If a key changes, the warning shows the previous and new fingerprints for each changed key. Check these with the author before accepting. A downgrade or changed contents at the same version also requires confirmation. **Cancel** keeps the previous installation. [Desktop access](PrivilegeSeparation.md#desktop-plugins) requires separate approval for a new build.

The host stores verified builds and approvals under `%LOCALAPPDATA%\WindowsTweakingFramework\App\Installed`, even in portable mode. You can remove the original download. Keep dependencies and assets embedded in the signed file. Debug sessions use the original development files instead.

## Core updates

The host checks `https://wtf.clemcastuff.com` at startup and every 24 hours.
In **Settings → General**, you can see your version, check manually or turn
automatic checks off. When a newer version is available, review its release
notes and select **Update and restart** or **Remind me later**. Deferring
leaves the build unchanged until the next check.

The supervisor checks the signed manifest and download, then installs a fresh
per-user build alongside the previous one. It switches future launches and
any existing **Start with Windows** entry after the new runtime starts and
restores plugins. If startup fails, the previous host restarts. Updates leave
the original launch folder, registered plugins and preferences in place.
Development sessions started with `debug` need to be relaunched after a restart.

## Optional software rendering

The host normally uses the GPU. On some systems, Windows' software renderer (WARP) uses less private memory. It can cost more CPU during redraws, especially for animated plugins. To try it, stop the host and start it from PowerShell:

```powershell
$env:WTF_SOFTWARE_RENDERING = '1'
& $hostExe
```

The host reads this setting at startup. To return to hardware rendering, stop the host, run `Remove-Item Env:WTF_SOFTWARE_RENDERING` in the same shell and start the host again.

## Manage plugins

Open the tray menu and choose **Manage Plugins**. Search by name and select an entry to toggle it. Choose **Settings** from the tray menu to open the pages contributed by active plugins on that display.

To try the built-in bar, enable **Taskbar**. It appears at the bottom of each display alongside Explorer. On the **Taskbar** Settings page, toggle **Standard** or **Compact** and use the arrows to choose a theme. Both choices are saved per display.

Enable **Start clock** to show the time when you open Windows Start. It works independently of **Taskbar**. Both plugins are off by default.

**Calculator** (`core.calculator`) and **Graph** (`core.graph`) are enabled by default. Open **Actions** on the built-in taskbar and type `=2+3` for a calculation, `plot sin(x)` for a curve or `z=x*y` for a surface. Press **Enter** on the preview to copy the result or graph. Scroll to zoom a graph and right-drag to rotate a surface.

With Windows auto-hide enabled, move the pointer to the bottom edge to reveal both rows. Hover over the built-in bar to keep it open on that display. Click empty space on the bar to keep it open after moving the pointer away. Press **Esc** or focus another window to deselect the bar.

On [supported x64 Explorer builds](PrivilegeSeparation.md#explorer-compatibility), `ExplorerTrayHook.dll` keeps the Windows taskbar open with the built-in bar. Publishing for Windows x64 with the MSVC x64 build tools and a Windows SDK includes this DLL. If it’s missing or the Explorer build is unrecognized, Explorer hides independently.

### Commands

Run `& $hostExe` followed by the arguments below. Starting the host restores enabled plugins from the saved catalog. Both `register` and `debug` start the host if needed. Run `enable`, `disable` and `stop` while the host is running.

| Arguments | Effect |
| --- | --- |
| *none* | Start the host or connect to the running instance. |
| `startup on` / `startup off` | Install this host for sign-in or remove the sign-in entry. |
| `register <path>` | Verify and install a signed release or update an existing plugin by ID. |
| `debug <path>` | Run a development display plugin for this runtime session and watch its entry file for changes. Accepts DLLs, independent EXEs and [script entries](Bindings.md). |
| `debug-desktop <path>` | Run a development desktop DLL or EXE once after consent. The launcher waits for the plugin to exit. No installation or approval is saved. |
| `disable <id>` | Unload a plugin’s UI and keep the plugin disabled on subsequent launches. |
| `enable <built-in>` | Enable a built-in plugin by ID. |
| `stop` | Stop the host and all plugins, preserving the catalog and preferences. |

For example, `& $hostExe enable core.taskbar` enables the built-in bar and `& $hostExe enable core.start-clock` enables the Start clock. To re-enable an external plugin, use **Manage Plugins** or register its signed release again. Use a separate development ID if a signed plugin is already installed. Disable an active debug session before installing a release with its ID.

TaskbarHost is a Windows GUI executable. In PowerShell scripts, pipe a command to `Out-Null` to wait for the launcher to finish before sending another command. Check `$LASTEXITCODE` for success (`0`) or failure (`1`).

## Keyboard and accessibility

With Windows UI Automation, focus a visible taskbar button or select **Show taskbar** on a collapsed bar to reveal it and focus the first button.

| Surface | Navigation | Actions |
| --- | --- | --- |
| Taskbar | **Tab** / **Shift+Tab** or arrow keys move between buttons. **Home** / **End** jump to the first or last. | **Enter** or **Space** activates. **Esc** returns to the previous window. |
| Settings | **↑** / **↓** switch pages. **Page Up** / **Page Down** scroll. **Tab** / **Shift+Tab** move between visible buttons. | **Enter** or **Space** activates. **Esc** closes Settings. |
| Command palette | Type to filter. **↑** / **↓** move one result, **Page Up** / **Page Down** move a page, and **Ctrl+Home** / **Ctrl+End** jump to either end. | **Enter** runs the selected result. **Esc** closes the palette. |

On a taskbar or Settings button with a context menu, press **Shift+F10** or the **Menu** key to open it. Standard controls follow Windows contrast themes. Plugins supply the colors for custom drawings and embedded images.

## Troubleshooting

- **No tray icon:** Check the notification area overflow. If the plugin manager is disabled, run `& $hostExe enable core.plugin-manager` with the host running.
- **A plugin fails to load:** Check the path, dependencies and [API version](Compatibility.md). Look for the plugin ID in the runtime log.
- **No error in the terminal:** The launcher and supervisor log to `%LOCALAPPDATA%\WindowsTweakingFramework\host.log`. The runtime log is typically `%USERPROFILE%\AppData\LocalLow\WindowsTweakingFramework\host.log`. See [Privilege separation](PrivilegeSeparation.md) for storage details.
- **Remove original taskbar:** In **Settings → Taskbar**, turn this on to hide the Windows taskbar on all displays. Windows restores its taskbar when the host exits. The framework remembers your choice and reapplies it once the built-in bar appears on the primary display. Turn the setting off to keep the Windows taskbar visible, or press **Ctrl+Alt+Shift+F10** for emergency restoration without changing the saved preference. See [Windows host](WindowsHost.md) for how recovery works.

## Apps on the secondary taskbar

Hover over the app strip or the empty space immediately to its left to reveal **All apps**, then click it to search the
installed apps. When there are no visible pins, **All apps** stays visible.

Right-click a pin for app details, **Open file location**, **Properties**, or
**Hide for now**. Hiding a pin makes room for the next app on this display
until the taskbar reloads. Windows pins and running windows are unchanged.
