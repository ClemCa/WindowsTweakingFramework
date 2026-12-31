using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

// Only the standard-user installer writes here. The runtime's LocalLow catalog
// records enable/disable preferences, never trusted keys, paths or permissions.
internal sealed record InstalledPlugin(Guid Build, string Id, string Name, string Version, string Format, int Api,
    bool Desktop, string Hash, string AuthorKey, string PluginKey, string PayloadHash,
    string? MarketplaceId = null, bool LocalApproval = false, string? Replaces = null, string? DisplaySource = null)
{
    internal void Validate(string id)
    {
        static bool Digest(string? value, int length) => value != null && value.Length == length && value.All(char.IsAsciiHexDigitLower);
        if (Build == Guid.Empty || Id != id || string.IsNullOrEmpty(Name) || !Digest(Hash, 64) ||
            !WindowsTweakingFramework.Framework.Supports(Api) ||
            Format is not ("exe" or "dll" or "mjs") && !(DisplaySource != null && Format is "js" or "cjs" or "ts") ||
            Desktop && Format == "mjs" ||
            DisplaySource != null && (!LocalApproval || Desktop || !Path.IsPathFullyQualified(DisplaySource) ||
                DisplaySource.StartsWith(@"\\") || !DisplaySource.EndsWith("." + Format, StringComparison.OrdinalIgnoreCase)) ||
            !Digest(PayloadHash, 128) ||
            MarketplaceId != null && (!ReleaseMetadata.ValidId(MarketplaceId) ||
                MarketplaceId != Id && !(LocalApproval && MarketplaceId.Split('.', 2)[1] == Id)) ||
            Replaces != null && (LocalApproval || !Id.EndsWith("." + Replaces, StringComparison.Ordinal)) ||
            (LocalApproval
                ? AuthorKey != "" || PluginKey != "" || !System.Version.TryParse(Version, out _) ||
                    !Regex.IsMatch(Id, @"\A[a-z0-9][a-z0-9._-]{0,127}\z") || Id.StartsWith("core.", StringComparison.Ordinal)
                : !ReleaseMetadata.ValidId(Id) || !ReleaseMetadata.ValidVersion(Version) ||
                    !Digest(AuthorKey, 128) || !Digest(PluginKey, 128)))
            throw new InvalidDataException("Invalid plugin installation record.");
    }
}

internal sealed class PluginStore(string directory)
{
    internal static readonly PluginStore Default = new(Path.Combine(WindowsStartup.Root, "Installed"));

    internal string Folder(Guid build) => Path.Combine(directory, build.ToString("N"));
    internal string Entry(InstalledPlugin plugin) => plugin.DisplaySource ?? Path.Combine(Folder(plugin.Build), "plugin." + plugin.Format);

    private string Record(string id)
    {
        if (!Regex.IsMatch(id, @"\A[a-z0-9][a-z0-9._-]{0,127}\z") || id.StartsWith("core.", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid plugin ID.");
        return Path.Combine(directory, $"plugin-{id}.json");
    }

    private InstalledPlugin? Read(string id, bool pending)
    {
        try
        {
            string path = Record(id) + (pending ? ".pending" : "");
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (pending && file.Length == 0) return null; // Still waiting for consent.
            var plugin = JsonSerializer.Deserialize<InstalledPlugin>(file)
                ?? throw new InvalidDataException("Missing installation record.");
            plugin.Validate(id);
            return plugin;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    internal InstalledPlugin? Current(string id) => Read(id, pending: false);

    internal HashSet<string> InstalledIds() => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory, "plugin-*.json")
            .Select(path => Path.GetFileNameWithoutExtension(path)["plugin-".Length..]).ToHashSet(StringComparer.Ordinal)
        : [];

    // A pre-marketplace ID can suggest a switch, never a signer or a grant.
    internal InstalledPlugin? Find(string id, string name, bool desktop)
    {
        if (Current(id) is { } exact) return exact;
        string suffix = id.Split('.', 2)[1];
        if (suffix.StartsWith("core.", StringComparison.Ordinal)) return null;
        var old = Current(suffix);
        return old is { LocalApproval: true } && old.Name == name && old.Desktop == desktop &&
            (old.MarketplaceId == null || old.MarketplaceId == id) ? old : null;
    }

    internal void Switch(InstalledPlugin current, string id, Action confirm)
    {
        string path = Record(current.Id);
        using var locked = Lock(path);
        using var target = current.Id == id ? null : Lock(Record(id));
        if (Find(id, current.Name, current.Desktop) != current)
            throw new IOException("Installation changed. Refresh Marketplace.");
        // Only the low-integrity runtime may open an old display path.
        using var file = current.DisplaySource == null ? Open(current) : null;
        var linked = current with { MarketplaceId = id };
        linked.Validate(current.Id);
        confirm();
        Write(path, linked);
    }

    private static FileStream Lock(string path) => new(path + ".pending", FileMode.CreateNew, FileAccess.Write,
        FileShare.Read, 4096, FileOptions.DeleteOnClose);

    internal InstalledPlugin Require(string id, Guid build)
    {
        if (Current(id) is { } current && current.Build == build) return current;
        if (Read(id, pending: true) is { } pending && pending.Build == build) return pending;
        throw new UnauthorizedAccessException("This plugin build has not been approved.");
    }

    internal FileStream Open(InstalledPlugin plugin)
    {
        if (plugin.DisplaySource != null && !WindowsTweakingFramework.LowIntegrityStorage.IsLowIntegrity())
            throw new UnauthorizedAccessException("Display sources require a low-integrity runtime.");
        var file = File.OpenRead(Entry(plugin));
        try
        {
            if (Convert.ToHexStringLower(SHA256.HashData(file)) != plugin.Hash)
                throw new UnauthorizedAccessException("Installed plugin changed. Register the signed release again.");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private static void Write(string path, InstalledPlugin plugin)
    {
        string temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, plugin);
                file.Flush(flushToDisk: true);
            }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    // Serialize the comparison, decision and activation across separate EXE
    // launches as well as the marketplace. Hold the candidate in a delete-on-close
    // file so even a terminated installer cannot leave a pending desktop grant.
    // The durable record only changes after the new build has started.
    internal async Task InstallAsync(InstalledPlugin next, Func<InstalledPlugin?, Task> review,
        Func<InstalledPlugin, Task> activate)
    {
        next.Validate(next.Id);
        string path = Record(next.Id);
        using var candidate = Lock(path);
        using var prior = next.Replaces == null ? null : Lock(Record(next.Replaces));
        var current = Current(next.Id);
        if (next.Replaces != null)
        {
            if (current != null || Find(next.Id, next.Name, next.Desktop) is not { LocalApproval: true } old ||
                old.Id != next.Replaces) throw new IOException("Installation changed. Refresh Marketplace.");
            current = old;
        }
        await review(current);
        JsonSerializer.Serialize(candidate, next);
        candidate.Flush();
        await activate(next);
        Write(path, next with { Replaces = null });
        if (next.Replaces != null)
        {
            try { File.Delete(Record(next.Replaces)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Program.Log("plugins", e.Message);
                return;
            }
        }
        if (current != null && current.DisplaySource == null) Discard(current.Build);
    }

    internal void Discard(Guid build)
    {
        try { Directory.Delete(Folder(build), true); }
        catch (DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Program.Log("plugins", e.Message); }
    }
}
