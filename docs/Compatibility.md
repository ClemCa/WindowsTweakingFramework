# Plugin compatibility

The **framework version** identifies a release. The **API version** identifies the contract a plugin uses. Several framework releases can support the same API.

| Framework release | Supported plugin APIs | Default C# API | Go SDK | TypeScript SDK |
| --- | --- | --- | --- | --- |
| 1.1.1 | 1 | 1 | 1.1.1 (API 1) | 1.1.1 (API 1) |
| 1.1.0 | 1 | 1 | 1.1.0 (API 1) | 1.1.0 (API 1) |
| 1.0.2 | 1 | 1 | 1.0.2 (API 1) | 1.0.2 (API 1) |
| 1.0.1 | 1 | 1 | 1.0.1 (API 1) | 1.0.1 (API 1) |
| 1.0.0 | 1 | 1 | 1.0.0 (API 1) | 1.0.0 (API 1) |

Display plugins that use [global shortcuts or overlays](Plugins.md#global-shortcuts-and-overlays) require framework 1.1.0 or later. For changes to installation and startup, see [upgrading from 1.0.x](UsingTaskbarHost.md#install-and-update-plugins).

## Choosing a version

In C#, declare the lowest API your plugin needs:

```csharp
[Plugin("sample.clock", Version = "2.3.0", ApiVersion = 1)]
```

`Version` identifies the plugin release. `ApiVersion` defaults to 1.

For [Go and TypeScript display plugins](Bindings.md), the SDK reports its API version during registration and when each display process connects. The versions must match. For [desktop packages](Bindings.md#desktop-plugins), the host checks the DLL’s declared API and the child process’s SDK API separately. Build the package and SDK from the same framework release.

The host rejects unsupported API versions before initialization. To check a running host:

| Question | C# | Go | TypeScript |
| --- | --- | --- | --- |
| Which release is running? | `Framework.Version` | `tb.FrameworkVersion()` | `Framework.version()` |
| Does it support API 1? | `Framework.Supports(1)` | `tb.FrameworkSupports(1)` | `Framework.supports(1)` |
| Which API did I build against? | `Framework.ApiVersion` (compile-time constant) | `tb.ApiVersion` | `apiVersion` |

## Releasing the framework

Set the release number in [Directory.Build.props](../Directory.Build.props) and the TypeScript package and lockfile. Regenerate the [bindings](Bindings.md#regenerating-the-bindings) and update the compatibility table. Build the [CLI](../cli/README.md) with `bun run compile` in `cli/`. Its Windows file version and `wtf --version` use the TypeScript package version. Keep the CLR assembly version stable so compiled plugins can resolve the core.

For fixes that preserve the contract, keep the same API. When plugins need to distinguish a new capability, raise `Framework.ApiVersion`. Keep existing signatures, callback behavior and wire operation names available to older plugins. Adding an overload is safer than appending an optional parameter: compiled callers still look for the original signature. Check generated names too, since an overload can change which method gets the shorter name.

Keep `MinimumApiVersion` at the oldest level the core implements. Raise it only when dropping support for that level. Before claiming support for an older API, run plugins built with that release against the new host without rebuilding them.
