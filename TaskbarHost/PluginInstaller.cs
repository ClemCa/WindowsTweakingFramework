using System.Security.Cryptography;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Hosting;

internal sealed class PluginInstaller(PluginStore store, Func<InstalledPlugin, Task> activate)
{
    internal sealed record DesktopApproval(string Id, string Name, string Version, string Publisher, string Source, string Hash);
    internal Func<PluginReview, CancellationToken, bool> Confirm { get; init; } = (review, token) => review.Show(token);
    internal Func<DesktopApproval, CancellationToken, bool> AllowDesktop { get; init; } = (plugin, token) =>
        HostDialog.Allow(plugin.Name, $"{plugin.Id}  •  {plugin.Version}", plugin.Publisher, plugin.Source, plugin.Hash, token);

    internal static PluginInstaller Default => new(PluginStore.Default, plugin =>
        PluginLauncher.ActivateAsync(plugin.Id, plugin.Build, WindowsStartup.InstalledHost));

    internal static byte[] Root() => PluginSignature.TrustedRoot(Environment.GetEnvironmentVariable("WTF_MARKETPLACE_ROOT")
        ?? Environment.GetEnvironmentVariable("WTF_MARKETPLACE_ROOT", EnvironmentVariableTarget.User));

    private static FileStream OpenLocal(string path)
    {
        path = Path.GetFullPath(path);
        if (path.StartsWith(@"\\") || path.Any(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new ArgumentException("Expected a local plugin path.");
        return File.OpenRead(path);
    }

    internal async Task RegisterAsync(string path)
    {
        using var source = OpenLocal(path);
        var format = Path.GetExtension(source.Name).TrimStart('.').ToLowerInvariant();
        await InstallAsync(source, Root(), source.Name, format, MarketplaceClient.Configured, null, default);
    }

    // This is a one-shot launch from an explicit command. Never write a grant,
    // update signer history, or send an unsigned build to the runtime.
    internal async Task DebugDesktopAsync(string path, Func<string, Task> run)
    {
        using var source = OpenLocal(path);
        var format = Path.GetExtension(source.Name).TrimStart('.').ToLowerInvariant();
        if (format is not ("exe" or "dll") || source.Length is <= 0 or > PluginSignature.MaxFile)
            throw new InvalidDataException("Expected a development desktop DLL or executable.");
        var build = Guid.NewGuid();
        try
        {
            string entry = await StageAsync(source, build, format, source.Length, default);
            using var file = File.OpenRead(entry);
            var declaration = entry.EndsWith(".dll", StringComparison.Ordinal) ? PluginDeclaration.Read(entry) : await ProbeAsync(entry);
            DesktopBuild.Validate(declaration);
            if (store.Current(declaration.Id) != null)
                throw new UnauthorizedAccessException("Use a separate ID to debug an installed plugin.");
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file));
            if (!AllowDesktop(new(declaration.Id, declaration.Name ?? declaration.Id, declaration.Version ?? "1.0",
                "Unverified development build • Run once", source.Name, hash), default))
                throw new OperationCanceledException("Desktop access declined.");
            await run(entry);
        }
        finally { store.Discard(build); }
    }

    private async Task<string> StageAsync(Stream source, Guid build, string format, long payloadSize, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var folder = Directory.CreateDirectory(store.Folder(build)).FullName;
        var dll = Path.Combine(folder, "plugin.dll");
        if (format == "exe" && PluginBundle.Extract(source, payloadSize, dll)) return dll;
        source.Position = 0;
        var path = Path.Combine(folder, "plugin." + format);
        await using var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous);
        await source.CopyToAsync(target, token);
        return path;
    }

    internal async Task InstallAsync(Stream source, byte[] root, string label, string? format,
        MarketplaceClient? client, MarketplaceRequest? requested, CancellationToken token)
    {
        var verified = PluginSignature.Verify(source, root, DateTime.UtcNow);
        var m = verified.Metadata;
        if (format != null && m.Format != format)
            throw new InvalidDataException("File extension disagrees with the signed plugin format.");
        if (requested != null && (requested.Id != m.Id || requested.Version != m.Version || client == null))
            throw new InvalidDataException("The download does not match the selected release.");
        if (client != null) await client.CheckAsync(verified, token);
        var build = Guid.NewGuid();
        try
        {
            string path = await StageAsync(source, build, m.Format, verified.PayloadSize, token);
            format = Path.GetExtension(path)[1..];
            using var file = File.OpenRead(path);
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, token));
            PluginAttribute? declaration = format == "dll" ? PluginDeclaration.Read(path) : null;
            if (declaration != null) m.Match(declaration);
            var old = store.Find(m.Id, m.Name, m.Desktop);
            var plugin = new InstalledPlugin(build, m.Id, m.Name, m.Version, format, m.Api, m.Desktop,
                hash, verified.AuthorKey, verified.PluginKey, m.Sha512, requested?.Id,
                Replaces: old != null && old.Id != m.Id ? old.Id : null);
            await store.InstallAsync(plugin, async current =>
            {
                if (PluginReview.For(current, plugin, requested != null) is { } review && !Confirm(review, token))
                    throw new OperationCanceledException("Installation cancelled.");
                token.ThrowIfCancellationRequested();
                if (!plugin.Desktop) return;
                // Independent desktop EXEs are first probed at low integrity,
                // after the signer review. Display probes run in the runtime.
                declaration ??= await ProbeAsync(path);
                DesktopBuild.Validate(declaration);
                m.Match(declaration);
                if (current is not { Desktop: true } || current.Hash != hash || current.AuthorKey != plugin.AuthorKey ||
                    current.PluginKey != plugin.PluginKey || current.PayloadHash != plugin.PayloadHash)
                {
                    if (!AllowDesktop(new(m.Id, m.Name, m.Version, $"{m.Author} (verified)", label, hash), token))
                        throw new OperationCanceledException("Desktop access declined.");
                }
                token.ThrowIfCancellationRequested();
            }, activate);
        }
        catch { store.Discard(build); throw; }
    }

    private static Task<PluginAttribute> ProbeAsync(string path) =>
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ? ExecutableProbe.ReadAsync(path) :
            throw new PlatformNotSupportedException();
}
