using System.Diagnostics;
using Instella.Core.Installation;

namespace Instella.Sdk.Tests;

/// <summary>
/// The <c>InstellaExternalFile</c> items of Instella.Sdk's build assets: they generate an
/// <c>instella-external.json</c> the installer's reader accepts, at the root of the output and
/// publish folders, and bad metadata fails the build with INSTELLA0305 to INSTELLA0313. Shells out
/// to <c>dotnet</c>, hence <c>Packaging</c>.
/// </summary>
[Category("Packaging")]
[NotInParallel("DotnetBuild")]
public sealed class SdkExternalFilesBuildTests
{
    private const int TimeoutMs = 300_000;
    private const string Hash = "0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef";
    private static string _work = null!;
    private static string _project = null!;

    [Before(Class)]
    public static async Task CreateProbeProject()
    {
        _work = Directory.CreateTempSubdirectory("instella-sdk-external-").FullName;
        var build = Path.Combine(RepoRoot(), "src", "Instella.Sdk", "build");
        foreach (var name in new[] { "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props" })
            File.WriteAllText(Path.Combine(_work, name), "<Project />");
        File.WriteAllText(Path.Combine(_work, "Program.cs"), "System.Console.WriteLine(\"probe\");");
        _project = Path.Combine(_work, "Probe.csproj");
        File.WriteAllText(_project, $"""
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="{Path.Combine(build, "Instella.Sdk.props")}" />
              <PropertyGroup>
                <OutputType>Exe</OutputType>
                <TargetFramework>net10.0</TargetFramework>
              </PropertyGroup>
              <Import Project="Custom.props" Condition="Exists('Custom.props')" />
              <Import Project="{Path.Combine(build, "Instella.Sdk.targets")}" />
            </Project>
            """);
        var (exit, output) = Dotnet($"restore \"{_project}\" --nologo");
        await Assert.That(exit).IsEqualTo(0).Because(output);
    }

    [After(Class)]
    public static void Cleanup()
    {
        try { Directory.Delete(_work, recursive: true); } catch { /* best effort */ }
    }

    [Before(Test)]
    public void Reset()
    {
        File.Delete(Path.Combine(_work, "instella-external.json"));
        File.Delete(Path.Combine(_work, "Custom.props"));
        foreach (var dir in new[] { "bin", "obj/Debug" })
        {
            var full = Path.Combine(_work, dir);
            if (Directory.Exists(full)) Directory.Delete(full, recursive: true);
        }
    }

    private string OutputDeclaration => Path.Combine(_work, "bin", "Debug", "net10.0", "instella-external.json");

    private (int Exit, string Output) BuildWithItems(string items, string verb = "build")
    {
        File.WriteAllText(Path.Combine(_work, "Custom.props"), $"""
            <Project>
              <ItemGroup>
            {items}
              </ItemGroup>
            </Project>
            """);
        return Dotnet($"{verb} \"{_project}\" --no-restore --nologo -nodeReuse:false -v q");
    }

    private static string Item(string include = "ExampleCorp/models/llm.gguf", string? folder = "LocalAppData",
        string? url = "https://example.com/llm.gguf", string? sha256 = Hash, string? size = "5000000000", string? extra = null)
    {
        var attrs = new List<string> { $"Include=\"{include}\"" };
        if (folder is not null) attrs.Add($"Folder=\"{folder}\"");
        if (url is not null) attrs.Add($"Url=\"{url}\"");
        if (sha256 is not null) attrs.Add($"Sha256=\"{sha256}\"");
        if (size is not null) attrs.Add($"Size=\"{size}\"");
        if (extra is not null) attrs.Add(extra);
        return "    <InstellaExternalFile " + string.Join(' ', attrs) + " />";
    }

    private static async Task<ExternalFilesDeclaration> Read(string path)
    {
        var read = ExternalFilesDeclarations.Parse(File.ReadAllBytes(path));
        await Assert.That(read).IsAssignableTo<ExternalFilesDeclarationRead.Valid>().Because(read.ToString() + "\n" + File.ReadAllText(path));
        return ((ExternalFilesDeclarationRead.Valid)read).Declaration;
    }

