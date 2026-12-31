# Executable plugins

Choose the entry point that matches your plugin:

| What you build | What the user runs or registers |
| --- | --- |
| C# display or desktop plugin with the bundled host | Register the signed EXE or run it directly |
| Go or TypeScript `DesktopPlugin` | Register the [desktop package DLL](Bindings.md#desktop-plugins) |
| Independent Windows application using the protocol below | Register its standalone EXE |
| Go or TypeScript display plugin | Register the signed [Go EXE or bundled `.mjs`](Bindings.md#write-a-plugin) |

`register` requires a [signed release](PluginSigning.md) and a configured [marketplace root](UsingTaskbarHost.md#install-and-update-plugins). Use `debug` for an unsigned display DLL, Go EXE or script, and `debug-desktop` for a one-time desktop test.

## Ship a C# desktop plugin as one EXE

Keep the usual `[Plugin]` declaration and `DesktopPlugin.Initialize()`. In a .NET 10 Windows project, import the framework's build file in place of the core project reference:

```xml
<Import Project="../WindowsTweakingFramework/build/DesktopPlugin.targets" />
```

The framework supplies the entry point, so omit `Main` from the plugin project. To build and sign with the [CLI](../cli/README.md#sign-and-publish), choose C# and EXE, run `wtf build` and `wtf sign --version 1.0.0`, then distribute the file in `dist/signed`. Users need the x64 .NET 10 Desktop Runtime. For manual builds, `dotnet publish -c Release -o bin/Standalone` produces an unsigned bundle.

.NET extracts the bundle to its per-user cache. The launcher passes the original EXE path to `TaskbarHost register`. The installer verifies the complete signed bundle, compares the keys with any previous installation and extracts the managed entry assembly from the verified file. Keep resources embedded in that assembly. The running framework takes priority for activation, followed by the host installed for Windows startup, then the bundled host. Marketplace installation reads the bundle directly without launching the EXE.

Windows executes the launcher before it can request installation. To verify an unfamiliar download before any of its code runs, use a trusted `TaskbarHost.exe register <path>` or `wtf verify <path>` first. The host's confirmation controls registration and desktop access.

## Independent executable processes

A desktop executable plugin is one Windows `.exe`. Bundle or link its dependencies
so it can run from a private copy without sidecar files. For .NET, for example,
publish with `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true`.

Register the signed file with `TaskbarHost.exe register path\to\Example.exe` in a standard
Windows session. The host runs the copied executable once at verified low
integrity to read its metadata before asking for desktop access. Low integrity
still permits file reads and network access. After approval, the supervisor
launches the executable with standard-user permissions and no arguments.

### C# entry point for an independent process

Reference `WindowsTweakingFramework.Core` and call `PluginExecutable.Request` at the
start of `Main`, before starting UI, background work, or other application code:

```csharp
using WindowsTweakingFramework;

if (!PluginExecutable.Request("example.windows", "Example", "1.0.0", PluginPermissions.Desktop))
    return;

// Start the application here.
```

### Description protocol for an independent process

When the executable receives the single argument `--taskbar-describe`, write
exactly one JSON object to stdout using UTF-8 without a BOM, then exit with
code 0. A trailing newline is optional. Omit banners and logs from stdout.
Stdin is closed and stderr is discarded. The response and process exit must
complete within five seconds, and stdout may contain at most 4,096 bytes.

```json
{"id":"example.windows","name":"Example","version":"1.0.0","permissions":"desktop"}
```

All four fields are required strings; field names and the permission value are
case-sensitive. `id` is 1–64 lowercase ASCII letters, digits, dots, underscores,
or hyphens, beginning with a letter or digit. The prefix `core.` is reserved.
`name` is 1–80 letters, digits, spaces, dots, underscores, or hyphens, beginning
with a letter or digit. `version` has two to four non-negative numeric
components separated by dots. The only supported permission is `desktop`.
For distribution, use the narrower [signed name and ID rules](PluginSigning.md#certificates).
