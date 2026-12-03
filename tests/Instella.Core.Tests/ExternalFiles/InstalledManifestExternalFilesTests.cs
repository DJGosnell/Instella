using System.Text.Json.Nodes;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests.ExternalFiles;

/// <summary>
/// The installed manifest's optional <c>externalFiles</c> field: it round-trips, it is absent when
/// there are none, the manifest version stays 4, and a writer that predates it keeps it as an
/// unknown field.
/// </summary>
public class InstalledManifestExternalFilesTests
{
    private string _dir = null!;

    [Before(Test)]
    public void SetUp() => _dir = Directory.CreateTempSubdirectory("instella-manifest-ext-").FullName;

    [After(Test)]
    public void TearDown() => Directory.Delete(_dir, recursive: true);

    private static InstalledManifest Manifest(IReadOnlyList<ManifestExternalFile>? external) => new()
    {
        AppName = "App",
        AppId = "com.example.app",
        Version = new Version(1, 2, 3),
        InstallDirectory = "C:/Apps/App",
        ExecutableName = "App.exe",
        InstalledAt = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
        Files = [],
        ExternalFiles = external,
    };

    private static readonly ManifestExternalFile Model = new(
        "Example LLM", ManifestExternalFile.LocalAppData, "ExampleCorp/models/llm.gguf",
        new string('a', 64), 5_000_000_000L, Shared: false);

    private static readonly ManifestExternalFile SharedData = new(
        "data.bin", ManifestExternalFile.ProgramData, "ExampleCorp/shared/data.bin",
        new string('b', 64), 7, Shared: true);

    [Test]
    public async Task ExternalFiles_RoundTrip_WithManifestVersionFour()
    {
        var writer = new InstallManifestWriter(RealFileSystem.Instance);
        await writer.WriteAsync(_dir, Manifest([Model, SharedData]), CancellationToken.None);

        var json = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(_dir, ".instella-manifest.json")))!;
        await Assert.That((int)json["manifestVersion"]!).IsEqualTo(4);
        var first = json["externalFiles"]![0]!;
        using (Assert.Multiple())
        {
            await Assert.That((string?)first["name"]).IsEqualTo("Example LLM");
            await Assert.That((string?)first["folder"]).IsEqualTo("LocalAppData");
            await Assert.That((string?)first["path"]).IsEqualTo("ExampleCorp/models/llm.gguf");
            await Assert.That((string?)first["sha256"]).IsEqualTo(new string('a', 64));
            await Assert.That((long)first["size"]!).IsEqualTo(5_000_000_000L);
            await Assert.That((bool)first["shared"]!).IsFalse();
        }

        var read = await writer.ReadAsync(_dir, CancellationToken.None);
        await Assert.That(read).IsNotNull();
        await Assert.That(read!.ExternalFiles).IsEquivalentTo(new[] { Model, SharedData }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task WithoutExternalFiles_TheFieldIsNotWritten_AndReadsAsNull()
    {
        var writer = new InstallManifestWriter(RealFileSystem.Instance);
        await writer.WriteAsync(_dir, Manifest(null), CancellationToken.None);

        var text = await File.ReadAllTextAsync(Path.Combine(_dir, ".instella-manifest.json"));
        await Assert.That(text).DoesNotContain("externalFiles");
        await Assert.That((await writer.ReadAsync(_dir, CancellationToken.None))!.ExternalFiles).IsNull();
    }

    [Test]
    public async Task AReadModifyWrite_KeepsExternalFiles_AndUnknownFields()
    {
        // What the updater's manifest refresh does: read, change something it knows, write back.
        var writer = new InstallManifestWriter(RealFileSystem.Instance);
        await writer.WriteAsync(_dir, Manifest([Model]), CancellationToken.None);
        var path = Path.Combine(_dir, ".instella-manifest.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        node["laterField"] = new JsonArray(1, 2);
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var read = (await writer.ReadAsync(_dir, CancellationToken.None))!;
        await writer.WriteAsync(_dir, read with { Version = new Version(1, 2, 4) }, CancellationToken.None);

        var after = JsonNode.Parse(await File.ReadAllTextAsync(path))!;
        await Assert.That(after["laterField"]!.ToJsonString()).IsEqualTo("[1,2]");
        await Assert.That((await writer.ReadAsync(_dir, CancellationToken.None))!.ExternalFiles).IsEquivalentTo(new[] { Model }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AManifestFromBeforeTheField_ReadsWithNoExternalFiles()
    {
        // A manifest as an earlier writer produced it: the same document without the field.
        var writer = new InstallManifestWriter(RealFileSystem.Instance);
        await writer.WriteAsync(_dir, Manifest([Model]), CancellationToken.None);
        var path = Path.Combine(_dir, ".instella-manifest.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        await Assert.That(node.Remove("externalFiles")).IsTrue();
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var read = await new InstallManifestWriter(RealFileSystem.Instance).ReadAsync(_dir, CancellationToken.None);
        await Assert.That(read).IsNotNull();
        await Assert.That(read!.ExternalFiles).IsNull();
    }
}
