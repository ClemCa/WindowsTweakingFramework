# Plugin compatibility

The **framework version** identifies a release. The **API version** identifies the contract a plugin uses. Several framework releases can support the same API.

| Framework release | Supported plugin APIs | Default C# API | Go SDK | TypeScript SDK |
| --- | --- | --- | --- | --- |
| 1.0.0 | 1 | 1 | 1.0.0 (API 1) | 1.0.0 (API 1) |

## Choosing a version

In C#, declare the lowest API your plugin needs:

```csharp
[Plugin("sample.clock", Version = "2.3.0", ApiVersion = 1)]
```

`Version` belongs to the clock plugin. You can release a new clock without changing `ApiVersion`. Omitting `ApiVersion` selects API 1, including for compiled plugins that never set it.

In [Go and TypeScript](Bindings.md), set `apiVersion` in the manifest to the API of the SDK you built with. The host checks the manifest before starting the process. It also checks the SDK’s version when the process connects, before calling your initializer.

The host rejects a plugin outside its supported range. A newer framework can load an API 1 plugin as long as it still lists API 1. To check a running host:

| Question | C# | Go | TypeScript |
| --- | --- | --- | --- |
| Which release is running? | `Framework.Version` | `tb.FrameworkVersion()` | `Framework.version()` |
| Does it support API 1? | `Framework.Supports(1)` | `tb.FrameworkSupports(1)` | `Framework.supports(1)` |
| Which API did I build against? | `Framework.ApiVersion` (compile-time constant) | `tb.ApiVersion` | `apiVersion` |

## Releasing the framework

Set the release number in [Directory.Build.props](../Directory.Build.props) and the TypeScript package and lockfile. Regenerate the [bindings](Bindings.md#regenerating-the-bindings) and add a row to the table. Keep the CLR assembly version stable so compiled plugins can resolve the core.

For fixes that preserve the contract, keep the same API. When plugins need to distinguish a new capability, raise `Framework.ApiVersion`. Keep existing signatures, callback behavior and wire operation names available to older plugins. Adding an overload is safer than appending an optional parameter: compiled callers still look for the original signature. Check generated names too, since an overload can change which method gets the shorter name.

Keep `MinimumApiVersion` at the oldest level the core implements. Raise it only when dropping support for that level. Before claiming support for an older API, run plugins built with that release against the new host without rebuilding them.
