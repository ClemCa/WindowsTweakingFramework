using System.Net;
using System.Net.Http.Json;
using TemporaryDirectory = WindowsTweakingFramework.Tests.ModuleTests.TemporaryDirectory;

namespace WindowsTweakingFramework.Tests;

public class PluginInstallationTests
{
    private sealed class ReleaseFactAttribute : FactAttribute
    {
        public ReleaseFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("WTF_TEST_RELEASES") == null)
                Skip = "Run bun test src/marketplace.test.ts in cli/ to provision the disposable CA, server and plugins.";
        }
    }

    [ReleaseFact]
    public async Task CliSignedReleasesUseTheSameSignerHistoryForFilesAndMarketplaceDownloads()
    {
        var fixtures = Environment.GetEnvironmentVariable("WTF_TEST_RELEASES")!;
        var client = MarketplaceClient.Required;
        var root = PluginInstaller.Root();
        using var temp = new TemporaryDirectory();
        var store = new PluginStore(Path.Combine(temp.Path, "installed"));
        var settings = new LocalSettingsStore(Path.Combine(temp.Path, "profile"));
        List<PluginReview> reviews = [];
        List<string> permissions = [];
        bool accept = true, allow = false, fail = false;
        var release = new MarketplaceRequest("sample.sun", "1.2.3");
        var errors = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        await using var screen = new ScreenFixture();
        await using var catalog = new Catalog((_, e) => errors.Enqueue(e), settings, installed: store);
        await catalog.AttachAsync(screen.Screen);
        var installer = new PluginInstaller(store, async plugin =>
        {
            Assert.Equal(plugin, store.Require(plugin.Id, plugin.Build));
            using var file = store.Open(plugin);
            if (fail) throw new IOException("Simulated failure");
            // The test never starts a supervisor or an approved desktop process.
            if (!plugin.Desktop) await catalog.SerializeAsync(() => catalog.ActivateAsync(plugin.Id, plugin.Build));
        })
        {
            Confirm = (review, _) => { reviews.Add(review); return accept; },
            AllowDesktop = (p, _) => { permissions.Add(p.Id); return allow; }
        };
        Task Register(string file) => installer.RegisterAsync(Path.Combine(fixtures, file));
        async Task FromMarketplace(Stream data, MarketplaceRequest choice)
        {
            await installer.InstallAsync(data, root, "test", null, client, choice, default);
        }

        var page = await client.SearchAsync("Sample.", 1, store, default);
        Assert.Equal(4, page.Total);
        Assert.False(page.HasNext);
        Assert.All(page.Items, i => Assert.Null(i.InstalledVersion));
        Assert.True(page.Items.Single(i => i.Id == "sample.clock").Desktop);
        Assert.Empty((await client.SearchAsync("rain & clock", 1, store, default)).Items);
        using var bundle = new MemoryStream();
        int percent = 0;
        await client.DownloadAsync(release, bundle, p => percent = p, default);
        Assert.Equal(100, percent);
        Assert.True(bundle.ToArray().AsSpan().SequenceEqual(File.ReadAllBytes(
            Path.Combine(fixtures, "Sun", "dist", "signed", "sample.sun.exe"))));
        Assert.Throws<InvalidDataException>(() => PluginSignature.Verify(bundle, root, DateTime.UtcNow.AddYears(2)));
        var wrong = PluginSignature.TrustedRoot(Path.Combine(fixtures, "unrelated", "root.pem"));
        Assert.Throws<InvalidDataException>(() => PluginSignature.Verify(bundle, wrong, DateTime.UtcNow));
        await Assert.ThrowsAsync<InvalidDataException>(() => FromMarketplace(bundle, release with { Version = "2.0.0" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => FromMarketplace(bundle, release with { Id = "sample.other" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => Register("changed.mjs"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Register("changed.exe"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Register("Sun/dist/sample.sun.exe"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Register("mismatch.exe"));
        Assert.Empty(reviews);
        Assert.Empty(permissions);
        Assert.Null(store.Current(release.Id));

        // Offline registration has no marketplace status check. It still
        // verifies the complete file with the same independent root.
        var offline = new PluginStore(Path.Combine(temp.Path, "offline"));
        var local = new PluginInstaller(offline, plugin =>
        {
            using var file = offline.Open(plugin);
            return Task.CompletedTask;
        }) { Confirm = (_, _) => throw new Exception("Unexpected initial key change") };
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            local.InstallAsync(bundle, wrong, "file", "exe", null, null, default));
        Assert.Null(offline.Current(release.Id));
        await local.InstallAsync(bundle, root, "file", "exe", null, null, default);
        var localSun = offline.Current(release.Id)!;
        var beforeSwitch = Assert.Single((await client.SearchAsync("sun", 1, offline, default)).Items);
        Assert.True(beforeSwitch.SwitchProvider);
        Assert.True(await client.TrySwitchAsync(release, offline, (prompt, _) => prompt.Accept == "Switch", default));
        Assert.Equal(localSun with { MarketplaceId = release.Id }, offline.Current(release.Id));
        Assert.False(Assert.Single((await client.SearchAsync("sun", 1, offline, default)).Items).SwitchProvider);

        await FromMarketplace(bundle, release);
        Assert.Equal("Install Sun?", Assert.Single(reviews).Heading);
        var installed = store.Current(release.Id)!;
        Assert.Equal("dll", installed.Format);
        Assert.Equal(offline.Current(release.Id)!.AuthorKey, installed.AuthorKey);
        Assert.Equal(offline.Current(release.Id)!.PluginKey, installed.PluginKey);
        Assert.Equal(offline.Current(release.Id)!.Hash, installed.Hash);
        Assert.Equal(release.Id, PluginDeclaration.Read(store.Entry(installed)).Id);
        Assert.Equal(release.Version, Assert.Single((await client.SearchAsync("sun", 1, store, default)).Items).InstalledVersion);
        Assert.True((await ((IPluginManagement)catalog).ListAsync()).Single(p => p.Id == release.Id).Enabled);

        // A bundled EXE registers its original path. Compare public keys by ID,
        // even when the file is renamed, the certificate renewed or the UI closed.
        reviews.Clear();
        await Register("same.exe");
        await Register("Rain/dist/signed/sample.rain.mjs");
        var rain = store.Current("sample.rain")!;
        await Register("renewed.mjs");
        Assert.Equal(rain.AuthorKey, store.Current("sample.rain")!.AuthorKey);
        await Register("Gauge/dist/signed/sample.gauge.exe");
        Assert.Empty(reviews);
        Assert.Empty(permissions);
        var baseline = store.Current(release.Id)!;
        Assert.Equal("2.0.0", baseline.Version);
        Assert.Equal(installed.AuthorKey, baseline.AuthorKey);
        Assert.Equal(installed.PluginKey, baseline.PluginKey);
        Assert.False(Directory.Exists(store.Folder(installed.Build)));
        Assert.Empty(errors);
        var activationError = await Record.ExceptionAsync(() => Register("broken.mjs"));
        Assert.True(activationError is OperationCanceledException or InvalidOperationException, activationError?.ToString());
        Assert.Equal(baseline, store.Current(release.Id));
        Assert.True((await ((IPluginManagement)catalog).ListAsync()).Single(p => p.Id == release.Id).Enabled);
        Assert.Empty(reviews);
        Assert.All(errors, e => Assert.Contains("fixture initialization failed", e.Message));
        errors.Clear();
        accept = false;
        foreach (var (file, author, plugin) in new[] {
            ("author.exe", true, false), ("plugin.exe", false, true), ("both.exe", true, true) })
        {
            reviews.Clear();
            await Assert.ThrowsAsync<OperationCanceledException>(() => Register(file));
            var warning = Assert.Single(reviews);
            Assert.Contains("changed", warning.Heading);
            Assert.Equal(author, warning.Details.Contains("Author key"));
            Assert.Equal(plugin, warning.Details.Contains("Plugin key"));
            if (author) Assert.Contains(baseline.AuthorKey![..32], warning.Details);
            if (plugin) Assert.Contains(baseline.PluginKey![..32], warning.Details);
            Assert.Equal(baseline, store.Current(release.Id));
        }
        accept = true;
        fail = true;
        await Assert.ThrowsAsync<IOException>(() => Register("both.exe"));
        Assert.Equal(baseline, store.Current(release.Id));
        fail = false;
        reviews.Clear();
        await Register("both.exe");
        var changed = store.Current(release.Id)!;
        var review = Assert.Single(reviews);
        Assert.Contains(changed.AuthorKey![..32], review.Details);
        Assert.Contains(changed.PluginKey![..32], review.Details);
        accept = false;
        reviews.Clear();
        await Assert.ThrowsAsync<OperationCanceledException>(() => FromMarketplace(bundle, release));
        var reverse = Assert.Single(reviews);
        Assert.Contains("Author and plugin signing keys changed", reverse.Heading);
        Assert.Contains("older", reverse.Details);
        Assert.Equal(changed, store.Current(release.Id));

        const string clock = "Clock/dist/signed/sample.clock.dll";
        string debug = Path.Combine(fixtures, "Clock", "dist", "sample.clock.dll");
        await CheckPreviousInstallation(temp.Path, debug);
        int debugLaunches = 0;
        Task Debug(string entry)
        {
            Assert.NotEqual(debug, entry);
            Assert.Equal("sample.clock", PluginDeclaration.Read(entry).Id);
            Assert.Null(store.Current("sample.clock"));
            ++debugLaunches;
            return Task.CompletedTask;
        }
        await Assert.ThrowsAsync<OperationCanceledException>(() => installer.DebugDesktopAsync(debug, Debug));
        allow = true;
        await installer.DebugDesktopAsync(debug, Debug);
        Assert.Equal(1, debugLaunches);
        Assert.Null(store.Current("sample.clock"));
        Assert.Equal(["sample.clock", "sample.clock"], permissions);
        permissions.Clear();
        allow = false;
        await Assert.ThrowsAsync<OperationCanceledException>(() => Register(clock));
        Assert.Null(store.Current("sample.clock"));
        allow = true;
        await Register(clock);
        await Register(clock);
        Assert.Equal(["sample.clock", "sample.clock"], permissions);
        Assert.True(store.Current("sample.clock")!.Desktop);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => installer.DebugDesktopAsync(debug, Debug));
        Assert.Equal(1, debugLaunches);
        Assert.Empty(errors);
        Assert.Equal(4, Directory.GetDirectories(Path.Combine(temp.Path, "installed")).Length);
    }

    private static async Task CheckPreviousInstallation(string root, string source)
    {
        string directory = Path.Combine(root, "Plugins");
        var store = new PluginStore(Path.Combine(root, "imported"));
        var approvals = new Dictionary<Guid, PreviousInstallation.Grant>();
        var migration = new PreviousInstallation(directory, store, id => approvals.GetValueOrDefault(id),
            () => approvals.Keys, key => approvals.Remove(key));
        string Folder(Guid build) => Path.Combine(directory, build.ToString("N"));
        Guid Copy(string id)
        {
            var key = Guid.NewGuid();
            Directory.CreateDirectory(Folder(key));
            string path = Path.Combine(Folder(key), "plugin.dll");
            File.Copy(source, path);
            approvals.Add(key, new(id, "Clock", Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))), false));
            return key;
        }
        const string clock = "sample.clock";
        var current = Copy(clock);
        var previous = Copy(clock);
        var changed = Copy(clock);
        var unrelated = Copy("other.plugin");
        File.AppendAllText(Path.Combine(Folder(changed), "plugin.dll"), "modified");
        File.WriteAllText(Path.Combine(Folder(previous), "user.txt"), "preserve");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            migration.ImportAsync(clock, changed, (_, _) => throw new Exception("Unexpected prompt"), default));
        Assert.False(await migration.ImportAsync(clock, current, (_, _) => false, default));
        Assert.Null(store.Current(clock));
        Assert.True(File.Exists(Path.Combine(Folder(current), "plugin.dll")));
        Assert.True(await migration.ImportAsync(clock, current, (p, _) => p.Accept == "Keep plugin", default));
        var kept = store.Current(clock)!;
        Assert.True(kept.LocalApproval);
        Assert.True(kept.Desktop);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(store.Entry(kept)));
        Assert.False(Directory.Exists(Folder(current)));
        Assert.False(File.Exists(Path.Combine(Folder(previous), "plugin.dll")));
        Assert.True(File.Exists(Path.Combine(Folder(previous), "user.txt")));
        Assert.True(File.Exists(Path.Combine(Folder(changed), "plugin.dll")));
        Assert.True(File.Exists(Path.Combine(Folder(unrelated), "plugin.dll")));
        Assert.True(File.Exists(source));
        Assert.Equal(2, approvals.Count);
    }

    [Fact]
    public async Task SwitchKeepsAnApprovedLocalBuildAndUsesThePreviousIdUntilUpdate()
    {
        using var temp = new TemporaryDirectory();
        var store = new PluginStore(temp.Path);
        var local = Release() with { Id = "weather", LocalApproval = true, AuthorKey = "", PluginKey = "",
            Hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("local"u8)) };
        Directory.CreateDirectory(store.Folder(local.Build));
        File.WriteAllText(store.Entry(local), "local");
        await store.InstallAsync(local, _ => Task.CompletedTask, _ => Task.CompletedTask);
        const string id = "sample.weather";
        Assert.Null(store.Find(id, "Other", false));
        Assert.Null(store.Find(id, "Weather", true));
        var request = new MarketplaceRequest(id, local.Version);
        var client = new MarketplaceClient(client: new HttpClient(new ListingOnly()));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            client.TrySwitchAsync(request, store, (_, _) => false, default));
        Assert.Equal(local, store.Current(local.Id));
        Assert.True(await client.TrySwitchAsync(request, store, (review, _) =>
            review.Identity.Contains("weather → sample.weather") && review.Details.Contains("unsigned"), default));
        var linked = store.Find(id, "Weather", false)!;
        Assert.Equal(local with { MarketplaceId = id }, linked);
        Assert.Null(store.Find("other.weather", "Weather", false));
        Assert.Equal("local", File.ReadAllText(store.Entry(linked)));
        var next = Release() with { Version = "2.0.0", MarketplaceId = id, Replaces = local.Id };
        await Assert.ThrowsAsync<IOException>(() => store.InstallAsync(next, _ => Task.CompletedTask,
            _ => throw new IOException("failed activation")));
        Assert.Equal(linked, store.Current(local.Id));
        await store.InstallAsync(next, prior =>
        {
            Assert.Equal(linked, prior);
            return Task.CompletedTask;
        }, _ => Task.CompletedTask);
        Assert.Null(store.Current(local.Id));
        Assert.False(Directory.Exists(store.Folder(local.Build)));
        Assert.Equal(next with { Replaces = null }, store.Current(id));
    }

    [Fact]
    public async Task EmptyMarketplacePromotesLaterUpdatesWithoutChangingSearchOrDroppingRows()
    {
        using var temp = new TemporaryDirectory();
        var store = new PluginStore(temp.Path);
        static string Id(int n) => $"sample.plugin{n:D3}";
        foreach (var (index, version) in new[] { (0, "1.10.0"), (1, "2.0.0"), (32, "1.9.0"), (100, "1.2.0") })
        {
            var plugin = Release() with { Id = Id(index), Version = version, MarketplaceId = Id(index) };
            await store.InstallAsync(plugin, _ => Task.CompletedTask, _ => Task.CompletedTask);
        }
        var client = new MarketplaceClient(client: new HttpClient(new CatalogPages()));
        List<string> ids = [];
        for (int page = 1; page <= 6; page++)
        {
            var result = await client.SearchAsync("", page, store, default);
            Assert.Equal(101, result.Total);
            Assert.Equal(page < 6, result.HasNext);
            ids.AddRange(result.Items.Select(item => item.Id));
        }
        Assert.Equal(new[] { Id(32), Id(100) }.Concat(Enumerable.Range(0, 100).Where(n => n != 32).Select(Id)), ids);
        var search = await client.SearchAsync("plugin", 2, store, default);
        Assert.Equal(Enumerable.Range(20, 20).Select(Id), search.Items.Select(i => i.Id));
        Assert.True(search.Items[12].HasUpdate);
    }

    private sealed class CatalogPages : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
            int page = int.Parse(query["page"]!), size = int.Parse(query["per_page"]!);
            var items = Enumerable.Range(0, 101).Skip((page - 1) * size).Take(size).Select(n => new
            {
                id = $"sample.plugin{n:D3}", name = $"Plugin {n:D3}", version = "1.10.0", api = 1,
                permission = "display", metadata = new { description = "" }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = JsonContent.Create(new { items, page, per_page = size, total = 101 }) });
        }
    }

    private sealed class ListingOnly : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("/plugin/get?id=sample.weather&version=1.2.3", request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new
                { id = "sample.weather", name = "Weather", version = "1.2.3", permission = "display", api = 1 }) });
        }
    }

    private static InstalledPlugin Release() => new(Guid.NewGuid(), "sample.weather", "Weather", "1.2.3", "mjs", 1,
        false, new string('a', 64), new string('b', 128), new string('c', 128), new string('d', 128));

    [Fact]
    public void KeyChangesAreSeparateFromVersionAndContentChanges()
    {
        var current = Release();
        var next = Release() with { Version = "1.10.0", PayloadHash = new string('e', 128) };
        Assert.Null(PluginReview.For(null, current, false));
        Assert.Null(PluginReview.For(current, next, false));
        Assert.Equal("Update Weather?", PluginReview.For(current, next, true)!.Heading);
        Assert.Contains("without a version change", PluginReview.For(current, next with { Version = current.Version }, false)!.Details);
        Assert.Contains("older", PluginReview.For(next, current, false)!.Details);
        string author = new('1', 128), plugin = new('2', 128);
        foreach (bool marketplace in new[] { false, true })
        {
            var review = PluginReview.For(current, next with { AuthorKey = author, PluginKey = plugin }, marketplace)!;
            Assert.Equal("Author and plugin signing keys changed", review.Heading);
            Assert.Contains("1.2.3 → 1.10.0", review.Identity);
            Assert.Contains("Previous", review.Details);
            Assert.Contains("New", review.Details);
            foreach (var key in new[] { current.AuthorKey!, current.PluginKey!, author, plugin })
                Assert.Contains(key[..32], review.Details);
        }
    }

    [Fact]
    public async Task UnapprovedAndFailedBuildsDoNotAdvanceTrust()
    {
        using var temp = new TemporaryDirectory();
        var store = new PluginStore(temp.Path);
        var current = Release();
        var next = Release() with { AuthorKey = new string('1', 128), Version = "2.0.0" };
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(current with { AuthorKey = null! },
            _ => Task.CompletedTask, _ => Task.CompletedTask));
        await store.InstallAsync(current, _ => Task.CompletedTask, _ => Task.CompletedTask);
        string record = Assert.Single(Directory.GetFiles(temp.Path));
        byte[] previous = File.ReadAllBytes(record);
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.InstallAsync(next, prior =>
        {
            Assert.Equal(current, prior);
            Assert.Throws<UnauthorizedAccessException>(() => store.Require(next.Id, next.Build));
            throw new OperationCanceledException();
        }, _ => throw new Exception("Unexpected activation")));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.InstallAsync(next, _ => Task.CompletedTask, async candidate =>
        {
            Assert.Equal(next, new PluginStore(temp.Path).Require(candidate.Id, candidate.Build));
            Assert.Equal(current, store.Current(current.Id));
            Assert.Equal(previous, File.ReadAllBytes(record));
            await Assert.ThrowsAsync<IOException>(() => new PluginStore(temp.Path).InstallAsync(Release(),
                _ => Task.CompletedTask, _ => Task.CompletedTask));
            throw new InvalidDataException("Activation failed");
        }));
        Assert.Equal(current, new PluginStore(temp.Path).Current(current.Id));
        Assert.Equal(record, Assert.Single(Directory.GetFiles(temp.Path)));
        Assert.Equal(previous, File.ReadAllBytes(record));
        Assert.Throws<UnauthorizedAccessException>(() => store.Require(next.Id, next.Build));
        Assert.Throws<InvalidDataException>(() => store.Current("../plugins"));
        Assert.Throws<InvalidDataException>(() => store.Current("core.plugin-manager"));
    }

    [Theory]
    [InlineData("sample.weather:1.0")]
    [InlineData("core.weather:1.0.0")]
    [InlineData("https://example.org/a.exe:1.0.0")]
    [InlineData("sample.weather:1.0.0&path=other")]
    [InlineData("sample.weather:1.0.0:allow")]
    public void SupervisorOnlyAcceptsAnIdAndVersion(string request) =>
        Assert.Throws<InvalidDataException>(() => MarketplaceRequest.Parse(request));

    private sealed class Reply(object json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://wtf-marketplace.clemcastuff.com/author/verify", request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(json) });
        }
    }

    [Fact]
    public async Task OnlineVerificationRequiresAnActiveMatchingAuthor()
    {
        Assert.Throws<InvalidOperationException>(() => new MarketplaceClient("http://marketplace.example"));
        Assert.Throws<InvalidOperationException>(() => new MarketplaceClient("https://marketplace.example/other"));
        var release = new VerifiedPlugin(new("sample.weather", "Weather", "1.2.3", "mjs", "bun", "display", 1, ""),
            "", "", new([], [], []), 0);
        foreach (var status in new object[] {
            new { valid = true, author = "sample", revoked = true },
            new { valid = true, author = "different", revoked = false },
            new { valid = false, author = "sample", revoked = false },
            new { valid = true, author = "sample" } })
        {
            using var http = new HttpClient(new Reply(status));
            var client = new MarketplaceClient(client: http);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.CheckAsync(release, default));
        }
    }
}
