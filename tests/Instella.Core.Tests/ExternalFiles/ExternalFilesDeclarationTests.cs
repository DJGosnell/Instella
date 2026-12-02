using System.Text;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using NUnit.Framework;

namespace Instella.Core.Tests.ExternalFiles;

/// <summary>
/// <c>instella-external.json</c>: what a valid declaration reads as, and every declaration a reader
/// must refuse (the install then fails rather than starting the app without its files).
/// </summary>
[TestFixture]
public class ExternalFilesDeclarationTests
{
    private const string Hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static ExternalFilesDeclarationRead Parse(string json) =>
        ExternalFilesDeclarations.Parse(Encoding.UTF8.GetBytes(json));

    private static string Entry(string? url = "https://example.com/llm.gguf", string? sha256 = Hash, string? size = "42",
        string? folder = "LocalAppData", string? path = "ExampleCorp/models/llm.gguf", string? extra = null)
    {
        var fields = new List<string>();
        if (url is not null) fields.Add($"\"url\": {System.Text.Json.JsonSerializer.Serialize(url)}");
        if (sha256 is not null) fields.Add($"\"sha256\": {System.Text.Json.JsonSerializer.Serialize(sha256)}");
        if (size is not null) fields.Add($"\"size\": {size}");
        if (folder is not null) fields.Add($"\"folder\": {System.Text.Json.JsonSerializer.Serialize(folder)}");
        if (path is not null) fields.Add($"\"path\": {System.Text.Json.JsonSerializer.Serialize(path)}");
        if (extra is not null) fields.Add(extra);
        return "{" + string.Join(", ", fields) + "}";
    }

    private static string Declaration(params string[] entries) =>
        $"{{\"contractVersion\": 1, \"files\": [{string.Join(", ", entries)}]}}";

    private static string Refusal(string json)
    {
        var read = Parse(json);
        Assert.That(read, Is.InstanceOf<ExternalFilesDeclarationRead.Refused>(), $"expected a refusal of {json}");
        var reason = ((ExternalFilesDeclarationRead.Refused)read).Reason;
        Assert.That(reason, Does.StartWith("instella-external.json "), "the message names the file");
        return reason;
    }

    [Test]
    public void AFullDeclaration_ReadsEveryField()
    {
        var read = Parse("""
            {
              "contractVersion": 1,
              "files": [
                {
                  "name": "Example LLM",
                  "url": "https://downloads.example.com/llm.gguf?v=2",
                  "sha256": "0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789ABCDEF",
                  "size": 5000000000,
                  "folder": "ProgramData",
                  "path": "ExampleCorp\\models\\llm.gguf",
                  "shared": true
                }
              ]
            }
            """);

        var file = ((ExternalFilesDeclarationRead.Valid)read).Declaration.Files.Single();
        Assert.Multiple(() =>
        {
            Assert.That(((ExternalFilesDeclarationRead.Valid)read).Declaration.ContractVersion, Is.EqualTo(1));
            Assert.That(file.Name, Is.EqualTo("Example LLM"));
            Assert.That(file.Url, Is.EqualTo(new Uri("https://downloads.example.com/llm.gguf?v=2")));
            Assert.That(file.Sha256, Is.EqualTo(Hash), "the hash is stored in lower case");
            Assert.That(file.Size, Is.EqualTo(5_000_000_000L));
            Assert.That(file.Folder, Is.EqualTo("ProgramData"));
            Assert.That(file.Path, Is.EqualTo("ExampleCorp/models/llm.gguf"), "the path is canonical");
            Assert.That(file.Shared, Is.True);
        });
        Assert.That(file.ToManifest(), Is.EqualTo(new ManifestExternalFile(
            "Example LLM", "ProgramData", "ExampleCorp/models/llm.gguf", Hash, 5_000_000_000L, true)));
    }

