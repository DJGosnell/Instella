using System.Linq;
using System.Text.Json;
using Instella.Core.Manifest;

namespace Instella.Core.Tests;

/// <summary>Reader rules for the versioned formats Core owns.</summary>
public class FormatVersionTests
{
    private static InstellaManifest Manifest(int schemaVersion) => new()
    {
        SchemaVersion = schemaVersion,
        AppName = "App",
        AppId = "com.test.app",
        Version = new Version(1, 0, 0),
        ServerUrl = "https://updates.example.com",
    };

    [Test]
    public async Task BuildManifest_IsWrittenWithTheCurrentSchemaVersion()
    {
        var json = JsonSerializer.Serialize(Manifest(InstellaManifest.CurrentSchemaVersion), ManifestJsonContext.Default.InstellaManifest);
        await Assert.That(json).Contains("\"schemaVersion\":1").Or.Contains("\"schemaVersion\": 1");
    }

    [Test]
    public async Task BuildManifest_WithoutASchemaVersion_IsAccepted()
    {
        var manifest = JsonSerializer.Deserialize(
            """{"appName":"App","appId":"com.test.app","version":"1.0.0","serverUrl":"https://updates.example.com"}""",
            ManifestJsonContext.Default.InstellaManifest)!;
        await Assert.That(manifest.SchemaVersion).IsZero().Because("source-generated deserialization defaults absent fields");
        await Assert.That(() => manifest.Validate()).ThrowsNothing();
    }

    [Test]
    public async Task BuildManifest_FromANewerInstella_IsRejected()
    {
        var ex = Assert.ThrowsExactly<InvalidManifestException>(() => Manifest(InstellaManifest.CurrentSchemaVersion + 1).Validate());
        await Assert.That(ex!.Message).Contains("newer Instella");
    }

    // ---- patch manifest ----

    [Test]
    public async Task PatchManifest_WithoutAFormatVersion_ReadsAsVersion1()
    {
        const string json = """
            {"fromVersion":"1.0.0","toVersion":"1.1.0",
             "patchedFiles":[{"relativePath":"App.exe","patchSha256":"aa","patchSize":3,"expectedSha256":"bb"}]}
            """;

        var manifest = JsonSerializer.Deserialize(json, Instella.Core.Wire.WireJsonContext.Default.PatchManifest)!;

        await Assert.That(manifest.FormatVersion).IsEqualTo(1);
        await Assert.That(manifest.PatchedFiles.Single().RelativePath).IsEqualTo("App.exe");
        await Assert.That(manifest.NewFiles).IsEmpty().Because("the fields the client doesn't read are optional");
        await Assert.That(manifest.VerificationList).IsEmpty();
    }

    [Test]
    public async Task PatchManifest_IsWrittenWithFormatVersion1()
    {
        var manifest = new Instella.Core.Update.PatchManifest
        {
            FromVersion = new Version(1, 0, 0), ToVersion = new Version(1, 1, 0), PatchedFiles = [],
        };

        var json = JsonSerializer.Serialize(manifest, Instella.Core.Wire.WireJsonContext.Default.PatchManifest);

        await Assert.That(json).Contains("\"formatVersion\":1");
    }
}
