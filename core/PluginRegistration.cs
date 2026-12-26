using System.Reflection;

namespace WindowsTaskbarFramework.Hosting;

/// <summary>Validated once per plugin type, shared by all screen instances.</summary>
internal sealed class PluginRegistration
{
    private readonly Func<Plugin> create;

    internal PluginRegistration(PluginMetadata metadata, Func<Plugin> create)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(metadata.Id);
        Framework.Require(metadata.Id, metadata.ApiVersion);
        Metadata = metadata;
        this.create = create;
    }

    public PluginRegistration(Type type)
    {
        if (!typeof(Plugin).IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters ||
            type.GetConstructor(Type.EmptyTypes) == null)
            throw new InvalidOperationException($"{type.Name} must be a concrete Plugin with a public parameterless constructor.");
        var attribute = type.GetCustomAttribute<PluginAttribute>()
            ?? throw new InvalidOperationException($"{type.Name} needs a [Plugin] attribute.");
        ArgumentException.ThrowIfNullOrWhiteSpace(attribute.Id);
        if (attribute.Permissions != PluginPermissions.None)
            throw new InvalidOperationException("Use DesktopPlugin and register the DLL with TaskbarHost.");
        Framework.Require(attribute.Id, attribute.ApiVersion);
        Metadata = new(attribute.Id, attribute.Name ?? attribute.Id, attribute.Author,
            attribute.Description, attribute.Version, attribute.Website) { ApiVersion = attribute.ApiVersion };
        create = () => (Plugin)Activator.CreateInstance(type)!;
    }

    public PluginMetadata Metadata { get; }
    public string Id => Metadata.Id;
    internal bool EnabledByDefault { get; init; } = true;
    internal Plugin Create() => create();
    public PluginData Shared { get; } = new();
    internal string? Directory { get; set; }
    internal bool Debug { get; set; }
}
