# Testing

## Automated tests

The [Windows tests workflow](../.github/workflows/ci.yml) runs the Release suite on pushes and pull requests. It builds both counters and the Go and TypeScript probes, and uploads a `windows-test-results` artifact containing TRX results and any test-hang diagnostics.

The process security tests require a standard, non-elevated Windows session. CI runs them under a temporary local user. To run the suite locally, install the .NET 10 SDK, Go 1.26, Node.js 22.18+ and Bun (CI uses Node.js 26 and Bun 1.5.0), then run from the repository root in non-elevated PowerShell:

```powershell
go -C frameworks/go test ./...
go -C frameworks/go build -o example/counter.exe ./example
go -C frameworks/go build -o testdata/probe.exe ./testdata
npm.cmd --prefix frameworks/ts ci
npm.cmd --prefix frameworks/ts run build
$env:WTF_BINDINGS = (Resolve-Path frameworks).Path
dotnet test tests/Core.Tests -c Release
& ./frameworks/desktop/test.ps1
Remove-Item Env:WTF_BINDINGS
```

Without `WTF_BINDINGS`, tests that launch foreign plugins are skipped. With it set, the tests launch real Go and TypeScript plugin processes on a simulated display. They cover failed initialization and the crash limit, malformed replies, unexpected exits, stalled callbacks, unload during a callback, and cancellation of stale query requests.

The display probes also check clock and theme signals, settings restoration, immutable copies, on-demand rendering, bus replies and cancellation. The desktop script packages both probes in temporary directories and runs them through `TaskbarDesktop` without registration. It checks display access, keyboard subscriptions, nested menu callbacks and posted work. CI also regenerates both SDKs and checks for differences.

## Performance regression checks

The regular Release suite checks that warmed software rendering of unchanged frames and in-process bus dispatch of prepared requests allocate zero managed bytes. It also checks that a plugin reload averages at most 256 KiB of screen-thread allocations across assembly load, plugin registration, unload, and assembly unload. The tests report elapsed time for comparison across runs; elapsed time does not determine pass or fail on shared runners.

The same workflow runs longer checks nightly and on manual dispatch. The `windows-performance-results` artifact contains both TRX reports.

The reload test normally loads and unloads a plugin 20 times and checks that cached snapshots let go of the assembly. Set `WTF_RELOAD_CYCLES` to run between 20 and 5,000 cycles.

```powershell
$env:WTF_RELOAD_CYCLES = '1000'
dotnet test tests/Core.Tests -c Release --filter FullyQualifiedName~CachedSnapshots
Remove-Item Env:WTF_RELOAD_CYCLES
```

The software rendering test runs only when `WTF_SOAK_SECONDS` is positive. It draws offscreen at a target of 60 frames per second and updates the text every 60 frames. It fails if the loop averages more than 64 managed bytes per frame or finishes with private memory growth above 64 MiB or handle growth above 32. The detailed output also records frame rate, CPU use, and mean and maximum render time.

```powershell
$env:WTF_SOAK_SECONDS = '180'
dotnet test tests/Core.Tests -c Release --filter FullyQualifiedName~SustainedSoftwareRendering --logger 'console;verbosity=detailed'
Remove-Item Env:WTF_SOAK_SECONDS
```

## On the desktop

Stop [TaskbarHost](UsingTaskbarHost.md) first. Use an interactive desktop where the tests can open windows and take keyboard focus. Run one check at a time.

```powershell
dotnet run --project tests/LiveDesktop -c Release -- --check-accessibility
```

This check uses hidden windows to test keyboard navigation and Windows UI Automation on a taskbar, in the command palette and in Settings. It simulates light and dark contrast themes without changing Windows settings or starting Narrator.

```powershell
dotnet run --project tests/LiveDesktop -c Release -- --check-ui
```

This opens Settings on each display and checks placement, scaling, hit testing, scrolling and keyboard input. To check mixed DPI, set two displays to different scales before running it. Explorer stays visible.

For the other checks, replace `--check-ui` with one of these flags:

| Flag | What to expect |
| --- | --- |
| `--check-captions` | Opens a separate test window, verifies 100 title changes, then clears and restores its title and closes it. Expect zero full scans during the 100 updates on a quiet desktop. Other windows can cause extra scans. |
| `--check-focus` | Checks selection by clicking empty space on a bar, keyboard focus through UI Automation, menu commands, focus restoration with Esc and the command palette. It simulates mouse input without moving the pointer so Windows will allow foreground activation. |
| `--check-narrator` | Start Narrator first. Listen for “First” and “Second” during the pauses in the focus check. |
| `--verify-live` | The test temporarily hides Explorer’s taskbars and checks that their visibility and appbar state recover after both a normal exit and an abrupt exit. |
| `--watch-shell` | Open Task Manager first. When the test prints `Guard ready; Explorer hidden.`, restart **Windows Explorer** within 35 seconds. This can close folder windows. The test checks that the replacement stays active. |

During taskbar replacement, **Ctrl+Alt+Shift+F10** requests emergency restoration.

## Marketplace and plugin installation

Use Bun 1.5, .NET 10, Node.js and Go 1.27.5. From `cli/`, run `bun install --frozen-lockfile` and `bun test src/marketplace.test.ts`. The test creates a disposable issuer, local OAuth provider, temporary SQLite database and plugin projects. It runs the host's `CliSignedReleases` test against those files and the loopback service. It exercises file and Marketplace installs, key changes, cancellation and rollback without installing plugins in your profile. The standalone .NET test run skips that fixture.

Run `go test ./...` from `marketplace/` for the server tests. The [live Turso rollback check](../marketplace/README.md) requires a separate opt-in.

## Test the published host

The [Counter script](../tests/LiveDesktop/Counter.ps1) starts the example with `debug`, invokes **Increment** through UI Automation and looks for **Count: 1**. It disables the plugin, checks that the button disappears, stops the host and restores the catalog.

```powershell
dotnet publish TaskbarHost -c Release
dotnet build examples/Counter -c Release
.\tests\LiveDesktop\Counter.ps1
```

### Runtime recovery

**Use a separate Windows test profile with no saved plugin catalog or preferences.** Stop TaskbarHost and TaskbarGuard before running the [recovery script](../tests/LiveDesktop/RuntimeProbe.ps1). The script deletes the catalog and preferences it creates during the test.

```powershell
dotnet publish TaskbarHost -c Release
dotnet build tests/RuntimeProbe -c Release
.\tests\LiveDesktop\RuntimeProbe.ps1
```

The probe briefly hides and restores Explorer’s taskbars, then saves a count of `1`. The script kills the runtime, waits for the supervisor to start a replacement and reattaches the unsigned probe with `debug`. The probe must read the saved count and write `2`.
