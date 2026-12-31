using System.Security.Cryptography;
using System.Text.Json;
using WindowsTweakingFramework;

// Old display paths are untrusted. Only the low-integrity runtime reads them.
// The supervisor pins the reviewed path and digest, never launches or copies
// the source, and cannot grant desktop permissions through this request.
internal sealed record PreviousDisplay(string Id, string Source, string Hash, string Digest, string Name, string Version, int Api)
{
    internal static async Task<PreviousDisplay> DescribeAsync(string id, string source)
    {
        Catalog.ValidateEntry(source);
        using var file = File.OpenRead(source);
        if (file.Length is <= 0 or > PluginSignature.MaxFile) throw new InvalidDataException("Invalid display plugin size.");
        var metadata = source.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? PluginDeclaration.Read(source) : null;
        if (metadata != null && (metadata.Id != id || metadata.Permissions != PluginPermissions.None))
            throw new InvalidDataException("Unexpected display plugin declaration.");
        var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
        file.Position = 0;
        return new(id, source, hash, Convert.ToHexStringLower(await SHA512.HashDataAsync(file)),
            metadata?.Name ?? id, metadata?.Version ?? "0.0", metadata?.ApiVersion ?? Framework.ApiVersion);
    }

    internal static async Task<string> ReviewAsync(string json, PluginStore store,
        Func<PluginReview, CancellationToken, bool> confirm, CancellationToken token)
    {
        var item = JsonSerializer.Deserialize<PreviousDisplay>(json) ?? throw new InvalidDataException();
        if (item.Source is not { Length: > 0 and <= 240 } || item.Name is not { Length: > 0 and <= 80 } ||
            (item.Name + item.Source).Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new InvalidDataException("Invalid previous plugin details.");
        string format = Path.GetExtension(item.Source).TrimStart('.').ToLowerInvariant();
        var local = new InstalledPlugin(Guid.NewGuid(), item.Id, item.Name, item.Version, format, item.Api,
            false, item.Hash, "", "", item.Digest, LocalApproval: true, DisplaySource: item.Source);
        local.Validate(item.Id);
        if (store.Current(item.Id) != null) return "accepted";
        var review = new PluginReview($"Keep {item.Name}?", $"{item.Id}   •   Display",
            $"Unsigned plugin from a previous installation. Only keep files you recognize. Runs at low integrity.\n" +
            $"SHA-256: {item.Hash[..32]}…\n{item.Source}", "Keep plugin");
        if (!confirm(review, token)) return "declined";
        token.ThrowIfCancellationRequested();
        await store.InstallAsync(local, current => current == null ? Task.CompletedTask :
            throw new IOException("This plugin was already installed."), _ => Task.CompletedTask);
        return "accepted";
    }
}
