using System.Reflection;

namespace WindowsTweakingFramework.Hosting;

/// <summary>Validated once per plugin type, shared by all screen instances.</summary>
internal sealed class PluginRegistration
{
    private readonly Func<Plugin> create;

    internal PluginRegistration(PluginAttribute attribute, Func<Plugin> create)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(attribute.Id);
        if (attribute.Permissions != PluginPermissions.None)
            throw new InvalidOperationException("Register desktop plugins with TaskbarHost.");
        Framework.Require(attribute.Id, attribute.ApiVersion);
        Metadata = new(attribute.Id, attribute.Name ?? attribute.Id, attribute.Author,
            attribute.Description, attribute.Version, attribute.Website) { ApiVersion = attribute.ApiVersion };
        this.create = create;
    }

    public PluginRegistration(Type type) : this(Declaration(type), () => (Plugin)Activator.CreateInstance(type)!) { }

    private static PluginAttribute Declaration(Type type)
    {
        if (!typeof(Plugin).IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters ||
            type.GetConstructor(Type.EmptyTypes) == null)
            throw new InvalidOperationException($"{type.Name} must be a concrete Plugin with a public parameterless constructor.");
        return type.GetCustomAttribute<PluginAttribute>()
            ?? throw new InvalidOperationException($"{type.Name} needs a [Plugin] attribute.");
    }

    public PluginMetadata Metadata { get; }
    public string Id => Metadata.Id;
    internal bool EnabledByDefault { get; init; } = true;
    internal Plugin Create() => create();
    public PluginData Shared { get; } = new();
    internal string? Directory { get; set; }
    internal bool Debug { get; set; }
}
