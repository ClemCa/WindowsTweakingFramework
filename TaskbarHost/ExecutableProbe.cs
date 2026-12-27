using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Text.Json;
using WindowsTweakingFramework;

namespace WindowsTweakingFramework.Hosting;

internal static class ExecutableProbe
{
    private const int MaxOutputBytes = 4096;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [SupportedOSPlatform("windows10.0.14393")]
    internal static Task<PluginAttribute> ReadAsync(string path)
    {
        if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected an absolute local path to a copied EXE.", nameof(path));

        return DescribeAsync((input, output) =>
            RuntimeProcess.StartProbe(path, PluginExecutable.DescribeArgument, input, output));
    }

    [SupportedOSPlatform("windows10.0.14393")]
    internal static Task<PluginAttribute> ReadBindingAsync(string path, bool node) =>
        DescribeAsync((input, output) =>
            RuntimeProcess.StartPlugin(path, node, Path.GetDirectoryName(path)!, input, output, describe: true));

    [SupportedOSPlatform("windows10.0.14393")]
    private static async Task<PluginAttribute> DescribeAsync(
        Func<AnonymousPipeServerStream, AnonymousPipeServerStream, RuntimeProcess> start)
    {
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var deadline = new CancellationTokenSource(Timeout);
        using var process = start(input, output);
        input.Dispose(); // The describe process receives EOF on stdin.
        try
        {
            byte[] data = new byte[MaxOutputBytes + 1];
            int length = await ReadOutputAsync(output, data, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            int exitCode = await process.WaitForExitAsync().WaitAsync(deadline.Token).ConfigureAwait(false);
            if (exitCode != 0)
                throw new InvalidDataException($"The executable plugin registration probe exited with code {exitCode}.");
            return Parse(data.AsMemory(0, length));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new TimeoutException("The executable plugin registration probe did not finish in five seconds.");
        }
    }

    private static async Task<int> ReadOutputAsync(Stream output, byte[] data, CancellationToken cancellationToken)
    {
        int length = 0;
        while (length < data.Length)
        {
            int count = await output.ReadAsync(data.AsMemory(length), cancellationToken).ConfigureAwait(false);
            if (count == 0) return length;
            length += count;
        }
        throw new InvalidDataException($"The executable plugin registration response exceeds {MaxOutputBytes} bytes.");
    }

    internal static PluginAttribute Parse(ReadOnlyMemory<byte> data)
    {
        try
        {
            using var json = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 2, AllowDuplicateProperties = false });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Expected a plugin description object.");
            if (!root.TryGetProperty("permissions", out _))
            {
                string? Optional(string key) => root.TryGetProperty(key, out var value) ? value.GetString() : null;
                if (!root.TryGetProperty("apiVersion", out var api) || !api.TryGetInt32(out int version))
                    throw new InvalidDataException("Expected an SDK API version.");
                return new(ReadString(root, "id"))
                {
                    ApiVersion = version, Name = Optional("name"), Version = Optional("version"),
                    Author = Optional("author"), Description = Optional("description"), Website = Optional("website")
                };
            }
            if (root.EnumerateObject().Count() != 4 ||
                ReadString(root, "permissions") != PluginExecutable.DesktopPermission)
                throw new InvalidDataException("Expected an executable plugin description requesting desktop permissions.");
            return PluginExecutable.Describe(ReadString(root, "id"), ReadString(root, "name"),
                ReadString(root, "version"), PluginPermissions.Desktop);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("Expected a UTF-8 JSON executable plugin description.", e);
        }
    }

    private static string ReadString(JsonElement root, string property)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            throw new InvalidDataException($"Expected a string '{property}' in the executable plugin description.");
        return value.GetString()!;
    }
}
