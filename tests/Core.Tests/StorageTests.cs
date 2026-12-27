namespace WindowsTweakingFramework.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "wtf-storage-tests", Guid.NewGuid().ToString("N"));
    private string Normal => Path.Combine(root, "normal");
    private string Low => Path.Combine(root, "low");

    [Fact]
    public async Task LowReadsNormalSettingsUntilItWritesItsOwnCopy()
    {
        var normal = new LocalSettingsStore(Normal);
        var low = new LocalSettingsStore(Low, Normal);
        await normal.WriteAsync("plugin", 42);
        Assert.Equal(42, await low.ReadAsync("plugin", -1));
        Assert.False(Directory.Exists(Low));
        await low.WriteAsync("plugin", 7);
        Assert.Equal(7, await low.ReadAsync("plugin", -1));
        Assert.Equal(42, await normal.ReadAsync("plugin", -1));
        Assert.Empty(Directory.GetFiles(Low, "*.tmp"));
    }

    [Fact]
    public async Task NormalNeverFallsBackToLow()
    {
        var normal = new LocalSettingsStore(Normal);
        var low = new LocalSettingsStore(Low, Normal);
        await low.WriteAsync("plugin", "low value");
        Assert.Equal("default", await normal.ReadAsync("plugin", "default"));
        Assert.Equal("low value", await low.ReadAsync("plugin", "default"));
    }

    [Fact]
    public async Task InvalidOrCorruptLowSettingsDoNotFallBackToNormal()
    {
        var normal = new LocalSettingsStore(Normal);
        var low = new LocalSettingsStore(Low, Normal);
        await normal.WriteAsync("plugin", 42);
        Directory.CreateDirectory(Low);
        await File.WriteAllTextAsync(Path.Combine(Low, "settings-plugin.json"), "not json");
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => low.ReadAsync("plugin", -1));
        await Assert.ThrowsAsync<ArgumentException>(() => low.WriteAsync("../plugin", 1));
        await Assert.ThrowsAsync<ArgumentException>(() => low.ReadAsync("../plugin", 1));
    }

    [Fact]
    public async Task CancellationIsHonored()
    {
        var store = new LocalSettingsStore(Low, Normal);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ReadAsync("plugin", 0, cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.WriteAsync("plugin", 1, cts.Token));
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void RuntimeDirectoryIsAbsolute()
    {
        Assert.True(Path.IsPathFullyQualified(LocalSettings.DirectoryPath));
        Assert.Equal("WindowsTweakingFramework", Path.GetFileName(LocalSettings.DirectoryPath));
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}
