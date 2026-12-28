using System.Security.Cryptography;
using System.Text.Json;

public sealed class CoreReleaseTests
{
    [Fact]
    public void ChecksExactSignedBytesArchitecturePathAndNumericVersion()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var release = new CoreRelease("1.10.0", "x64", "Notes", 4, new string('a', 64), "/v1/downloads/1.10.0/x64");
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(release, JsonSerializerOptions.Web);
        byte[] Sign(byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var signature = Sign(body);
        Assert.Equal(release, CoreRelease.Verify(body, signature, key, "x64", new(1, 9, 0, 0)));
        Assert.Null(CoreRelease.Verify(body, signature, key, "x64", new(1, 10, 0, 0)));
        Assert.Null(CoreRelease.Verify(body, signature, key, "x64", new(2, 0, 0, 0)));
        Assert.Throws<InvalidDataException>(() => CoreRelease.Verify([..body, 32], signature, key, "x64", new(1, 0)));
        Assert.Throws<InvalidDataException>(() => CoreRelease.Verify(body, signature, key, "arm64", new(1, 0)));
        byte[] foreign = JsonSerializer.SerializeToUtf8Bytes(release with { Download = "https://example.org/" }, JsonSerializerOptions.Web);
        Assert.Throws<InvalidDataException>(() => CoreRelease.Verify(foreign, Sign(foreign), key, "x64", new(1, 0)));
    }

    [Fact]
    public async Task VerifiesSizeAndDigestBeforeExtraction()
    {
        byte[] data = [1, 2, 3];
        var release = new CoreRelease("1.2.3", "x64", "", data.Length, Convert.ToHexStringLower(SHA256.HashData(data)), "");
        Task Copy(byte[] bytes) => release.CopyVerifiedAsync(new MemoryStream(bytes), Stream.Null, _ => { }, default);
        await Copy(data);
        await Assert.ThrowsAsync<InvalidDataException>(() => Copy([1, 2]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Copy([1, 2, 3, 4]));
        await Assert.ThrowsAsync<InvalidDataException>(() => Copy([1, 2, 4]));
    }
}
