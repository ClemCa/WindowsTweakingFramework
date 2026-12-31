using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;
using WindowsTweakingFramework;

// Field order is part of the signed wire format (docs/PluginSigning.md).
internal sealed record ReleaseMetadata(string Id, string Name, string Version, string Format, string Runtime,
    string Permission, int Api, string Sha512)
{
    internal string Author => Id.Split('.')[0];
    internal bool Desktop => Permission == "desktop";

    private static bool Reserved(string value) =>
        Regex.IsMatch(value, @"\A(con|prn|aux|nul|com[0-9]|lpt[0-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool ValidId(string? id) => id is { Length: <= 128 } &&
        Regex.IsMatch(id, @"\A[a-z][a-z0-9-]{0,62}(\.[a-z][a-z0-9-]*)+\z") &&
        id.Split('.')[0] is var author && author is not ("core" or "wtf" or "marketplace") && !Reserved(author);

    internal static bool ValidVersion(string? version) => version is { Length: <= 29 } &&
        Regex.IsMatch(version, @"\A(0|[1-9][0-9]{0,8})(\.(0|[1-9][0-9]{0,8})){2}\z");

    internal void Validate()
    {
        if (!ValidId(Id) || !ValidVersion(Version) || Name == null ||
            !Regex.IsMatch(Name, @"\A[A-Za-z]([A-Za-z0-9 _-]{0,62}[A-Za-z0-9])?\z") || Reserved(Name) ||
            Permission is not ("desktop" or "display") || Desktop && Id.Length > 64 ||
            Api is < 1 or > 1_000_000 || Sha512 is not { Length: 128 } || !Sha512.All(char.IsAsciiHexDigitLower) ||
            !(Format is "exe" or "dll" && Runtime == "" || Format == "mjs" && !Desktop && Runtime is "node" or "bun"))
            throw new InvalidDataException("Invalid signed plugin metadata.");
        Framework.Require(Id, Api);
    }

    internal void Match(PluginAttribute declaration)
    {
        if (declaration.Id != Id || (declaration.Name ?? declaration.Id) != Name || declaration.ApiVersion != Api ||
            declaration.Permissions != (Desktop ? PluginPermissions.Desktop : PluginPermissions.None))
            throw new InvalidDataException("The plugin declaration disagrees with its signed identity, API or permissions.");
    }
}

internal sealed record DelegationProof(byte[] Key, byte[] Content, byte[] Signature);
internal sealed record VerifiedPlugin(ReleaseMetadata Metadata, string AuthorKey, string PluginKey,
    DelegationProof Proof, long PayloadSize);

// Verify the file as data, before any probe, assembly load or permission prompt.
internal static class PluginSignature
{
    internal const int MaxFile = 512 << 20;
    private const int MaxTrailer = 96 << 10;
    private const string Algorithm = "2.16.840.1.101.3.4.3.19";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private sealed record Envelope(byte[] Issuer, byte[] Certificate, byte[] Key, byte[] Delegation,
        ReleaseMetadata Metadata, byte[] Signature);

    internal static byte[] TrustedRoot(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\"))
            throw new InvalidOperationException("Set WTF_MARKETPLACE_ROOT to the absolute local path of the trusted root.pem.");
        using var file = File.OpenRead(path);
        if (file.Length is <= 0 or > 32768) throw new InvalidDataException("Invalid marketplace root.");
        using var reader = new StreamReader(file);
        var pem = reader.ReadToEnd().Trim().Replace("\r\n", "\n");
        if (!PemEncoding.TryFind(pem, out var fields) || pem[fields.Label] != "CERTIFICATE" ||
            pem[fields.Location] != pem)
            throw new InvalidDataException("Expected a single marketplace root certificate.");
        return Convert.FromBase64String(pem[fields.Base64Data]);
    }

    private static string Fingerprint(byte[] data) => Convert.ToHexStringLower(SHA512.HashData(data));

    internal static VerifiedPlugin Verify(Stream file, byte[] rootDer, DateTime utcNow)
    {
        if (file.Length is <= 0 or > MaxFile) throw new InvalidDataException("Invalid plugin size.");
        byte[] tail = new byte[Math.Min(file.Length, 2 * MaxTrailer)];
        file.Position = file.Length - tail.Length;
        file.ReadExactly(tail);
        ReadOnlySpan<byte> marker = "\n// WTF-SIGNATURE-V1 "u8;
        int i = tail.AsSpan().LastIndexOf(marker);
        if (i < 0 || tail.Length - i > MaxTrailer || tail[^1] != '\n' || tail.AsSpan(0, i).IndexOf(marker) >= 0)
            throw new InvalidDataException("Missing or ambiguous plugin signature. Use debug for local development.");
        long length = file.Length - (tail.Length - i);
        var encoded = Encoding.ASCII.GetString(tail.AsSpan(i + marker.Length, tail.Length - i - marker.Length - 1));
        var e = JsonSerializer.Deserialize<Envelope>(Convert.FromBase64String(encoded), Json);
        if (e is not { Issuer: not null, Certificate: not null, Key: not null, Delegation: not null,
                Signature: not null, Metadata: not null } ||
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(e, Json)) != encoded)
            throw new InvalidDataException("Invalid plugin signature envelope.");
        var m = e.Metadata;
        m.Validate();

        var root = Certificate(rootDer, "WTF Marketplace Root", 1, null, utcNow);
        var issuer = Certificate(e.Issuer, "WTF Marketplace Issuer", 0, root, utcNow);
        var author = Certificate(e.Certificate, m.Author, -1, issuer, utcNow);
        var authorKey = author.SubjectPublicKeyInfo.GetDerEncoded();
        var keys = new HashSet<string> { Fingerprint(root.SubjectPublicKeyInfo.GetDerEncoded()),
            Fingerprint(issuer.SubjectPublicKeyInfo.GetDerEncoded()), Fingerprint(authorKey), Fingerprint(e.Key) };
        if (keys.Count != 4) throw new InvalidDataException("Expected four distinct signing keys.");
        var delegation = Encoding.UTF8.GetBytes($"WTF/1/delegation\n{Fingerprint(e.Issuer)}\n{Fingerprint(e.Certificate)}\n{m.Id}\n{Convert.ToBase64String(e.Key)}");
        VerifySignature(authorKey, delegation, e.Delegation, "author delegation");
        var message = Encoding.UTF8.GetBytes($"WTF/1/release\n{Fingerprint(e.Delegation)}\n{JsonSerializer.Serialize(m, Json)}");
        VerifySignature(e.Key, message, e.Signature, "release signature");
        if (!MatchesFormat(file, length, m)) throw new InvalidDataException("File header disagrees with the signed format.");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        file.Position = 0;
        byte[] buffer = new byte[81920];
        while (file.Position < length)
        {
            int count = (int)Math.Min(buffer.Length, length - file.Position);
            file.ReadExactly(buffer, 0, count);
            hash.AppendData(buffer, 0, count);
        }
        if (Convert.ToHexStringLower(hash.GetHashAndReset()) != m.Sha512)
            throw new InvalidDataException("The plugin file has changed since it was signed.");
        return new(m, Fingerprint(authorKey), Fingerprint(e.Key), new(authorKey, delegation, e.Delegation), length);
    }

    private static bool MatchesFormat(Stream file, long length, ReleaseMetadata m)
    {
        file.Position = 0;
        Span<byte> header = stackalloc byte[64];
        if (m.Format == "mjs")
        {
            var start = Encoding.ASCII.GetBytes($"#!/usr/bin/env {m.Runtime}\n");
            if (length <= start.Length) return false;
            file.ReadExactly(header[..start.Length]);
            return header[..start.Length].SequenceEqual(start);
        }
        if (length < header.Length) return false;
        file.ReadExactly(header);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(header[60..]);
        if (!header.StartsWith("MZ"u8) || offset < 64 || offset + 26 > length) return false;
        file.Position = offset;
        file.ReadExactly(header[..26]);
        int flags = BinaryPrimitives.ReadUInt16LittleEndian(header[22..]);
        return header.StartsWith("PE\0\0"u8) && (flags & 2) != 0 && ((flags & 0x2000) != 0) == (m.Format == "dll") &&
            BinaryPrimitives.ReadUInt16LittleEndian(header[24..]) is 0x10b or 0x20b;
    }

    private static bool IsMlDsa87(AlgorithmIdentifier algorithm) =>
        algorithm.Algorithm.Id == Algorithm && algorithm.Parameters == null;

    private static X509Certificate Certificate(byte[] der, string name, int depth, X509Certificate? parent, DateTime now)
    {
        var cert = new X509Certificate(der);
        parent ??= cert;
        bool ca = depth >= 0;
        var usage = new KeyUsage(ca ? KeyUsage.KeyCertSign : KeyUsage.DigitalSignature);
        var constraints = ca ? new BasicConstraints(depth) : new BasicConstraints(false);
        if (cert.Version != 3 || !cert.CertificateStructure.GetDerEncoded().AsSpan().SequenceEqual(der) ||
            !IsMlDsa87(cert.SignatureAlgorithm) || !IsMlDsa87(cert.TbsCertificate.Signature) ||
            !IsMlDsa87(cert.SubjectPublicKeyInfo.Algorithm) ||
            cert.SubjectDN.GetOidList().Count != 1 || cert.SubjectDN.GetValueList(X509Name.CN) is not [var subject] || subject != name ||
            !cert.IssuerDN.GetDerEncoded().AsSpan().SequenceEqual(parent.SubjectDN.GetDerEncoded()) ||
            cert.NotBefore > now || now >= cert.NotAfter || cert.NotAfter > parent.NotAfter ||
            cert.GetCriticalExtensionOids()?.SetEquals(["2.5.29.15", "2.5.29.19"]) != true ||
            !usage.Equals(cert.GetExtensionParsedValue(X509Extensions.KeyUsage)) ||
            !constraints.Equals(cert.GetExtensionParsedValue(X509Extensions.BasicConstraints)) ||
            cert.GetExtendedKeyUsage() is not [{ Id: "1.3.6.1.5.5.7.3.3" }] ||
            !cert.IsSignatureValid(parent.GetPublicKey()))
            throw new InvalidDataException($"Invalid or expired marketplace certificate for {name}.");
        return cert;
    }

    private static void VerifySignature(byte[] spki, byte[] content, byte[] signature, string role)
    {
        var info = SubjectPublicKeyInfo.GetInstance(Asn1Object.FromByteArray(spki));
        if (!IsMlDsa87(info.Algorithm) || PublicKeyFactory.CreateKey(info) is not MLDsaPublicKeyParameters key ||
            key.Parameters != MLDsaParameters.ml_dsa_87 ||
            !SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(key).GetDerEncoded().AsSpan().SequenceEqual(spki))
            throw new InvalidDataException("Expected an ML-DSA-87 public key.");
        var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_87, false);
        verifier.Init(false, key);
        verifier.BlockUpdate(content);
        if (!verifier.VerifySignature(signature)) throw new InvalidDataException($"Invalid {role}.");
    }
}
