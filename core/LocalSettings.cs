using System.Text.Json;

namespace WindowsTweakingFramework;

internal static class LocalSettings
{
    internal static readonly LocalSettingsStore Store = LocalSettingsStore.ForCurrentProcess();

    internal static string DirectoryPath => Store.DirectoryPath;
}

internal sealed class LocalSettingsStore(string directoryPath, string? fallbackDirectoryPath = null)
{
    internal string DirectoryPath { get; } = directoryPath;

    internal static LocalSettingsStore ForCurrentProcess()
    {
        string normal = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WindowsTweakingFramework");
        return LowIntegrityStorage.IsLowIntegrity()
            ? new(Path.Combine(LowIntegrityStorage.LocalAppDataLow(), "WindowsTweakingFramework"), normal)
            : new(normal);
    }

    private static string PathFor(string directory, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (id.Length > 160 || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Expected a plugin ID containing letters, digits, dots, hyphens or underscores.", nameof(id));
        return Path.Combine(directory, $"settings-{id}.json");
    }

    internal async Task<T> ReadAsync<T>(string id, T fallback, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string path = PathFor(DirectoryPath, id);
        try
        {
            return await ReadFileAsync(path, fallback, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        if (fallbackDirectoryPath == null) return fallback;
        try { return await ReadFileAsync(PathFor(fallbackDirectoryPath, id), fallback, token).ConfigureAwait(false); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
        { return fallback; }
    }

    private static async Task<T> ReadFileAsync<T>(string path, T fallback, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 4096, FileOptions.Asynchronous);
        return await JsonSerializer.DeserializeAsync<T>(file, cancellationToken: token).ConfigureAwait(false) ?? fallback;
    }

    internal async Task WriteAsync<T>(string id, T value, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var path = PathFor(DirectoryPath, id);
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
