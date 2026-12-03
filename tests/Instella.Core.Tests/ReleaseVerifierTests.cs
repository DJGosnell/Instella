using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Instella.Core.Trust;
using Instella.Core.Wire;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests;

/// <summary>Every rule in <see cref="ReleaseVerifier"/>.</summary>
public class ReleaseVerifierTests
{
    private ECDsa _keyA = null!;
    private ECDsa _keyB = null!;
    private PublisherKey _pubA = null!;
    private PublisherKey _pubB = null!;

    private static readonly string Hash = new('a', 64);

    [Before(Test)]
    public void SetUp()
    {
        _keyA = ReleaseKeys.Generate();
        _keyB = ReleaseKeys.Generate();
        _pubA = ReleaseKeys.PublicKeyOf(_keyA);
        _pubB = ReleaseKeys.PublicKeyOf(_keyB);
    }

    [After(Test)]
    public void TearDown()
    {
        _keyA.Dispose();
        _keyB.Dispose();
    }

    private static ReleaseManifest Manifest(
        string version = "1.3.0", string appId = "com.example.app", string os = "windows", string arch = "x64",
        IReadOnlyList<ReleaseFile>? files = null, IReadOnlyList<PublisherKey>? trustedKeys = null, int format = 1) => new()
    {
        FormatVersion = format,
        AppId = appId,
        Version = Version.Parse(version),
        Os = os,
        Arch = arch,
        Channel = "stable",
        CreatedAt = new DateTimeOffset(2026, 10, 1, 12, 0, 0, TimeSpan.Zero),
        Files = files ?? [new ReleaseFile("App.exe", 10, Hash, Executable: true), new ReleaseFile("lib/a.dll", 5, Hash)],
        TrustedKeys = trustedKeys,
    };

    private TrustPolicy Policy(Version? newerThan = null, Version? equal = null, params PublisherKey[] keys) =>
        new(keys.Length > 0 ? keys : [_pubA], "com.example.app", "windows", "x64", newerThan, equal);

    [Test]
    public async Task ValidRelease_Verifies()
    {
        var signed = ReleaseSigner.Sign(Manifest(), _keyA);
        var m = ReleaseVerifier.Verify(signed, Policy(newerThan: new Version(1, 2, 0)));
        await Assert.That(m.Version).IsEqualTo(new Version(1, 3, 0));
        await Assert.That(signed.KeyId).IsEqualTo(_pubA.KeyId);
    }

