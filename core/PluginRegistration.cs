using System.Reflection;

namespace WindowsTaskbarFramework.Hosting;

/// <summary>Validated once per plugin type, shared by all screen instances.</summary>
internal sealed class PluginRegistration
{
    private readonly Type type;

    public PluginRegistration(Type type)
    {
        if (!typeof(Plugin).IsAssignableFrom(type) || type.IsAbstract || type.ContainsGenericParameters ||
            type.GetConstructor(Type.EmptyTypes) == null)
            throw new InvalidOperationException($"{type.Name} must be a concrete Plugin with a public parameterless constructor.");
        var attribute = type.GetCustomAttribute<PluginAttribute>()
            ?? throw new InvalidOperationException($"{type.Name} needs a [Plugin] attribute.");
        ArgumentException.ThrowIfNullOrWhiteSpace(attribute.Id);
        Metadata = new(attribute.Id, attribute.Name ?? attribute.Id, attribute.Author,
            attribute.Description, attribute.Version, attribute.Website);
        this.type = type;
    }

    public PluginMetadata Metadata { get; }
    public string Id => Metadata.Id;
    internal bool EnabledByDefault { get; init; } = true;
    internal Plugin Create() => (Plugin)Activator.CreateInstance(type)!;
    public PluginData Shared { get; } = new();
    internal string? Directory { get; set; }
    internal bool Debug { get; set; }
}
