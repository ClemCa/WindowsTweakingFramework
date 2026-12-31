using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using WindowsTweakingFramework;

// The runtime may request a specific release. It cannot supply a URL, a
// download path, a trust anchor or an approval decision to the supervisor.
internal sealed record MarketplaceRequest(string Id, string Version)
{
    internal static MarketplaceRequest Parse(string text)
    {
        if (text.Split(':') is not [var id, var version] || !ReleaseMetadata.ValidId(id) ||
            !ReleaseMetadata.ValidVersion(version))
            throw new InvalidDataException("Invalid marketplace selection.");
        return new(id, version);
    }
}

internal sealed class MarketplaceClient
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, AllowDuplicateProperties = false
    };
    private readonly HttpClient client;
    private readonly Uri origin;

    // Local files stay offline unless the user configured a revocation endpoint.
    // Browsing and installing from Marketplace always use an online client.
    internal static MarketplaceClient? Configured =>
        Environment.GetEnvironmentVariable("WTF_MARKETPLACE_URL") is { Length: > 0 } url ? new(url) : null;
    internal static MarketplaceClient Required => Configured ?? new();

    internal MarketplaceClient(string? url = null, HttpClient? client = null)
    {
        if (url == null)
        {
            using var reader = new StreamReader(typeof(MarketplaceClient).Assembly.GetManifestResourceStream("MarketplaceOrigin")!);
            url = reader.ReadToEnd().Trim();
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.UserInfo != "" ||
            (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.Host is "127.0.0.1" or "localhost" or "[::1]")) ||
            url != uri.GetLeftPart(UriPartial.Authority) && url != uri.GetLeftPart(UriPartial.Authority) + "/")
            throw new InvalidOperationException("Expected an HTTPS marketplace origin without a path.");
        origin = uri;
        this.client = client ?? Http;
    }

    private sealed record Listing(string Description);
    private sealed record Item(string Id, string Name, string Version, string Permission, int Api, Listing Metadata,
        double Rating, long RatingCount, string AuthorKey, string PluginKey, string Sha512);
    private sealed record SearchResult(Item[] Items, int Page, int PerPage, int Total);
    private sealed record Status(bool Valid, string Author, bool? Revoked);

    private async Task<T> ReadAsync<T>(HttpRequestMessage request, CancellationToken token) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(256 * 1024, timeout.Token);
        return JsonSerializer.Deserialize<T>(await response.Content.ReadAsByteArrayAsync(timeout.Token), Json)
            ?? throw new InvalidDataException("Empty marketplace response.");
    }

    internal async Task CheckAsync(VerifiedPlugin release, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(origin, "/author/verify"))
            { Content = JsonContent.Create(release.Proof, options: Json) };
        var status = await ReadAsync<Status>(request, token);
        if (status.Revoked != false || !status.Valid || status.Author != release.Metadata.Author)
            throw new UnauthorizedAccessException("The marketplace rejected this author key or delegation.");
    }

    internal async Task<MarketplacePage> SearchAsync(string filter, int page, PluginStore store, CancellationToken token)
    {
        const int size = 20;
        if (page is < 1 or > 1_000_000 || filter.Length > 256) throw new ArgumentOutOfRangeException();
        var path = $"/plugin/list?api={Framework.ApiVersion}&per_page={size}&page={page}&filter={Uri.EscapeDataString(filter)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
        var result = await ReadAsync<SearchResult>(request, token);
        if (result.Page != page || result.PerPage != size || result.Total < 0 || result.Items == null || result.Items.Length > size)
            throw new InvalidDataException("Invalid marketplace page.");
        List<MarketplaceItem> items = [];
        foreach (var item in result.Items)
        {
            if (!ReleaseMetadata.ValidId(item.Id) || !ReleaseMetadata.ValidVersion(item.Version) ||
                !Framework.Supports(item.Api) || item.Permission is not ("desktop" or "display") ||
                item.Name is not { Length: > 0 and <= 64 } || item.Metadata?.Description is not { Length: <= 512 })
                throw new InvalidDataException("Invalid marketplace listing.");
            // A local release can share the published version number but have
            // different contents or keys. Keep the review action available.
            var current = store.Current(item.Id);
            bool same = current != null && item.Version == current.Version && item.Sha512 == current.PayloadHash &&
                item.AuthorKey == current.AuthorKey && item.PluginKey == current.PluginKey &&
                item.Name == current.Name && (item.Permission == "desktop") == current.Desktop;
            items.Add(new(item.Id, Text(item.Name), item.Version, item.Permission == "desktop",
                Text(item.Metadata.Description), item.Rating, item.RatingCount, current?.Version, same));
        }
        return new(items, page, result.Total, page * size < result.Total);

        static string Text(string value) => string.Concat(value.Select(c =>
            char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? ' ' : c));
    }

    internal async Task DownloadAsync(MarketplaceRequest release, Stream output, Action<int> progress, CancellationToken token)
    {
        var path = $"/plugin/download?id={Uri.EscapeDataString(release.Id)}&version={Uri.EscapeDataString(release.Version)}";
        using var response = await client.GetAsync(new Uri(origin, path), HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength is not long length ||
            length is <= 0 or > PluginSignature.MaxFile)
            throw new InvalidDataException("The selected release is unavailable or too large.");
        await using var source = await response.Content.ReadAsStreamAsync(token);
        byte[] buffer = new byte[81920];
        long total = 0;
        int n;
        while ((n = await source.ReadAsync(buffer, token)) > 0)
        {
            total += n;
            if (total > length) throw new InvalidDataException("Unexpected download size.");
            await output.WriteAsync(buffer.AsMemory(0, n), token);
            progress((int)(total * 100 / length));
        }
        if (total != length) throw new EndOfStreamException("Incomplete plugin download.");
    }

    internal async Task InstallAsync(MarketplaceRequest release, CancellationToken token)
    {
        var root = PluginInstaller.Root();
        Directory.CreateDirectory(WindowsStartup.Root);
        await using var download = new FileStream(Path.Combine(WindowsStartup.Root, $"{Guid.NewGuid():N}.download"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var dialog = new HostDialog("Downloading plugin", $"{release.Id}   •   {release.Version}", "Cancel");
        var task = DownloadAsync(release, download, dialog.Report, timeout.Token);
        bool completed = false;
        try { completed = dialog.Show(timeout.Token, task); }
        finally
        {
            if (!completed) timeout.Cancel();
            await task;
        }
        if (!completed) throw new OperationCanceledException("Download cancelled.");
        await PluginInstaller.Default.InstallAsync(download, root, origin.Host, null, this, release, token);
    }
}