    [Test]
    public async Task Items_GenerateADeclaration_TheReaderAccepts_InOutputAndPublish()
    {
        var (exit, log) = BuildWithItems(string.Join('\n',
            Item(extra: "Name=\"Example &quot;LLM&quot; \\ v2\" Shared=\"false\""),
            Item(include: @"ExampleCorp\shared\data.bin", folder: "programdata",
                url: "https://example.com/a;b/data.bin?x=1&amp;y=*%2525", size: "7", extra: "Shared=\"True\"")), "publish");
        await Assert.That(exit).IsEqualTo(0).Because(log);

        // dotnet publish builds Release by default.
        var output = Path.Combine(_work, "bin", "Release", "net10.0", "instella-external.json");
        var publish = Path.Combine(_work, "bin", "Release", "net10.0", "publish", "instella-external.json");
        await Assert.That(Exists(Path.Combine(_work, "instella-external.json"))).IsFalse().Because("nothing is written to the project folder");
        foreach (var path in new[] { output, publish })
        {
            var declaration = await Read(path);
            await Assert.That(declaration.ContractVersion).IsEqualTo(1);
            await Assert.That(declaration.Files).Count().IsEqualTo(2);
            var model = declaration.Files[0];
            var data = declaration.Files[1];
            using (Assert.Multiple())
            {
                await Assert.That(model.Name).IsEqualTo("Example \"LLM\" \\ v2");
                await Assert.That(model.Url).IsEqualTo(new Uri("https://example.com/llm.gguf"));
                await Assert.That(model.Sha256).IsEqualTo(Hash.ToLowerInvariant());
                await Assert.That(model.Size).IsEqualTo(5_000_000_000L);
                await Assert.That(model.Folder).IsEqualTo("LocalAppData");
                await Assert.That(model.Path).IsEqualTo("ExampleCorp/models/llm.gguf");
                await Assert.That(model.Shared).IsFalse();

                await Assert.That(data.Name).IsEqualTo("data.bin").Because("name defaults to the file name");
                await Assert.That(data.Url.OriginalString).IsEqualTo("https://example.com/a;b/data.bin?x=1&y=*%25");
                await Assert.That(data.Folder).IsEqualTo("ProgramData").Because("the folder is written in its canonical spelling");
                await Assert.That(data.Path).IsEqualTo("ExampleCorp/shared/data.bin");
                await Assert.That(data.Shared).IsTrue();
            }
        }
    }

    [Test]
    public async Task WithoutItems_NoDeclarationIsWritten()
    {
        var (exit, output) = BuildWithItems("");
        await Assert.That(exit).IsEqualTo(0).Because(output);
        await Assert.That(Exists(OutputDeclaration)).IsFalse();
    }

    [Test]
    public async Task WithoutItems_AHandWrittenDeclaration_ShipsAsItIs()
    {
        const string handWritten = """{"contractVersion":1,"files":[]}""";
        File.WriteAllText(Path.Combine(_work, "instella-external.json"), handWritten);
        var (exit, output) = BuildWithItems("""    <None Update="instella-external.json" CopyToOutputDirectory="PreserveNewest" />""");
        await Assert.That(exit).IsEqualTo(0).Because(output);
        await Assert.That(File.ReadAllText(OutputDeclaration)).IsEqualTo(handWritten);
    }

    [Test]
    public async Task ItemsAndAHandWrittenDeclaration_AreABuildError()
    {
        File.WriteAllText(Path.Combine(_work, "instella-external.json"), """{"contractVersion":1,"files":[]}""");
        var (exit, output) = BuildWithItems(Item() + "\n" + """    <None Update="instella-external.json" CopyToOutputDirectory="PreserveNewest" />""");
        await Assert.That(exit).IsNotEqualTo(0);
        await Assert.That(output).Contains("INSTELLA0313");
    }

    [Test]
    public async Task AHandWrittenFileThatIsNotCopied_DoesNotConflict()
    {
        File.WriteAllText(Path.Combine(_work, "instella-external.json"), "not copied");
        var (exit, output) = BuildWithItems(Item());
        await Assert.That(exit).IsEqualTo(0).Because(output);
        await Assert.That((await Read(OutputDeclaration)).Files).Count().IsEqualTo(1);
    }