    [Test]
    public void OptionalFields_TakeTheirDefaults()
    {
        var file = ((ExternalFilesDeclarationRead.Valid)Parse(Declaration(Entry()))).Declaration.Files.Single();
        Assert.Multiple(() =>
        {
            Assert.That(file.Name, Is.EqualTo("llm.gguf"), "name defaults to the path's file name");
            Assert.That(file.Shared, Is.False);
        });
    }

    [Test]
    public void AnEmptyList_IsValid() =>
        Assert.That(((ExternalFilesDeclarationRead.Valid)Parse("""{"contractVersion":1,"files":[]}""")).Declaration.Files, Is.Empty);

    [Test]
    public void SeveralFiles_KeepTheirOrder()
    {
        var files = ((ExternalFilesDeclarationRead.Valid)Parse(Declaration(
            Entry(path: "A/b.bin"), Entry(folder: "RoamingAppData", path: "A/b.bin"), Entry(path: "A/c.bin")))).Declaration.Files;
        Assert.That(files.Select(f => f.Folder + ":" + f.Path),
            Is.EqualTo(new[] { "LocalAppData:A/b.bin", "RoamingAppData:A/b.bin", "LocalAppData:A/c.bin" }));
    }

    [Test]
    public void UnknownFields_CommentsAndTrailingCommas_AreAccepted()
    {
        var read = Parse($$"""
            {
              // written by a later SDK
              "contractVersion": 1,
              "somethingNew": { "x": 1 },
              "files": [ {{Entry(extra: "\"mirror\": \"https://m.example.com\"")}}, ],
            }
            """);
        Assert.That(read, Is.InstanceOf<ExternalFilesDeclarationRead.Valid>());
    }

    [TestCase("http://localhost:8080/llm.gguf")]
    [TestCase("http://127.0.0.1/llm.gguf")]
    [TestCase("http://[::1]/llm.gguf")]
    [TestCase("HTTPS://Example.com/llm.gguf")]
    public void HttpsAndLoopbackHttp_AreAccepted(string url) =>
        Assert.That(Parse(Declaration(Entry(url: url))), Is.InstanceOf<ExternalFilesDeclarationRead.Valid>());

    [Test]
    public void NotJson_IsRefused() => Assert.That(Refusal("not json"), Does.Contain("is not valid"));

    [Test]
    public void Null_IsRefused() => Assert.That(Refusal("null"), Does.Contain("is not a JSON object"));

    [Test]
    public void AFieldOfTheWrongType_IsRefused() =>
        Assert.That(Refusal(Declaration(Entry(size: "\"big\""))), Does.Contain("is not valid"));

    [Test]
    public void AMissingContractVersion_IsRefused() =>
        Assert.That(Refusal("""{"files":[]}"""), Does.Contain("has no contractVersion"));

    [TestCase(0)]
    [TestCase(-1)]
    public void AContractVersionBelowOne_IsRefused(int version) =>
        Assert.That(Refusal($$"""{"contractVersion":{{version}},"files":[]}"""), Does.Contain("does not exist"));

    [Test]
    public void ANewerContractVersion_IsRefused_AndPointsAtTheLatestInstaller()
    {
        var reason = Refusal("""{"contractVersion":2,"files":[]}""");
        Assert.That(reason, Does.Contain("contractVersion 2").And.Contain("supports up to 1")
            .And.EndWith("Install the latest installer of the app"));
    }

    [Test]
    public void AMissingFilesList_IsRefused() =>
        Assert.That(Refusal("""{"contractVersion":1}"""), Does.Contain("has no files list"));

    [Test]
    public void ANullEntry_IsRefused() =>
        Assert.That(Refusal("""{"contractVersion":1,"files":[null]}"""), Does.Contain("null entry at files[0]"));

