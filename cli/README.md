# WTF CLI

Use Bun 1.5+ and Git on Windows. From the framework checkout:

```powershell
cd cli
bun install --frozen-lockfile
bun run wtf help
bun run compile
$env:Path = "$(Resolve-Path dist);$env:Path"
cd $HOME
wtf
```

**Development only:** Run `bun run wtf preview` from the repository root or `cli/` to explore every command using a sample Weather project. The scripts use `src/dev.ts`. The release executable starts at `src/main.tsx` and excludes the preview command, player and sample stories.

Inline commands appear in a simulated PowerShell session with history and a prompt that returns when the command finishes. `info` and `help` show a single frame. Longer commands loop. With the command list focused, ←/→ pauses and steps one frame, P toggles playback, and ↑/↓ starts the next selected preview from its first frame. Tab into the wizard to try its controls and exit with Ctrl+C. Preview never creates files, builds plugins or contacts the marketplace. Planned commands such as `verify` show mock output. Redirecting output prints all previews as text.

In the [ClemTUI](https://github.com/ClemCa/ClemTUI) dashboard, choose **New plugin** or run `wtf new` directly. The wizard walks through **Identity → Language → Output → Permissions → Features → Review**. Tab moves between controls. Browse the checklist with ↑/↓ to read each description, then press Space to toggle an item. Back preserves your choices. Only **Create project** writes files and initializes Git, without making a commit.

**Display** is recommended for most plugins. It runs once per display at low integrity.

**Desktop** is for direct interaction with Windows that requires your normal user permissions, such as managing other applications’ windows. Most plugins do not need this access. Desktop plugins run once per session with full standard-user permissions after approval. See [plugin privileges](../docs/PrivilegeSeparation.md).

The checklist generates code once. Leave it empty for a minimal initializer. For scripted creation, use `--features` with comma-separated names:

- Both modes: `tray`, `overlay`, `shortcut`. [Overlays and global shortcuts](../docs/Plugins.md#global-shortcuts-and-overlays) do not require Desktop access.
- Display also offers `taskbar`, `widget`, `icon`, `start-menu`, `settings`, `config`. Settings provides controls for users to change preferences. Configuration saves them across sessions.

The preview plays through these same pages using a sample project. The dashboard story continues through its first build. At 24 rows or more, the header pairs pixel initials with the terminal’s own font over a skyline. Shorter windows give that space to the controls.

For a scripted example:

```powershell
wtf new --name Weather --id example.weather --language csharp --output exe --features widget,settings
cd Weather
wtf info
wtf build
```

`wtf info` searches parent directories for `.wtf/project.json`, stopping at the Git root. These commands currently support projects created by the wizard. Keep the ID in the source and project file in sync.

`wtf info` and `wtf help` use ClemTUI’s `printOnce` to leave a single report in terminal history without reading input. `wtf build` reserves one row per build step plus one for the current file or substep. Earlier steps stay visible as the spinner moves down. In Windows Terminal, you can scroll and select shell history outside the window. It closes automatically on success or failure, leaving the trace and artifact path or diagnostics in history. Redirected output remains plain text.

In interactive menus, drag across project details, feature descriptions, paths or diagnostics. Ctrl+C copies the selection on terminals that permit OSC 52 clipboard writes. Escape clears it. With no selection, Ctrl+C exits.

| Language | `--output` | Build and run |
| --- | --- | --- |
| `csharp` | `dll` (default) | Build with .NET 10 SDK. Register the managed plugin DLL. |
| `csharp` | `exe` | Run the EXE to install the plugin into the running or installed framework. If neither is available, the bundled host runs it without a separate framework installation. Requires the x64 .NET 10 Desktop Runtime. |
| `go` | `exe` (default) | Build with Go 1.26+. Register the EXE with TaskbarHost for per-display execution. |
| `go` | `dll` | Go 1.26+ and .NET 10 SDK. The managed [desktop package](../docs/Bindings.md#desktop-plugins) embeds the Go executable. Register the DLL and approve desktop access. |
| `typescript` | `ts` (default) | TypeScript entry with `sdk.mjs` and `package.json`. Run with Node.js 22.18+ or Bun. |
| `typescript` | `mjs` | Single bundled ES module. Run with Node.js or Bun. |

For TypeScript, step **2.5** selects the runtime and file format. Use Tab to move between the two selectors. The CLI saves `runtime` in `.wtf/project.json`. For example:

```powershell
wtf new --name Weather --id example.weather --language typescript --runtime bun --output ts
```

`--runtime` defaults to `node`. Put the selected runtime on the host’s `PATH`. For `.ts`, keep the files in `dist` together. The build preserves `main.ts` as the entry and bundles the SDK separately. Use erasable TypeScript syntax with Node.js. Choose `.mjs` to bundle additional local modules and dependencies.

The wizard records `output`, `desktop` and `features` in `.wtf/project.json` and generates matching sources. Builds write `dist/<id>.<output>`. For existing projects, set `desktop` to match their permissions and replace `settings` with a `features` array describing the generated code. Editing the array does not rewrite your sources.

Generated projects reference the local framework checkout. If you move `wtf.exe` outside `cli/dist`, set `WTF_ROOT` to the checkout before creating projects. Keep the relative layout when moving projects or update their SDK references. See [running plugins](../docs/UsingTaskbarHost.md) for registration.

This version builds unsigned plugins for local development. Signing, signature verification, ClemSSO login and marketplace publishing are pending. It stores no credentials.

Run `bunx tsc --noEmit` and `bun test` in `cli/` to check the CLI. The tests use all three toolchains and Node.js.
