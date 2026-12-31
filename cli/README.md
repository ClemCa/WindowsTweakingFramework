# WTF CLI

On Windows, open **Settings → CLI** and choose **Add to PATH**. If the framework
has no bundled CLI, **Download & add to PATH** extracts `wtf.exe` from the latest
signed core archive for your architecture. This requires a current or newer
release containing the CLI. Confirm the per-user change, then open a new terminal
and run `wtf --version`. The managed copy lives in
`%LOCALAPPDATA%\WindowsTweakingFramework\bin`. For project creation, set
`WTF_ROOT` to your framework checkout.

To build from source, use Bun 1.5+ and Git on Windows. From the framework checkout:

```powershell
cd cli
bun install --frozen-lockfile
bun run wtf help
bun run compile
$env:Path = "$(Resolve-Path dist);$env:Path"
cd $HOME
wtf --version
wtf
```

**Development only:** Run `bun run wtf preview` from the repository root or `cli/` to explore every command using a sample Weather project. The scripts use `src/dev.ts`. The release executable starts at `src/main.tsx` and excludes the preview command, player and sample stories.

Inline commands appear in a simulated PowerShell session with history and a prompt that returns when the command finishes. `info` and `help` show a single frame. Longer commands loop. With the command list focused, ←/→ pauses and steps one frame, P toggles playback, and ↑/↓ starts the next selected preview from its first frame. Tab into the wizard to try its controls and exit with Ctrl+C. Preview never creates files, builds plugins, reads credentials or contacts the marketplace. Redirecting output prints all previews as text.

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
| `csharp` | `exe` | Run the signed EXE to install the plugin into the running or installed framework. If neither is available, the bundled host runs it without a separate framework installation. Requires the x64 .NET 10 Desktop Runtime. |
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

Generated projects reference the local framework checkout. If you move `wtf.exe` outside `cli/dist`, set `WTF_ROOT` to the checkout before creating projects. Keep the relative layout when moving projects or update their SDK references.

For development, use `TaskbarHost.exe debug <entry>` for a display DLL, Go EXE or script, or `TaskbarHost.exe debug-desktop <file>` for a one-time desktop run. For a bundled C# display EXE, debug the managed DLL from the build directory. Installation uses the signed output under `dist/signed/`. See [running plugins](../docs/UsingTaskbarHost.md#install-and-update-plugins).

## Verify a download

Get the public `root.pem` from your [marketplace operator](../marketplace/README.md) through a trusted channel. Confirm its fingerprint independently and keep the file outside plugin folders. Supply its absolute path in your shell:

```powershell
$env:WTF_MARKETPLACE_ROOT = 'C:\Trusted\WTF\root.pem'
wtf verify .\example.weather-1.0.0.exe
wtf verify .\example.weather-1.0.0.exe --online
```

Online commands use `https://wtf-marketplace.clemcastuff.com` by default. Set `WTF_MARKETPLACE_URL` to use a different marketplace origin.

The first check works with just the root file, with no login, network, framework checkout or installed host. `--online` also checks the author key for revocation. Check the reported ID, author, version and permissions against what you expected. A valid signature authenticates the signed bytes; you still decide whether to run the code. TaskbarHost verifies signatures when installing through Marketplace, `register` or the bundled C# launcher and asks before accepting changes to either signing key.

## Sign and publish

For a project with ID `example.weather`, the author namespace is `example`. Use a namespace you own. Run these commands in the project directory:

```powershell
wtf login
wtf certify example
wtf build
wtf sign --version 1.0.0
wtf verify
wtf publish
```

1. `login` opens ClemSSO. Choose your account and return to the terminal. With `--no-browser`, open your own one-time link within **60 seconds** on any device. Finish in the same browser within ten minutes of starting login. If a link preview opens it first, run `wtf login` again. **Only use links you generated yourself.** Signing in through someone else’s unused link gives their CLI a session.

   On first use, create and confirm a **6–12 digit security PIN** in the terminal. If interrupted, run `wtf` or `wtf login` to resume setup with the saved session. Returning users only need the PIN for sensitive operations. Never put the PIN in a command, environment variable or web form.
2. `certify` creates a local ML-DSA-87 author key, proves possession, and claims the namespace on first use. The marketplace signs a certificate for the public key. An account can own one namespace.
3. `sign` works offline. It signs the existing build and writes `dist/signed/<id>.<output>`, leaving the unsigned file intact. Use a numeric `major.minor.patch` version. Releases support `.exe`, `.dll` and bundled `.mjs`. A `.ts` build depends on separate SDK files; choose `mjs` in `.wtf/project.json` and rebuild before signing.
4. `verify` and `publish` default to that signed file. Both also accept an explicit file path. `publish` verifies it, checks the account and prompts for your PIN. Each published ID and version is immutable. Use a new version for an update.

### Keys and sessions

`wtf keys` lists SHA-512 fingerprints for your author keys. `wtf certify example` renews a certificate for an existing local key. To replace a lost key or move to another machine, sign in, run `wtf certify example --rotate` and confirm your PIN. This creates a new key and leaves existing releases available. `wtf revoke <fingerprint>` permanently blocks the old key and hides all its releases on the marketplace. Offline checks cannot detect revocation. Certificates expire, and renewing a certificate does not change copies embedded in old files. See [the signing profile and lifetimes](../docs/PluginSigning.md).

`wtf pin` sets or changes your PIN. Changing it invalidates other sessions. `wtf logout` ends this session and removes the local refresh token. You can still sign offline. The CLI keeps private keys and refresh tokens in the OS credential store (Windows Credential Manager) on this device. It caches **public** certificates under `~/.wtf/certificates/`. Keep the account, PIN and machine protected. There is no automated forgotten-PIN reset or marketplace copy of your private keys.

## Tests

Run `bunx tsc --noEmit`, `bun run compile` and `bun test` in `cli/`. Tests use the three plugin toolchains, Node.js, and Go 1.27.5 for the marketplace. The integration test starts a temporary local provider and service with disposable credentials. It does not require a ClemSSO account.