    [TestCase(null, "has no url")]
    [TestCase("", "has no url")]
    [TestCase("llm.gguf", "url 'llm.gguf' is not an absolute URL")]
    [TestCase("http://example.com/llm.gguf", "is not https (http is allowed only to a loopback host)")]
    [TestCase("ftp://example.com/llm.gguf", "is not https")]
    [TestCase("file:///C:/llm.gguf", "url 'file:///C:/llm.gguf'")]
    [TestCase("https://user:secret@example.com/llm.gguf", "carries credentials")]
    public void ABadUrl_IsRefused(string? url, string expected)
    {
        var reason = Refusal(Declaration(Entry(url: url)));
        Assert.That(reason, Does.Contain(expected));
        Assert.That(reason, Does.Contain("files[0] ('ExampleCorp/models/llm.gguf')"), "the message names the entry");
    }

    [TestCase(null, "has no sha256")]
    [TestCase("", "sha256 '' is not 64 hex characters")]
    [TestCase("abc", "is not 64 hex characters")]
    [TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg", "is not 64 hex characters")]
    [TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0", "is not 64 hex characters")]
    public void ABadSha256_IsRefused(string? sha256, string expected) =>
        Assert.That(Refusal(Declaration(Entry(sha256: sha256))), Does.Contain(expected));

    [TestCase(null, "has no size")]
    [TestCase("0", "size 0 is not greater than zero")]
    [TestCase("-5", "size -5 is not greater than zero")]
    public void ABadSize_IsRefused(string? size, string expected) =>
        Assert.That(Refusal(Declaration(Entry(size: size))), Does.Contain(expected));

    [TestCase(null, "has no folder")]
    [TestCase("", "has no folder")]
    [TestCase("Desktop", "folder 'Desktop' is not a known folder")]
    [TestCase("localappdata", "folder 'localappdata' is not a known folder")]
    [TestCase("InstallFolder", "is not a known folder")]
    [TestCase("ProgramFiles", "is not a known folder")]
    public void ABadFolder_IsRefused(string? folder, string expected) =>
        Assert.That(Refusal(Declaration(Entry(folder: folder))), Does.Contain(expected).And.Contain("LocalAppData, RoamingAppData, ProgramData"));

    [TestCase(null, "has no path")]
    [TestCase("", "has no path")]
    [TestCase("llm.gguf", "needs at least one folder")]
    [TestCase("C:\\models\\llm.gguf", "is absolute")]
    [TestCase("/models/llm.gguf", "is absolute")]
    [TestCase("../models/llm.gguf", "illegal segment")]
    [TestCase("models/../../llm.gguf", "illegal segment")]
    [TestCase("models//llm.gguf", "illegal segment")]
    [TestCase("models/llm.gguf:stream", "contains ':'")]
    [TestCase("models/CON", "reserved device name")]
    [TestCase("models./llm.gguf", "ends in '.' or ' '")]
    public void AnUnsafePath_IsRefused(string? path, string expected) =>
        Assert.That(Refusal(Declaration(Entry(path: path))), Does.Contain(expected).And.Contain("files[0]"));

    [Test]
    public void ADuplicateFolderAndPath_IsRefused_WithoutRegardToCaseOrSlashes()
    {
        var reason = Refusal(Declaration(Entry(path: "Example/llm.gguf"), Entry(path: "example\\LLM.gguf")));
        Assert.That(reason, Does.Contain("files[1] ('example/LLM.gguf') repeats folder LocalAppData"));
    }

    [Test]
    public async Task ReadAsync_WithoutAFile_IsAbsent_AndReadsOneThatExists()
    {
        var root = Directory.CreateTempSubdirectory("instella-external-").FullName;
        try
        {
            var read = await ExternalFilesDeclarations.ReadAsync(RealFileSystem.Instance, root, CancellationToken.None);
            Assert.That(read, Is.InstanceOf<ExternalFilesDeclarationRead.Absent>());

            await File.WriteAllTextAsync(Path.Combine(root, "instella-external.json"), Declaration(Entry()));
            read = await ExternalFilesDeclarations.ReadAsync(RealFileSystem.Instance, root, CancellationToken.None);
            Assert.That(((ExternalFilesDeclarationRead.Valid)read).Declaration.Files.Single().Path, Is.EqualTo("ExampleCorp/models/llm.gguf"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
