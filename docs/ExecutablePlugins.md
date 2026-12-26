# Executable plugins

A desktop executable plugin is one Windows `.exe`. Bundle or link its dependencies
so it can run from a private copy without sidecar files. For .NET, for example,
publish with `dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true`.

Register it with `TaskbarHost.exe register path\to\Example.exe` in a standard
Windows session. The host runs the copied executable once at verified low
integrity to read its metadata before asking for desktop access. Low integrity
still permits file reads and network access. After approval, the supervisor
launches the executable with standard-user permissions and no arguments.

## C#

Reference `WindowsTaskbarFramework.Core` and call `PluginExecutable.Request` at the
start of `Main`, before starting UI, background work, or other application code:

```csharp
using WindowsTaskbarFramework;

if (!PluginExecutable.Request("example", "Example", "1.0", PluginPermissions.Desktop))
    return;

// Start the application here.
```

## Protocol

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
