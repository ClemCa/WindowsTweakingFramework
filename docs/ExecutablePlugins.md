# Executable plugins

Choose the entry point that matches your plugin:

| What you build | What the user runs or registers |
| --- | --- |
| C# `DesktopPlugin` with the bundled host | Run the published EXE directly, or register its plugin DLL |
| Go or TypeScript `DesktopPlugin` | Register the [desktop package DLL](Bindings.md#desktop-plugins) |
| Independent Windows application using the protocol below | Register its standalone EXE |
| Go or TypeScript display plugin | Register the [Go EXE or JavaScript entry file](Bindings.md#write-a-plugin) |

## Ship a C# desktop plugin as one EXE

Keep the usual `[Plugin]` declaration and `DesktopPlugin.Initialize()`. In a .NET 10 Windows project, import the framework's build file in place of the core project reference:

```xml
<Import Project="../WindowsTweakingFramework/build/DesktopPlugin.targets" />
```

Run `dotnet publish -c Release -o bin/Standalone`. Distribute the resulting EXE to users with the x64 .NET 10 Desktop Runtime. They run it directly. The framework supplies the entry point, so omit `Main` from the plugin project.

.NET extracts the bundle to its per-user cache. The launcher passes its managed assembly to `TaskbarHost register`. The running framework takes priority, followed by the host installed for Windows startup, then the bundled host. Only the plugin assembly goes into the desktop plugin store; keep plugin resources embedded. A matching approved copy is reused after verifying its hash. The same DLL from the build directory also works with `TaskbarHost register`.

Running a downloaded EXE already gives its launcher your Windows account permissions. Only run bundles you trust. The framework prompt controls whether the host will run the plugin.

## Independent executable processes

A desktop executable plugin is one Windows `.exe`. Bundle or link its dependencies
so it can run from a private copy without sidecar files. For .NET, for example,
publish with `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true`.

Register it with `TaskbarHost.exe register path\to\Example.exe` in a standard
Windows session. The host runs the copied executable once at verified low
integrity to read its metadata before asking for desktop access. Low integrity
still permits file reads and network access. After approval, the supervisor
launches the executable with standard-user permissions and no arguments.

### C# entry point for an independent process

Reference `WindowsTweakingFramework.Core` and call `PluginExecutable.Request` at the
start of `Main`, before starting UI, background work, or other application code:

```csharp
using WindowsTweakingFramework;

if (!PluginExecutable.Request("example", "Example", "1.0", PluginPermissions.Desktop))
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
{"id":"example","name":"Example","version":"1.0","permissions":"desktop"}
```

All four fields are required strings; field names and the permission value are
case-sensitive. `id` is 1–64 lowercase ASCII letters, digits, dots, underscores,
or hyphens, beginning with a letter or digit. The prefix `core.` is reserved.
`name` is 1–80 letters, digits, spaces, dots, underscores, or hyphens, beginning
with a letter or digit. `version` has two to four non-negative numeric
components separated by dots. The only supported permission is `desktop`.
