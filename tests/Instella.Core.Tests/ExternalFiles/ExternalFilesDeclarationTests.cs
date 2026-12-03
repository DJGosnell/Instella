using System.Text;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests.ExternalFiles;

/// <summary>
/// <c>instella-external.json</c>: what a valid declaration reads as, and every declaration a reader
/// must refuse (the install then fails rather than starting the app without its files).
/// </summary>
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

    private static async Task<string> Refusal(string json)
    {
        var read = Parse(json);
        await Assert.That(read).IsAssignableTo<ExternalFilesDeclarationRead.Refused>().Because($"expected a refusal of {json}");
        var reason = ((ExternalFilesDeclarationRead.Refused)read).Reason;
        await Assert.That(reason).StartsWith("instella-external.json ").Because("the message names the file");
        return reason;
    }

    [Test]
    public async Task AFullDeclaration_ReadsEveryField()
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
        using (Assert.Multiple())
        {
            await Assert.That(((ExternalFilesDeclarationRead.Valid)read).Declaration.ContractVersion).IsEqualTo(1);
            await Assert.That(file.Name).IsEqualTo("Example LLM");
            await Assert.That(file.Url).IsEqualTo(new Uri("https://downloads.example.com/llm.gguf?v=2"));
            await Assert.That(file.Sha256).IsEqualTo(Hash).Because("the hash is stored in lower case");
            await Assert.That(file.Size).IsEqualTo(5_000_000_000L);
            await Assert.That(file.Folder).IsEqualTo("ProgramData");
            await Assert.That(file.Path).IsEqualTo("ExampleCorp/models/llm.gguf").Because("the path is canonical");
            await Assert.That(file.Shared).IsTrue();
        }
        await Assert.That(file.ToManifest()).IsEqualTo(new ManifestExternalFile(
            "Example LLM", "ProgramData", "ExampleCorp/models/llm.gguf", Hash, 5_000_000_000L, true));
    }

    [Test]
    public async Task OptionalFields_TakeTheirDefaults()
    {
        var file = ((ExternalFilesDeclarationRead.Valid)Parse(Declaration(Entry()))).Declaration.Files.Single();
        using (Assert.Multiple())
        {
            await Assert.That(file.Name).IsEqualTo("llm.gguf").Because("name defaults to the path's file name");
            await Assert.That(file.Shared).IsFalse();
        }
    }

    [Test]
    public async Task AnEmptyList_IsValid() =>
        await Assert.That(((ExternalFilesDeclarationRead.Valid)Parse("""{"contractVersion":1,"files":[]}""")).Declaration.Files).IsEmpty();

    [Test]
    public async Task SeveralFiles_KeepTheirOrder()
    {
        var files = ((ExternalFilesDeclarationRead.Valid)Parse(Declaration(
            Entry(path: "A/b.bin"), Entry(folder: "RoamingAppData", path: "A/b.bin"), Entry(path: "A/c.bin")))).Declaration.Files;
        await Assert.That(files.Select(f => f.Folder + ":" + f.Path)).IsEquivalentTo(new[] { "LocalAppData:A/b.bin", "RoamingAppData:A/b.bin", "LocalAppData:A/c.bin" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task UnknownFields_CommentsAndTrailingCommas_AreAccepted()
    {
        var read = Parse($$"""
            {
              // written by a later SDK
              "contractVersion": 1,
              "somethingNew": { "x": 1 },
              "files": [ {{Entry(extra: "\"mirror\": \"https://m.example.com\"")}}, ],
            }
            """);
        await Assert.That(read).IsAssignableTo<ExternalFilesDeclarationRead.Valid>();
    }

    [Test]
    [Arguments("http://localhost:8080/llm.gguf")]
    [Arguments("http://127.0.0.1/llm.gguf")]
    [Arguments("http://[::1]/llm.gguf")]
    [Arguments("HTTPS://Example.com/llm.gguf")]
    public async Task HttpsAndLoopbackHttp_AreAccepted(string url) =>
        await Assert.That(Parse(Declaration(Entry(url: url)))).IsAssignableTo<ExternalFilesDeclarationRead.Valid>();

    [Test]
    public async Task NotJson_IsRefused() => await Assert.That(await Refusal("not json")).Contains("is not valid");

    [Test]
    public async Task Null_IsRefused() => await Assert.That(await Refusal("null")).Contains("is not a JSON object");

    [Test]
    public async Task AFieldOfTheWrongType_IsRefused() =>
        await Assert.That(await Refusal(Declaration(Entry(size: "\"big\"")))).Contains("is not valid");

    [Test]
    public async Task AMissingContractVersion_IsRefused() =>
        await Assert.That(await Refusal("""{"files":[]}""")).Contains("has no contractVersion");

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task AContractVersionBelowOne_IsRefused(int version) =>
        await Assert.That(await Refusal($$"""{"contractVersion":{{version}},"files":[]}""")).Contains("does not exist");

    [Test]
    public async Task ANewerContractVersion_IsRefused_AndPointsAtTheLatestInstaller()
    {
        var reason = await Refusal("""{"contractVersion":2,"files":[]}""");
        await Assert.That(reason).Contains("contractVersion 2").And.Contains("supports up to 1").And.EndsWith("Install the latest installer of the app");
    }

    [Test]
    public async Task AMissingFilesList_IsRefused() =>
        await Assert.That(await Refusal("""{"contractVersion":1}""")).Contains("has no files list");

    [Test]
    public async Task ANullEntry_IsRefused() =>
        await Assert.That(await Refusal("""{"contractVersion":1,"files":[null]}""")).Contains("null entry at files[0]");

    [Test]
    [Arguments(null, "has no url")]
    [Arguments("", "has no url")]
    [Arguments("llm.gguf", "url 'llm.gguf' is not an absolute URL")]
    [Arguments("http://example.com/llm.gguf", "is not https (http is allowed only to a loopback host)")]
    [Arguments("ftp://example.com/llm.gguf", "is not https")]
    [Arguments("file:///C:/llm.gguf", "url 'file:///C:/llm.gguf'")]
    [Arguments("https://user:secret@example.com/llm.gguf", "carries credentials")]
    public async Task ABadUrl_IsRefused(string? url, string expected)
    {
        var reason = await Refusal(Declaration(Entry(url: url)));
        await Assert.That(reason).Contains(expected);
        await Assert.That(reason).Contains("files[0] ('ExampleCorp/models/llm.gguf')").Because("the message names the entry");
    }

    [Test]
    [Arguments(null, "has no sha256")]
    [Arguments("", "sha256 '' is not 64 hex characters")]
    [Arguments("abc", "is not 64 hex characters")]
    [Arguments("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg", "is not 64 hex characters")]
    [Arguments("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0", "is not 64 hex characters")]
    public async Task ABadSha256_IsRefused(string? sha256, string expected) =>
        await Assert.That(await Refusal(Declaration(Entry(sha256: sha256)))).Contains(expected);

    [Test]
    [Arguments(null, "has no size")]
    [Arguments("0", "size 0 is not greater than zero")]
    [Arguments("-5", "size -5 is not greater than zero")]
    public async Task ABadSize_IsRefused(string? size, string expected) =>
        await Assert.That(await Refusal(Declaration(Entry(size: size)))).Contains(expected);

    [Test]
    [Arguments(null, "has no folder")]
    [Arguments("", "has no folder")]
    [Arguments("Desktop", "folder 'Desktop' is not a known folder")]
    [Arguments("localappdata", "folder 'localappdata' is not a known folder")]
    [Arguments("InstallFolder", "is not a known folder")]
    [Arguments("ProgramFiles", "is not a known folder")]
    public async Task ABadFolder_IsRefused(string? folder, string expected) =>
        await Assert.That(await Refusal(Declaration(Entry(folder: folder)))).Contains(expected).And.Contains("LocalAppData, RoamingAppData, ProgramData");

    [Test]
    [Arguments(null, "has no path")]
    [Arguments("", "has no path")]
    [Arguments("llm.gguf", "needs at least one folder")]
    [Arguments("C:\\models\\llm.gguf", "is absolute")]
    [Arguments("/models/llm.gguf", "is absolute")]
    [Arguments("../models/llm.gguf", "illegal segment")]
    [Arguments("models/../../llm.gguf", "illegal segment")]
    [Arguments("models//llm.gguf", "illegal segment")]
    [Arguments("models/llm.gguf:stream", "contains ':'")]
    [Arguments("models/CON", "reserved device name")]
    [Arguments("models./llm.gguf", "ends in '.' or ' '")]
    public async Task AnUnsafePath_IsRefused(string? path, string expected) =>
        await Assert.That(await Refusal(Declaration(Entry(path: path)))).Contains(expected).And.Contains("files[0]");

    [Test]
    public async Task ADuplicateFolderAndPath_IsRefused_WithoutRegardToCaseOrSlashes()
    {
        var reason = await Refusal(Declaration(Entry(path: "Example/llm.gguf"), Entry(path: "example\\LLM.gguf")));
        await Assert.That(reason).Contains("files[1] ('example/LLM.gguf') repeats folder LocalAppData");
    }

    [Test]
    public async Task ReadAsync_WithoutAFile_IsAbsent_AndReadsOneThatExists()
    {
        var root = Directory.CreateTempSubdirectory("instella-external-").FullName;
        try
        {
            var read = await ExternalFilesDeclarations.ReadAsync(RealFileSystem.Instance, root, CancellationToken.None);
            await Assert.That(read).IsAssignableTo<ExternalFilesDeclarationRead.Absent>();

            await File.WriteAllTextAsync(Path.Combine(root, "instella-external.json"), Declaration(Entry()));
            read = await ExternalFilesDeclarations.ReadAsync(RealFileSystem.Instance, root, CancellationToken.None);
            await Assert.That(((ExternalFilesDeclarationRead.Valid)read).Declaration.Files.Single().Path).IsEqualTo("ExampleCorp/models/llm.gguf");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
