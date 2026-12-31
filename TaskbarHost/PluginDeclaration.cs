using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using WindowsTweakingFramework;

// Inspect the assembly as data. Never load a third-party assembly into the supervisor.
internal static class PluginDeclaration
{
    internal static PluginAttribute Read(string path) => Declarations(path).SingleOrDefault()
        ?? throw new InvalidDataException("Expected one public plugin declaration.");

    internal static IEnumerable<PluginAttribute> Declarations(string path, bool includePrivate = false)
    {
        using var file = File.OpenRead(path);
        using var pe = new PEReader(file);
        if (!pe.HasMetadata) yield break;
        var metadata = pe.GetMetadataReader();
        foreach (var handle in metadata.CustomAttributes)
        {
            var attribute = metadata.GetCustomAttribute(handle);
            if (attribute.Parent.Kind != HandleKind.TypeDefinition ||
                attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var parent = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
            if (parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
            if (!metadata.StringComparer.Equals(type.Name, nameof(PluginAttribute)) ||
                !metadata.StringComparer.Equals(type.Namespace, typeof(PluginAttribute).Namespace!)) continue;
            var visibility = metadata.GetTypeDefinition((TypeDefinitionHandle)attribute.Parent).Attributes &
                System.Reflection.TypeAttributes.VisibilityMask;
            if (includePrivate || visibility is System.Reflection.TypeAttributes.Public or System.Reflection.TypeAttributes.NestedPublic)
                yield return Decode(metadata.GetBlobReader(attribute.Value));
        }
    }

    // PluginAttribute has a string constructor and string, int or enum named properties.
    private static PluginAttribute Decode(BlobReader data)
    {
        if (data.ReadUInt16() != 1) throw new BadImageFormatException();
        var id = data.ReadSerializedString() ?? throw new BadImageFormatException();
        string? name = null, version = null;
        int api = 1;
        var permissions = PluginPermissions.None;
        int count = data.ReadUInt16();
        for (int i = 0; i < count; i++)
        {
            if (data.ReadByte() != 0x54) throw new BadImageFormatException();
            var kind = data.ReadSerializationTypeCode();
            if (kind == SerializationTypeCode.Enum) data.ReadSerializedString();
            var property = data.ReadSerializedString();
            switch (kind)
            {
                case SerializationTypeCode.String:
                    var value = data.ReadSerializedString();
                    if (property == nameof(PluginAttribute.Name)) name = value;
                    if (property == nameof(PluginAttribute.Version)) version = value;
                    break;
                case SerializationTypeCode.Int32 when property == nameof(PluginAttribute.ApiVersion):
                    api = data.ReadInt32();
                    break;
                case SerializationTypeCode.Enum when property == nameof(PluginAttribute.Permissions):
                    permissions = (PluginPermissions)data.ReadInt32();
                    break;
                default: throw new BadImageFormatException("Unknown plugin attribute property.");
            }
        }
        return new(id) { Name = name, Version = version, ApiVersion = api, Permissions = permissions };
    }
}
