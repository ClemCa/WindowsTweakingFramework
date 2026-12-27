namespace WindowsTweakingFramework;

public static class Framework
{
    public static string Version => typeof(Framework).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion.Split('+')[0];

    public const int ApiVersion = 1;
    public const int MinimumApiVersion = 1;
    public static bool Supports(int apiVersion) => apiVersion is >= MinimumApiVersion and <= ApiVersion;

    internal static void Require(string id, int apiVersion)
    {
        if (!Supports(apiVersion))
            throw new InvalidOperationException($"{id} requires API {apiVersion}. Framework {Version} supports API {MinimumApiVersion}–{ApiVersion}.");
    }
}

public enum PluginPermissions { None, Desktop }

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class PluginAttribute(string id) : Attribute
{
    public string Id { get; } = id;
    public string? Name { get; init; }
    public string? Author { get; init; }
    public string? Description { get; init; }
    public string? Website { get; init; }
    public string? Version { get; init; }
    public PluginPermissions Permissions { get; init; }
    // Keep this default for binaries compiled without an explicit API level.
    public int ApiVersion { get; init; } = 1;
}

/// <summary>One instance per screen. Use the host services from Initialize onward.</summary>
public abstract partial class Plugin : IDisposable
{
    public PluginMetadata Metadata { get; private set; } = null!;
    public string Id => Metadata.Id;
    protected IPluginManager Plugins { get; private set; } = null!;
    protected IDesktop Desktop { get; private set; } = null!;

    public abstract void Initialize();
    public virtual void Dispose() { }
}

public sealed record PluginMetadata(string Id, string Name, string? Author,
    string? Description, string? Version, string? Website)
{
    public int ApiVersion { get; init; } = 1;
}