    [Test]
    public async Task LoopbackHttp_IsAccepted()
    {
        var (exit, output) = BuildWithItems(Item(url: "http://localhost:5000/llm.gguf"));
        await Assert.That(exit).IsEqualTo(0).Because(output);
    }

    /// <summary>One build with every kind of bad item: each is reported with its code and the item it names.</summary>
    [Test]
    public async Task BadMetadata_IsABuildError_PerItem()
    {
        var bad = new (string Item, string Code, string Names)[]
        {
            (Item(include: "M/no-url.bin", url: null), "INSTELLA0305", "M/no-url.bin"),
            (Item(include: "M/no-hash.bin", sha256: null), "INSTELLA0305", "M/no-hash.bin"),
            (Item(include: "M/no-size.bin", size: null), "INSTELLA0305", "M/no-size.bin"),
            (Item(include: "M/no-folder.bin", folder: null), "INSTELLA0305", "M/no-folder.bin"),
            (Item(include: "U/http.bin", url: "http://example.com/a"), "INSTELLA0306", "U/http.bin"),
            (Item(include: "U/ftp.bin", url: "ftp://example.com/a"), "INSTELLA0306", "U/ftp.bin"),
            (Item(include: "U/relative.bin", url: "a.bin"), "INSTELLA0306", "U/relative.bin"),
            (Item(include: "U/creds.bin", url: "https://user:pw@example.com/a"), "INSTELLA0306", "U/creds.bin"),
            (Item(include: "H/short.bin", sha256: "abc"), "INSTELLA0307", "H/short.bin"),
            (Item(include: "H/nonhex.bin", sha256: new string('g', 64)), "INSTELLA0307", "H/nonhex.bin"),
            (Item(include: "S/zero.bin", size: "0"), "INSTELLA0308", "S/zero.bin"),
            (Item(include: "S/negative.bin", size: "-1"), "INSTELLA0308", "S/negative.bin"),
            (Item(include: "S/word.bin", size: "big"), "INSTELLA0308", "S/word.bin"),
            (Item(include: "S/decimal.bin", size: "1.5"), "INSTELLA0308", "S/decimal.bin"),
            (Item(include: "F/desktop.bin", folder: "Desktop"), "INSTELLA0309", "F/desktop.bin"),
            (Item(include: "F/programfiles.bin", folder: "ProgramFiles"), "INSTELLA0309", "F/programfiles.bin"),
            (Item(include: "single.bin"), "INSTELLA0310", "single.bin"),
            (Item(include: @"..\up\a.bin"), "INSTELLA0310", @"..\up\a.bin"),
            (Item(include: @"C:\abs\a.bin"), "INSTELLA0310", @"C:\abs\a.bin"),
            (Item(include: "P/CON"), "INSTELLA0310", "P/CON"),
            (Item(include: "P./a.bin"), "INSTELLA0310", "P./a.bin"),
            (Item(include: "B/shared.bin", extra: "Shared=\"maybe\""), "INSTELLA0311", "B/shared.bin"),
            (Item(include: "D/dup.bin"), "INSTELLA0312", @"d\DUP.bin"),
        };
        var items = string.Join('\n', bad.Select(b => b.Item))
                    + "\n" + Item(include: @"d\DUP.bin", folder: "localappdata");
        var (exit, output) = BuildWithItems(items);

        await Assert.That(exit).IsNotEqualTo(0).Because(output);
        await Assert.That(Exists(OutputDeclaration)).IsFalse();
        var lines = output.Split('\n');
        using (Assert.Multiple())
        {
            foreach (var (_, code, names) in bad)
                await Assert.That(lines.Any(l => l.Contains(code) && l.Contains($"'{names}'"))).IsTrue().Because($"{code} for '{names}'");
        }
    }

    private static (int ExitCode, string Output) Dotnet(string arguments)
    {
        var psi = new ProcessStartInfo("dotnet", arguments)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(TimeoutMs))
        {
            process.Kill(entireProcessTree: true);
            Assert.Fail($"dotnet {arguments} did not finish in {TimeoutMs / 1000} s");
        }
        return (process.ExitCode, stdout.Result + stderr.Result);
    }

    /// <summary>A file or a directory at <paramref name="path"/>.</summary>
    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Instella.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
