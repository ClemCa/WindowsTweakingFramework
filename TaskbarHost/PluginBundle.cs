using System.Buffers.Binary;
using System.Text;

// .NET 6+ v6 single-file manifest, written by Microsoft.NET.HostModel.Bundle.
// The apphost's entry assembly is named by its deps file. Extract only that
// assembly, directly from the authenticated stream, to a host-chosen path.
internal static class PluginBundle
{
    private static readonly byte[] Marker = Convert.FromHexString(
        "8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE");

    internal static bool Extract(Stream file, long payloadSize, string destination)
    {
        file.Position = 0;
        var header = new byte[Math.Min(payloadSize, 1024 * 1024)];
        file.ReadExactly(header);
        int marker = header.AsSpan().IndexOf(Marker);
        if (marker < 8) return false;
        long offset = BinaryPrimitives.ReadInt64LittleEndian(header.AsSpan(marker - 8));
        if (offset == 0) return false; // Plain .NET apphost.
        if (offset < marker + Marker.Length || offset >= payloadSize)
            throw new InvalidDataException("Invalid .NET bundle offset.");
        file.Position = offset;
        using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != 6 || reader.ReadUInt32() != 0)
            throw new InvalidDataException("Unsupported .NET bundle version.");
        int count = reader.ReadInt32();
        if (count is <= 0 or > 10000) throw new InvalidDataException("Invalid .NET bundle size.");
        string Text()
        {
            int n = reader.Read7BitEncodedInt();
            if (n is <= 0 or > 4096 || n > payloadSize - file.Position)
                throw new InvalidDataException("Invalid .NET bundle string.");
            return Encoding.UTF8.GetString(reader.ReadBytes(n));
        }
        _ = Text(); // Bundle ID
        long deps = reader.ReadInt64();
        file.Position += 32; // deps size, runtimeconfig offset and size, flags
        var assemblies = new Dictionary<string, (long Offset, long Size, long Compressed)>(StringComparer.OrdinalIgnoreCase);
        string? entry = null;
        bool host = false;
        for (int i = 0; i < count; ++i)
        {
            long start = reader.ReadInt64(), size = reader.ReadInt64(), compressed = reader.ReadInt64();
            byte type = reader.ReadByte();
            string name = Text();
            if (start < 0 || size < 0 || compressed < 0 || (compressed == 0 ? size : compressed) > offset - start)
                throw new InvalidDataException("Invalid .NET bundle file range.");
            if (type == 1) assemblies.Add(name, (start, size, compressed));
            if (type == 2 && name == "TaskbarHost.exe") host = true;
            if (type == 3 && start == deps && name.EndsWith(".deps.json", StringComparison.Ordinal))
                entry = name[..^".deps.json".Length] + ".dll";
        }
        if (!host) return false; // Independent .NET executable using the describe protocol.
        if (entry == null || !assemblies.TryGetValue(entry, out var assembly) || assembly.Compressed != 0 || assembly.Size <= 0)
            throw new InvalidDataException("Missing or compressed bundled plugin assembly.");
        file.Position = assembly.Offset;
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        byte[] buffer = new byte[81920];
        long remaining = assembly.Size;
        while (remaining > 0)
        {
            int n = (int)Math.Min(remaining, buffer.Length);
            file.ReadExactly(buffer, 0, n);
            output.Write(buffer, 0, n);
            remaining -= n;
        }
        return true;
    }
}
