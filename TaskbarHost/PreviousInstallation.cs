using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Hosting;

// 1.0 stored desktop grants in HKCU and copied the approved entry into
// App/Plugins/<guid>. Never open a path supplied by the low-integrity catalog.
internal sealed class PreviousInstallation(string directory, PluginStore store,
    Func<Guid, PreviousInstallation.Grant?> grant, Func<IEnumerable<Guid>> builds, Action<Guid> forget)
{
    internal sealed record Grant(string Id, string Name, string Hash, bool Executable);

    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    internal static async Task<string> ReviewAsync(string id, Guid build, CancellationToken token)
    {
        using var keys = Registry.CurrentUser.OpenSubKey(@"Software\WindowsTweakingFramework\DesktopPlugins", writable: true);
        var old = new PreviousInstallation(Path.Combine(WindowsStartup.Root, "Plugins"), PluginStore.Default,
            key => keys?.GetValue(key.ToString("N")) is string value ? JsonSerializer.Deserialize<Grant>(value) : null,
            () => (keys?.GetValueNames() ?? []).Where(s => Guid.TryParseExact(s, "N", out _)).Select(Guid.Parse),
            key => keys?.DeleteValue(key.ToString("N"), false));
        return await old.ImportAsync(id, build, PluginInstaller.Default.Confirm, token) ? "accepted" : "declined";
    }

    private string Folder(Guid build) => Path.Combine(directory, build.ToString("N"));

    private static void CheckPath(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("A previous installation cannot be a link.");
    }

    private FileStream Open(Guid build, Grant approved)
    {
        CheckPath(directory);
        CheckPath(Folder(build));
        var path = Path.Combine(Folder(build), approved.Executable ? "plugin.exe" : "plugin.dll");
        CheckPath(path);
        var file = File.OpenRead(path);
        try
        {
            if (file.Length is <= 0 or > PluginSignature.MaxFile ||
                Convert.ToHexString(SHA256.HashData(file)) != approved.Hash)
                throw new UnauthorizedAccessException("The previously approved file has changed.");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal async Task<bool> ImportAsync(string id, Guid build, Func<PluginReview, CancellationToken, bool> confirm,
        CancellationToken token)
    {
        if (store.Current(id) != null) return true;
        if (grant(build) is not { } approved || approved.Id != id)
            throw new UnauthorizedAccessException("No matching previous desktop approval.");
        using var source = Open(build, approved);
        var copy = Guid.NewGuid();
        string format = approved.Executable ? "exe" : "dll";
        string target = Path.Combine(Directory.CreateDirectory(store.Folder(copy)).FullName, "plugin." + format);
        try
        {
            await using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await source.CopyToAsync(output, token);
            var metadata = approved.Executable
                ? OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) ? await ExecutableProbe.ReadAsync(target) :
                    throw new PlatformNotSupportedException()
                : PluginDeclaration.Read(target);
            DesktopBuild.Validate(metadata);
            if (metadata.Id != id || (metadata.Name ?? id) != approved.Name)
                throw new InvalidDataException("The plugin does not match its previous approval.");
            using var file = File.OpenRead(target);
            var plugin = new InstalledPlugin(copy, id, approved.Name, metadata.Version ?? "1.0", format,
                metadata.ApiVersion, true, approved.Hash.ToLowerInvariant(), "", "",
                Convert.ToHexStringLower(SHA512.HashData(file)), LocalApproval: true);
            var review = new PluginReview($"Keep {plugin.Name}?", $"{id}   •   {plugin.Version}   •   Desktop",
                "This unsigned local plugin matches your previous approval. It can run with your Windows account permissions.\n" +
                "Keep it to restore this build and remove older managed copies. Declining leaves it disabled.", "Keep plugin");
            if (!confirm(review, token))
            {
                file.Dispose();
                store.Discard(copy);
                return false;
            }
            token.ThrowIfCancellationRequested();
            await store.InstallAsync(plugin, current => current == null ? Task.CompletedTask :
                throw new IOException("This plugin was already installed."), _ => Task.CompletedTask);
        }
        catch { store.Discard(copy); throw; }
        source.Dispose();
        // Remove only verified entries for this ID. Preserve user data, other
        // plugins, unknown files, and folders outside the old managed store.
        foreach (var key in builds().ToArray())
        {
            try
            {
                if (grant(key) is not { } previous || previous.Id != id) continue;
                string path;
                using (var old = Open(key, previous)) path = old.Name;
                File.Delete(path);
                forget(key);
                if (!Directory.EnumerateFileSystemEntries(Folder(key)).Any()) Directory.Delete(Folder(key));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            { Program.Log("plugins", e.Message); }
        }
        return true;
    }
}
