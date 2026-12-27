namespace WindowsTweakingFramework.Tests;

public sealed class PluginConfigTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
    private PluginConfig Open(string id, CancellationToken token = default) => new(id, token, new(folder));

    [Fact]
    public async Task NamesAndValuesNeverSelectFiles()
    {
        var first = Open(@"..\..\x");
        var second = Open("core.plugins");
        const string key = @"C:\..\settings-core.plugins.json:stream";
        await first.WriteAsync(key, new[] { "one", "../two" });
        await second.WriteAsync(key, 77);
        Assert.Equal(["one", "../two"], await Open(@"..\..\x").ReadAsync(key, Array.Empty<string>()));
        Assert.Equal(77, await second.ReadAsync(key, 0));
        await second.RemoveAsync(key);
        Assert.Equal(42, await second.ReadAsync(key, 42));
        Assert.Equal(["plugin-config.lock", "settings-plugin-config.json"],
            Directory.GetFiles(folder).Select(path => Path.GetFileName(path)).Order().ToArray());
    }

    [Fact]
    public async Task CorruptDocumentCannotBeOverwrittenByAnUnrelatedWrite()
    {
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "settings-plugin-config.json");
        const string broken = """{"other":null}""";
        await File.WriteAllTextAsync(file, broken);
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => Open("counter").WriteAsync("count", 7));
        Assert.Equal(broken, await File.ReadAllTextAsync(file));
    }

    [Fact]
    public async Task IndependentScreenWritesArePreservedAndUnloadCancels()
    {
        using var lifetime = new CancellationTokenSource();
        var config = Open("counter", lifetime.Token);
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Open("counter").WriteAsync($"display/{i}", i)));
        for (int i = 0; i < 20; i++) Assert.Equal(i, await config.ReadAsync($"display/{i}", -1));
        lifetime.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => config.WriteAsync("display/1", 99));
        Assert.Equal(1, await Open("counter").ReadAsync("display/1", -1));
    }

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }
}
