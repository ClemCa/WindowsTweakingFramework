# Plugin privilege separation

Publish `TaskbarHost` and use `register` or `debug` as described in [Plugins](Plugins.md). Both commands load the regular C# `Plugin` API. The [counter](../examples/Counter) uses that API for a bar and a Settings page.

## Processes

- The supervisor (`--watch`) starts the runtime suspended, checks its token and job membership, then resumes it. It monitors the runtime and owns Explorer work-area reservations. It can start the bundled `TaskbarGuard.exe` for a visible replacement window owned by the runtime. The guard restores Explorer independently on exit or failure.
- The runtime (`--runtime`) verifies its own token before starting the catalog. It owns plugin discovery, DLL loading, settings, rendering and plugin callbacks. Built-ins and extensions run together, with one instance per display. Queries, contributions and the bus stay in-process.
- The supervisor connects to per-launch pipes with anonymous impersonation and checks the server PID. The runtime can request auto-hide state, work-area reservations and guard sessions. These operations have fixed message formats. There is no supervisor operation to write a plugin file, load a plugin or run a command supplied by a plugin.

Run `TaskbarHost` from a standard, non-elevated Windows desktop session. The launcher and supervisor require medium integrity and reject elevation, active administrator membership and UIAccess. The supervisor creates a low-integrity runtime with privileges reduced and the Windows no-write-up policy enabled. If Windows denies that operation, startup fails. There is no fallback to loading plugins at the supervisor's privilege level.

## What this protects

Low integrity limits changes to higher-integrity files, processes and windows. It still permits reading much user data and can allow networking, native code and child processes. Windows can deny a plugin's own shell, filesystem or window operations. There are no per-plugin CPU, memory or process quotas. Plugins share a process and can interfere with each other, modify runtime settings or crash the runtime. Install only plugins you trust. Keep the supervisor, guard, framework and their dependencies in a trusted installation directory.

## Configuration

```csharp
var key = $"compact/{Monitor.Id}";
bool compact = await Config.ReadAsync(key, false);
await Config.WriteAsync(key, true);
await Config.RemoveAsync(key);
```

`Config` scopes each key to the plugin ID. Omit the monitor ID to share a preference across screens. Both strings are JSON data inside `settings-plugin-config.json` in `LocalAppDataLow\WindowsTaskbarFramework`. The runtime chooses every filename. A missing key returns the fallback. Values use `System.Text.Json`; malformed data, incompatible types and I/O errors propagate. Unload cancels pending operations. Writes serialize changes and atomically replace the file. A separate read and write are two operations, so coordinate concurrent increments yourself. Treat this as a preference store, never a secret store.

The [PluginServices example](../examples/PluginServices) demonstrates async reads, coalesced writes and error reporting.

## Live recovery check

Use a test profile with no existing runtime catalog or config. Publish `TaskbarHost` and build `tests/RuntimeProbe` in Release. Run `tests/LiveDesktop/RuntimeProbe.ps1` with the host stopped. The check briefly replaces Explorer's bars, releases the guard, forcibly ends the test runtime and checks that the supervisor restarts it with the saved value. The script stops the host and removes its test catalog and preferences.
