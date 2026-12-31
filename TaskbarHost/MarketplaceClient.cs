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
        if (!string.IsNullOrWhiteSpace(filter))
            return await ReadPageAsync(filter, page, size, store, token);

        // Keep the installed inventory on this machine. Scan until every
        // installation is accounted for and the requested page is filled.
        // Only retain the updates and the prefix of ordinary results we need.
        var remaining = store.InstalledIds();
        if (remaining.Count == 0) return await ReadPageAsync("", page, size, store, token);
        List<MarketplaceItem> updates = [], others = [];
        int end = page * size;
        int batch = 1;
        MarketplacePage result;
        do
        {
            result = await ReadPageAsync("", batch++, 100, store, token).ConfigureAwait(false);
            foreach (var item in result.Items)
            {
                if (item.LocalId != null) remaining.Remove(item.LocalId);
                if (item.HasUpdate) updates.Add(item);
                else if (others.Count < end) others.Add(item);
            }
        } while (result.HasNext && result.Items.Count != 0 && (remaining.Count > 0 || others.Count + updates.Count < end));
        return new(updates.Concat(others).Skip(end - size).Take(size).ToArray(), page, result.Total, end < result.Total);
    }

    private async Task<MarketplacePage> ReadPageAsync(string filter, int page, int size, PluginStore store, CancellationToken token)
    {
        var path = $"/plugin/list?api={Framework.ApiVersion}&per_page={size}&page={page}&filter={Uri.EscapeDataString(filter)}";
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin, path));
        var result = await ReadAsync<SearchResult>(request, token).ConfigureAwait(false);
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
            var current = store.Find(item.Id, item.Name, item.Permission == "desktop");
            bool same = current != null && item.Version == current.Version &&
                (current.LocalApproval || Matches(item, current));
            items.Add(new(item.Id, Text(item.Name), item.Version, item.Permission == "desktop",
                Text(item.Metadata.Description), item.Rating, item.RatingCount, current?.Version, same,
                current != null && current.MarketplaceId != item.Id, current?.Id, current?.LocalApproval == true));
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

    private static bool Matches(Item item, InstalledPlugin current) =>
        item.Sha512 == current.PayloadHash && item.AuthorKey == current.AuthorKey &&
        item.PluginKey == current.PluginKey && item.Api == current.Api &&
        item.Name == current.Name && (item.Permission == "desktop") == current.Desktop;

    // This changes only the source of future updates. No code or signing
    // identity is taken from listing metadata, even for an unsigned copy.
    internal async Task<bool> TrySwitchAsync(MarketplaceRequest release, PluginStore store,
        Func<PluginReview, CancellationToken, bool> confirm, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(origin,
            $"/plugin/get?id={release.Id}&version={release.Version}"));
        var item = await ReadAsync<Item>(request, token);
        if (item.Id != release.Id || item.Version != release.Version || item.Permission is not ("desktop" or "display"))
            throw new InvalidDataException("Unexpected marketplace release.");
        var current = store.Find(item.Id, item.Name, item.Permission == "desktop");
        if (current == null || current.MarketplaceId != null || current.Version != item.Version ||
            current.Api != item.Api || current.Name != item.Name || current.Desktop != (item.Permission == "desktop") ||
            !current.LocalApproval && !Matches(item, current)) return false;
        var review = new PluginReview($"Switch {current.Name} to Marketplace?",
            $"{current.Id} → {item.Id}   •   {item.Version}",
            $"Use @{item.Id.Split('.')[0]} for future updates.\n" +
            (current.LocalApproval ? "Your approved local copy will stay unsigned." : "Your signed copy matches this release.") +
            "\nNo download or restart is needed.", "Switch");
        store.Switch(current, item.Id, () =>
        {
            if (!confirm(review, token)) throw new OperationCanceledException("Switch cancelled.");
            token.ThrowIfCancellationRequested();
        });
        return true;
    }

    internal async Task InstallAsync(MarketplaceRequest release, CancellationToken token)
    {
        if (await TrySwitchAsync(release, PluginStore.Default, PluginInstaller.Default.Confirm, token)) return;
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
