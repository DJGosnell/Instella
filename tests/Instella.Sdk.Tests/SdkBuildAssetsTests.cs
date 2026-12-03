using System.Diagnostics;
using System.IO.Compression;
using Instella.Core.Installation;
using Instella.Core.Platform;
using TUnit.Assertions.Enums;

namespace Instella.Sdk.Tests;

/// <summary>
/// The MSBuild assets Instella.Sdk ships (<c>build/Instella.Sdk.props</c> and <c>.targets</c>): they are
/// in the package, and a project that sets <c>InstellaUpgradeProgram</c> gets an
/// <c>instella-upgrade.json</c> the runtime accepts, at the root of its output. Bad values are build
/// errors. Shells out to <c>dotnet</c>, hence <c>Packaging</c>.
/// </summary>
[Category("Packaging")]
[NotInParallel("DotnetBuild")]
public sealed class SdkBuildAssetsTests
{
    private const int TimeoutMs = 300_000;
    private static string _work = null!;
    private static string _project = null!;

    [Before(Class)]
    public static async Task CreateProbeProject()
    {
        _work = Directory.CreateTempSubdirectory("instella-sdk-targets-").FullName;
        var build = Path.Combine(RepoRoot(), "src", "Instella.Sdk", "build");
        // Empty Directory.* files stop MSBuild from importing anything above the temporary folder.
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

    private (int Exit, string Output) Build(params string[] properties)
    {
        File.Delete(Path.Combine(_work, "Custom.props"));
        return BuildWith(properties);
    }

    private (int Exit, string Output) BuildWith(params string[] properties)
    {
        var props = string.Join(' ', properties.Select(p => $"\"-p:{p}\""));
        return Dotnet($"build \"{_project}\" --no-restore --nologo -nodeReuse:false -v q {props}");
    }

    private string OutputDeclaration => Path.Combine(_work, "bin", "Debug", "net10.0", "instella-upgrade.json");

    [Test]
    public async Task TheDeclaration_IsGenerated_AtTheRootOfTheOutput_AndReadsBack()
    {
        // In a project file, as an app sets them: a command line cannot carry the ';' and the quotes.
        File.WriteAllText(Path.Combine(_work, "Custom.props"), """
            <Project>
              <PropertyGroup>
                <InstellaUpgradeProgram>tools\Probe.Upgrade</InstellaUpgradeProgram>
                <InstellaUpgradeArguments>--db;C:\data\a "b".db</InstellaUpgradeArguments>
                <InstellaUpgradeTimeoutMinutes>45</InstellaUpgradeTimeoutMinutes>
                <InstellaUpgradeHandlesUninstall>True</InstellaUpgradeHandlesUninstall>
              </PropertyGroup>
            </Project>
            """);
        var (exit, output) = BuildWith();

        await Assert.That(exit).IsEqualTo(0).Because(output);
        var read = AppUpgradeDeclarations.Parse(File.ReadAllBytes(OutputDeclaration), TargetPlatform.Windows);
        var valid = (AppUpgradeDeclarationRead.Valid)read;
        using (Assert.Multiple())
        {
            await Assert.That(valid.ProgramRelativePath).IsEqualTo("tools/Probe.Upgrade.exe");
            await Assert.That(valid.Declaration.ContractVersion).IsEqualTo(1);
            await Assert.That(valid.Declaration.Arguments).IsEquivalentTo(new[] { "--db", "C:\\data\\a \"b\".db" }, CollectionOrdering.Matching);
            await Assert.That(valid.Declaration.TimeoutMinutes).IsEqualTo(45);
            await Assert.That(valid.Declaration.HandlesUninstall).IsTrue();
        }
    }

    [Test]
    public async Task Arguments_AreTakenLiterally_NotAsWildcards()
    {
        File.WriteAllText(Path.Combine(_work, "Custom.props"), """
            <Project>
              <PropertyGroup>
                <InstellaUpgradeProgram>Probe.Upgrade</InstellaUpgradeProgram>
                <InstellaUpgradeArguments>--pattern=*.db;--one=?;--name=O'Brien;--tab=a&#9;b;  --spaced  ;;</InstellaUpgradeArguments>
              </PropertyGroup>
            </Project>
            """);
        var (exit, output) = BuildWith();

        await Assert.That(exit).IsEqualTo(0).Because(output);
        var valid = (AppUpgradeDeclarationRead.Valid)AppUpgradeDeclarations.Parse(File.ReadAllBytes(OutputDeclaration), TargetPlatform.Windows);
        await Assert.That(valid.Declaration.Arguments).IsEquivalentTo(new[]
        {
            "--pattern=*.db", "--one=?", "--name=O'Brien", "--tab=a\tb", "--spaced",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task TheDefaults_AreThirtyMinutes_NoArguments_NoUninstall()
    {
        var (exit, output) = Build("InstellaUpgradeProgram=Probe.Upgrade");
        await Assert.That(exit).IsEqualTo(0).Because(output);
        var valid = (AppUpgradeDeclarationRead.Valid)AppUpgradeDeclarations.Parse(File.ReadAllBytes(OutputDeclaration), TargetPlatform.Linux);
        await Assert.That(valid.ProgramRelativePath).IsEqualTo("Probe.Upgrade");
        await Assert.That(valid.Declaration.Arguments).IsEmpty();
        await Assert.That(valid.Declaration.TimeoutMinutes).IsEqualTo(30);
        await Assert.That(valid.Declaration.HandlesUninstall).IsFalse();
    }

    [Test]
    public async Task WithoutTheProperty_NoDeclarationIsWritten()
    {
        if (File.Exists(OutputDeclaration)) File.Delete(OutputDeclaration);
        var (exit, output) = Build();
        await Assert.That(exit).IsEqualTo(0).Because(output);
        await Assert.That(Exists(OutputDeclaration)).IsFalse();
    }

    [Test]
    [Arguments("InstellaUpgradeProgram=..\\Probe.Upgrade", "INSTELLA0301")]
    [Arguments("InstellaUpgradeProgram=C:\\tools\\Probe.Upgrade", "INSTELLA0301")]
    [Arguments("InstellaUpgradeTimeoutMinutes=soon", "INSTELLA0302")]
    [Arguments("InstellaUpgradeTimeoutMinutes=0", "INSTELLA0302")]
    [Arguments("InstellaUpgradeTimeoutMinutes=1441", "INSTELLA0302")]
    [Arguments("InstellaUpgradeHandlesUninstall=maybe", "INSTELLA0303")]
    public async Task ABadValue_IsABuildError(string property, string code)
    {
        var properties = property.StartsWith("InstellaUpgradeProgram=", StringComparison.Ordinal)
            ? new[] { property }
            : new[] { "InstellaUpgradeProgram=Probe.Upgrade", property };
        var (exit, output) = Build(properties);
        await Assert.That(exit).IsNotEqualTo(0);
        await Assert.That(output).Contains(code);
    }

    [Test]
    public async Task ThePackage_CarriesTheBuildAssets()
    {
        var feed = Path.Combine(_work, "feed");
        var sdk = Path.Combine(RepoRoot(), "src", "Instella.Sdk", "Instella.Sdk.csproj");
        var (exit, output) = Dotnet($"pack \"{sdk}\" -c Release -o \"{feed}\" --nologo -nodeReuse:false");
        await Assert.That(exit).IsEqualTo(0).Because(output);

        var nupkg = Directory.GetFiles(feed, "Instella.Sdk.*.nupkg").Single(f => !f.EndsWith(".snupkg", StringComparison.Ordinal));
        using var archive = ZipFile.OpenRead(nupkg);
        var entries = archive.Entries.Select(e => e.FullName).ToList();
        await Assert.That(entries).Contains("build/Instella.Sdk.props");
        await Assert.That(entries).Contains("build/Instella.Sdk.targets");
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
