using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

internal sealed record CoreRelease(string Version, string Arch, string Notes, long Size, string Sha256, string Download)
{
    private const string PublicKey = """
        -----BEGIN PUBLIC KEY-----
        MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEHPMvDecxOPlRVWjONgKcv0Kyb41D
        OqgiTvl4+vxirie/JjDgXbp0Q3i5nVT+ltx9iDe6ZP401dpwFYe0d6c/2A==
        -----END PUBLIC KEY-----
        """;
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = new("https://wtf.clemcastuff.com/"),
        Timeout = TimeSpan.FromSeconds(30)
    };

    internal static readonly Version Current = System.Version.Parse(
        System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(CoreRelease).Assembly.Location).FileVersion!);

    internal static async Task<CoreRelease?> LatestAsync(CancellationToken token, bool includeCurrent = false)
    {
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => "x64", Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException("No updates for this architecture.")
        };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"v1/releases/latest?arch={arch}");
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(1024 * 1024, token);
        byte[] body = await response.Content.ReadAsByteArrayAsync(token);
        byte[] signature = Convert.FromBase64String(response.Headers.GetValues("X-Manifest-Signature").Single());
        using var key = ECDsa.Create();
        key.ImportFromPem(PublicKey);
        return Verify(body, signature, key, arch, Current, includeCurrent);
    }

    internal static CoreRelease? Verify(byte[] body, byte[] signature, ECDsa key, string arch, Version current,
        bool includeCurrent = false)
    {
        if (!key.VerifyData(body, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new InvalidDataException("Invalid update signature.");
        var release = JsonSerializer.Deserialize<CoreRelease>(body, JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Missing release.");
        if (!System.Version.TryParse(release.Version, out var version) || version.Build < 0 ||
            version.ToString(3) != release.Version || release.Arch != arch || release.Notes == null ||
            release.Download != $"/v1/downloads/{release.Version}/{arch}" ||
            release.Size is <= 0 or > 512L * 1024 * 1024 || release.Sha256 is not { Length: 64 } ||
            !release.Sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid update metadata.");
        return version > current || (includeCurrent && release.Version == current.ToString(3)) ? release : null;
    }

    private async Task DownloadAsync(Action<int> progress, Func<ZipArchive, Task> extract, CancellationToken token)
    {
        using var response = await Client.GetAsync(Download, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        Directory.CreateDirectory(WindowsStartup.Root);
        string folder = Path.Combine(WindowsStartup.Root, Guid.NewGuid().ToString("N"));
        await using var zip = new FileStream(folder + ".zip", FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await using var source = await response.Content.ReadAsStreamAsync(token);
        await CopyVerifiedAsync(source, zip, progress, token);
        zip.Position = 0;
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        if (archive.Entries.Count > 4096 || archive.Entries.Sum(e => e.Length) > 1024L * 1024 * 1024)
            throw new InvalidDataException("Update exceeds installation limits.");
        await extract(archive);
    }

    internal Task DownloadCliAsync(string destination, CancellationToken token) =>
        DownloadAsync(_ => { }, archive => ExtractCliAsync(archive, destination, token), token);

    internal static Task ExtractCliAsync(ZipArchive archive, string destination, CancellationToken token)
    {
        if (archive.GetEntry("wtf.exe") is not { Length: > 0 } cli)
            throw new FileNotFoundException("This release does not include the CLI.");
        return cli.ExtractToFileAsync(destination, token);
    }

    internal async Task<string> InstallAsync(Action<int> progress, CancellationToken token)
    {
        string folder = Path.Combine(WindowsStartup.Root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await DownloadAsync(progress, archive => archive.ExtractToDirectoryAsync(folder, token), token);
            var actual = System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(folder, "TaskbarHost.dll"));
            if (new Version(actual.FileMajorPart, actual.FileMinorPart, actual.FileBuildPart).ToString() != Version ||
                !File.Exists(Path.Combine(folder, "TaskbarHost.exe")))
                throw new InvalidDataException("Unexpected host build.");
            return folder;
        }
        catch { Directory.Delete(folder, true); throw; }
    }

    internal async Task CopyVerifiedAsync(Stream source, Stream destination, Action<int> progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await source.ReadAsync(buffer, token)) > 0)
        {
            total += n;
            if (total > Size) throw new InvalidDataException("Update exceeds signed size.");
            hash.AppendData(buffer, 0, n);
            await destination.WriteAsync(buffer.AsMemory(0, n), token);
            progress((int)(total * 100 / Size));
        }
        if (total != Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Update download failed verification.");
    }
}
