using System.Text.Json.Nodes;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using NUnit.Framework;

namespace Instella.Core.Tests.ExternalFiles;

/// <summary>
/// The installed manifest's optional <c>externalFiles</c> field: it round-trips, it is absent when
/// there are none, the manifest version stays 4, and a writer that predates it keeps it as an
/// unknown field.
/// </summary>
[TestFixture]
public class InstalledManifestExternalFilesTests
{
    private string _dir = null!;

    [SetUp]
    public void SetUp() => _dir = Directory.CreateTempSubdirectory("instella-manifest-ext-").FullName;

    [TearDown]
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
        Assert.That((int)json["manifestVersion"]!, Is.EqualTo(4));
        var first = json["externalFiles"]![0]!;
        Assert.Multiple(() =>
        {
            Assert.That((string?)first["name"], Is.EqualTo("Example LLM"));
            Assert.That((string?)first["folder"], Is.EqualTo("LocalAppData"));
            Assert.That((string?)first["path"], Is.EqualTo("ExampleCorp/models/llm.gguf"));
            Assert.That((string?)first["sha256"], Is.EqualTo(new string('a', 64)));
            Assert.That((long)first["size"]!, Is.EqualTo(5_000_000_000L));
            Assert.That((bool)first["shared"]!, Is.False);
        });

        var read = await writer.ReadAsync(_dir, CancellationToken.None);
        Assert.That(read, Is.Not.Null);
        Assert.That(read!.ExternalFiles, Is.EqualTo(new[] { Model, SharedData }));
    }

    [Test]
    public async Task WithoutExternalFiles_TheFieldIsNotWritten_AndReadsAsNull()
    {
        var writer = new InstallManifestWriter(RealFileSystem.Instance);
        await writer.WriteAsync(_dir, Manifest(null), CancellationToken.None);

        var text = await File.ReadAllTextAsync(Path.Combine(_dir, ".instella-manifest.json"));
        Assert.That(text, Does.Not.Contain("externalFiles"));
        Assert.That((await writer.ReadAsync(_dir, CancellationToken.None))!.ExternalFiles, Is.Null);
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
        Assert.That(after["laterField"]!.ToJsonString(), Is.EqualTo("[1,2]"));
        Assert.That((await writer.ReadAsync(_dir, CancellationToken.None))!.ExternalFiles, Is.EqualTo(new[] { Model }));
    }

    [Test]
    public async Task AManifestFromBeforeTheField_ReadsWithNoExternalFiles()
    {
        // A manifest as an earlier writer produced it: the same document without the field.
        var writer = new InstallManifestWriter(RealFileSystem.Instance);
        await writer.WriteAsync(_dir, Manifest([Model]), CancellationToken.None);
        var path = Path.Combine(_dir, ".instella-manifest.json");
        var node = JsonNode.Parse(await File.ReadAllTextAsync(path))!.AsObject();
        Assert.That(node.Remove("externalFiles"), Is.True);
        await File.WriteAllTextAsync(path, node.ToJsonString());

        var read = await new InstallManifestWriter(RealFileSystem.Instance).ReadAsync(_dir, CancellationToken.None);
        Assert.That(read, Is.Not.Null);
        Assert.That(read!.ExternalFiles, Is.Null);
    }
}
