using System.Text.Json;

namespace WindowsTaskbarFramework.Core;

/// <summary>One JSON document per plugin, shared across its screens. A missing file uses the supplied default.</summary>
public static class LocalSettings
{
    private static string PathFor(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Length > 160 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Expected a plugin ID containing letters, digits, dots, hyphens or underscores.", nameof(id));
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WindowsTaskbarFramework", $"settings-{id}.json");
    }

    public static async Task<T> ReadAsync<T>(string id, T fallback, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            await using var file = new FileStream(PathFor(id), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
            return await JsonSerializer.DeserializeAsync<T>(file, cancellationToken: token).ConfigureAwait(false) ?? fallback;
        }
        catch (FileNotFoundException) { return fallback; }
        catch (DirectoryNotFoundException) { return fallback; }
    }

    public static async Task WriteAsync<T>(string id, T value, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var path = PathFor(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.Asynchronous))
                await JsonSerializer.SerializeAsync(file, value, cancellationToken: token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