    [Test]
    public async Task ChannelPolicy_RefusesAReleaseOnAnotherChannel_CaseInsensitively()
    {
        var signed = ReleaseSigner.Sign(Manifest(), _keyA); // channel "stable"
        await Assert.That(ReleaseVerifier.Verify(signed, Policy() with { Channel = "Stable" }).Channel).IsEqualTo("stable");
        await Assert.That(ReleaseVerifier.Verify(signed, Policy()).Channel).IsEqualTo("stable").Because("no channel in the policy skips the check");
        var ex = Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy() with { Channel = "beta" }));
        await Assert.That(ex!.Message).Contains("channel mismatch");
    }

    [Test]
    public void FlippedManifestByte_IsRejected()
    {
        var signed = ReleaseSigner.Sign(Manifest(), _keyA);
        var bytes = Convert.FromBase64String(signed.Manifest);
        bytes[^5] ^= 0x01;
        Assert.ThrowsExactly<UpdateTrustException>(() =>
            ReleaseVerifier.Verify(signed with { Manifest = Convert.ToBase64String(bytes) }, Policy()));
    }

    [Test]
    public void FlippedSignatureByte_IsRejected()
    {
        var signed = ReleaseSigner.Sign(Manifest(), _keyA);
        var sig = Convert.FromBase64String(signed.Signature);
        sig[10] ^= 0x01;
        Assert.ThrowsExactly<UpdateTrustException>(() =>
            ReleaseVerifier.Verify(signed with { Signature = Convert.ToBase64String(sig) }, Policy()));
    }

    [Test]
    public async Task UnknownKeyId_IsRejected()
    {
        var signed = ReleaseSigner.Sign(Manifest(), _keyB);
        var ex = Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
        await Assert.That(ex!.Message).Contains("unknown key");
    }

    [Test]
    public void KnownKeyIdWithWrongKey_IsRejected()
    {
        // Signed by B but claiming A's key id: the lookup succeeds, the signature must not.
        var signed = ReleaseSigner.Sign(Manifest(), _keyB) with { KeyId = _pubA.KeyId };
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
    }

    [Test]
    public void DerEncodedSignature_IsRejected()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Manifest(), TrustJsonContext.Default.ReleaseManifest);
        var message = Encoding.ASCII.GetBytes("INSTELLA-RELEASE-V1\n").Concat(bytes).ToArray();
        var der = _keyA.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        var signed = new SignedRelease(Convert.ToBase64String(bytes), Convert.ToBase64String(der), _pubA.KeyId);
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
    }

    [Test]
    public void SignatureWithoutDomainPrefix_IsRejected()
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(Manifest(), TrustJsonContext.Default.ReleaseManifest);
        var raw = _keyA.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var signed = new SignedRelease(Convert.ToBase64String(bytes), Convert.ToBase64String(raw), _pubA.KeyId);
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
    }

    [Test]
    [Arguments("com.other.app", "windows", "x64", "appId")]
    [Arguments("com.example.app", "linux", "x64", "platform")]
    [Arguments("com.example.app", "windows", "arm64", "platform")]
    public async Task IdentityMismatch_IsRejected(string appId, string os, string arch, string expectedWord)
    {
        var signed = ReleaseSigner.Sign(Manifest(appId: appId, os: os, arch: arch), _keyA);
        var ex = Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
        await Assert.That(ex!.Message).Contains(expectedWord);
    }

    [Test]
    [Arguments("1.3.0")]
    [Arguments("1.2.9")]
    public void EqualOrOlderVersion_IsRejectedAsReplay(string installed)
    {
        var signed = ReleaseSigner.Sign(Manifest(version: "1.3.0"), _keyA);
        Assert.ThrowsExactly<UpdateTrustException>(() =>
            ReleaseVerifier.Verify(signed, Policy(newerThan: new Version(installed == "1.2.9" ? "1.3.1" : installed))));
    }

    [Test]
    public async Task PinnedVersion_MustMatch()
    {
        var signed = ReleaseSigner.Sign(Manifest(version: "1.3.0"), _keyA);
        await Assert.That(ReleaseVerifier.Verify(signed, Policy(equal: new Version(1, 3, 0))).Version).IsEqualTo(new Version(1, 3, 0));
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy(equal: new Version(1, 4, 0))));
    }

    [Test]
    public async Task SameReleaseSpelledShorter_IsNotNewer()
    {
        // System.Version says 1.3 < 1.3.0, so an installed "1.3" once let 1.3.0 through as newer.
        var signed = ReleaseSigner.Sign(Manifest(version: "1.3.0"), _keyA);
        var ex = Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy(newerThan: new Version(1, 3))));
        await Assert.That(ex!.Message).Contains("not newer");
    }

    [Test]
    public async Task PinnedVersion_ComparesCanonicalForms()
    {
        var signed = ReleaseSigner.Sign(Manifest(version: "1.3.0"), _keyA);
        await Assert.That(ReleaseVerifier.Verify(signed, Policy(equal: new Version(1, 3))).Version).IsEqualTo(new Version(1, 3, 0));
        await Assert.That(ReleaseVerifier.Verify(signed, Policy(equal: new Version(1, 3, 0, 0))).Version).IsEqualTo(new Version(1, 3, 0));
    }

    [Test]
    public void UnsupportedFormatVersion_IsRejected()
    {
        var signed = ReleaseSigner.Sign(Manifest(format: 2), _keyA);
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
    }

    [Test]
    [Arguments("../evil.dll")]
    [Arguments("C:\\evil.dll")]
    [Arguments("CON")]
    [Arguments("a/./b.dll")]
    [Arguments("a\\b.dll")]
    [Arguments("instella.exe")]
    [Arguments(".instella-manifest.json")]
    [Arguments(".instella/txn/journal.json")]
    public void UnsafeOrOwnedPath_IsRejected(string path)
    {
        var signed = ReleaseSigner.Sign(Manifest(files: [new ReleaseFile(path, 1, Hash)]), _keyA);
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
    }

    [Test]
    public async Task DuplicatePathsDifferingInCase_AreRejected()
    {
        var signed = ReleaseSigner.Sign(Manifest(files: [new ReleaseFile("A.dll", 1, Hash), new ReleaseFile("a.dll", 1, Hash)]), _keyA);
        var ex = Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
        await Assert.That(ex!.Message).Contains("duplicate");
    }

    [Test]
    [Arguments("ABCDEF")]
    [Arguments("")]
    public void MalformedHash_IsRejected(string hash)
    {
        var signed = ReleaseSigner.Sign(Manifest(files: [new ReleaseFile("a.dll", 1, hash.Length == 0 ? "" : hash.PadRight(64, 'A'))]), _keyA);
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy()));
    }

    [Test]
    public async Task RotationChain_AThenABThenB_IsAccepted()
    {
        // Installed with [A]. Release N (signed by A) rotates to [A, B].
        IReadOnlyList<PublisherKey> trusted = [_pubA];
        var n = ReleaseVerifier.Verify(
            ReleaseSigner.Sign(Manifest(version: "1.1.0", trustedKeys: [_pubA, _pubB]), _keyA),
            Policy(newerThan: new Version(1, 0, 0), keys: [.. trusted]));
        trusted = ReleaseVerifier.KeysAfter(n, trusted);
        await Assert.That(trusted.Select(k => k.KeyId)).IsEquivalentTo(new[] { _pubA.KeyId, _pubB.KeyId });

        // Release N+1 (signed by B) rotates to [B].
        var n1 = ReleaseVerifier.Verify(
            ReleaseSigner.Sign(Manifest(version: "1.2.0", trustedKeys: [_pubB]), _keyB),
            Policy(newerThan: new Version(1, 1, 0), keys: [.. trusted]));
        trusted = ReleaseVerifier.KeysAfter(n1, trusted);
        await Assert.That(trusted.Select(k => k.KeyId)).IsEquivalentTo(new[] { _pubB.KeyId }, CollectionOrdering.Matching);

        // A is no longer trusted.
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(
            ReleaseSigner.Sign(Manifest(version: "1.3.0"), _keyA), Policy(newerThan: new Version(1, 2, 0), keys: [.. trusted])));
    }

    [Test]
    public void SignedByBBeforeBIsTrusted_IsRejected()
    {
        var signed = ReleaseSigner.Sign(Manifest(trustedKeys: [_pubB]), _keyB);
        Assert.ThrowsExactly<UpdateTrustException>(() => ReleaseVerifier.Verify(signed, Policy(keys: [_pubA])));
    }

    [Test]
    public void RotationToEmptyOrForgedKeyList_IsRejected()
    {
        Assert.ThrowsExactly<UpdateTrustException>(() =>
            ReleaseVerifier.Verify(ReleaseSigner.Sign(Manifest(trustedKeys: []), _keyA), Policy()));
        Assert.ThrowsExactly<UpdateTrustException>(() =>
            ReleaseVerifier.Verify(ReleaseSigner.Sign(Manifest(trustedKeys: [_pubB with { KeyId = _pubA.KeyId }]), _keyA), Policy()));
    }

    [Test]
    public async Task KeyIds_AreStableAndValidated()
    {
        await Assert.That(KeyIds.FromPublicKey(_pubA.PublicKey)).IsEqualTo(_pubA);
        Assert.ThrowsExactly<ArgumentException>(() => KeyIds.FromPublicKey("not base64"));
        using var rsa = RSA.Create(2048);
        Assert.ThrowsExactly<ArgumentException>(() => KeyIds.FromPublicKey(Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo())));
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.ThrowsExactly<ArgumentException>(() => KeyIds.FromPublicKey(Convert.ToBase64String(p384.ExportSubjectPublicKeyInfo())));
    }

    [Test]
    public async Task PrivateKeyPem_RoundTripsWithAndWithoutPassword()
    {
        var plain = ReleaseKeys.ImportPrivateKeyPem(ReleaseKeys.ExportPrivateKeyPem(_keyA, null), null);
        await Assert.That(ReleaseKeys.PublicKeyOf(plain)).IsEqualTo(_pubA);

        var encrypted = ReleaseKeys.ExportPrivateKeyPem(_keyA, "s3cret");
        await Assert.That(encrypted).Contains("ENCRYPTED PRIVATE KEY");
        await Assert.That(ReleaseKeys.PublicKeyOf(ReleaseKeys.ImportPrivateKeyPem(encrypted, "s3cret"))).IsEqualTo(_pubA);
        Assert.ThrowsExactly<ArgumentException>(() => ReleaseKeys.ImportPrivateKeyPem(encrypted, "wrong"));
        Assert.ThrowsExactly<ArgumentException>(() => ReleaseKeys.ImportPrivateKeyPem(encrypted, null));
    }
}

public class ServerUrlPolicyTests
{
    [Test]
    [Arguments("https://updates.example.com", false, true)]
    [Arguments("http://localhost:5000", false, true)]
    [Arguments("http://127.0.0.1:5000", false, true)]
    [Arguments("http://127.8.9.10", false, true)]
    [Arguments("http://[::1]:8080", false, true)]
    [Arguments("http://updates.example.com", false, false)]
    [Arguments("http://updates.example.com", true, true)]
    [Arguments("ftp://updates.example.com", true, false)]
    [Arguments("updates.example.com", false, false)]
    [Arguments("", false, false)]
    public async Task Check(string url, bool allowInsecure, bool accepted)
    {
        await Assert.That(ServerUrlPolicy.Check(url, allowInsecure) is null).IsEqualTo(accepted);
    }
}
