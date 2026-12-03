using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Build.Tests;

/// <summary>
/// Checks the shape of the produced <c>Instella.Installer.Build</c>
/// nupkg.
///
/// MSBuild loads the task through <c>UsingTask AssemblyFile=</c>, which gives it
/// no <c>.deps.json</c> and therefore no way to resolve NuGet dependencies at
/// runtime — every assembly the task touches has to sit physically beside it in
/// <c>tasks/</c>. With only the task DLL packed,
/// <c>PayloadAppender</c>'s static initialiser
/// (<c>MagicBytes = PayloadFooterReader.MagicBytes</c>, which lives in
/// Instella.Core) throws <see cref="TypeInitializationException"/> on a consumer's
/// very first publish, while every unit test still passes, because in-tree tests
/// resolve Instella.Core the ordinary way.
///
/// The inverse also matters: <c>Microsoft.Build.*</c> must NOT be packed. Those
/// are supplied by the MSBuild that hosts the task, and shipping our own copies
/// invites a second, conflicting version being loaded.
///
/// Marked <c>Packaging</c> because it shells out to <c>dotnet pack</c> and costs
/// seconds rather than milliseconds:
/// <c>dotnet test --treenode-filter "/*/*/*/*[Category!=Packaging]"</c> skips it.
/// </summary>
[Category("Packaging")]
[NotInParallel("DotnetBuild")]
public sealed class PackageLayoutTests
{
    /// <summary>
    /// Shelling out to <c>dotnet pack</c> takes a few seconds. The ceiling is a
    /// backstop so a wedged child process fails this fixture instead of stalling
    /// the merge gate indefinitely.
    /// </summary>
    private const int PackTimeoutMs = 300_000;

    private const string Tfm = "net10.0";

    private static string _outputDir = null!;
    private static string _packageContents = null!;
    private static string _nuspec = null!;

    [Before(Class)]
    public static async Task PackOnce()
    {
        _outputDir = Path.Combine(Path.GetTempPath(), $"instella-pack-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_outputDir);

        var projectPath = Path.Combine(await RepoRoot(), "src", "Instella.Installer.Build", "Instella.Installer.Build.csproj");
        await Assert.That(File.Exists(projectPath)).IsTrue().Because("could not locate the build task project from the test assembly");

        // -nodeReuse:false is required: persistent MSBuild nodes hold a lock on
        // Instella.Installer.Build.dll and the pack fails MSB3027 without it.
        var (exitCode, output) = Run(
            "dotnet",
            $"pack \"{projectPath}\" -c Release -o \"{_outputDir}\" --nologo -nodeReuse:false");

        await Assert.That(exitCode).IsEqualTo(0).Because($"dotnet pack failed:{Environment.NewLine}{output}");

        var nupkg = Directory.GetFiles(_outputDir, "Instella.Installer.Build.*.nupkg").SingleOrDefault();
        await Assert.That(nupkg).IsNotNull().Because("pack produced no Instella.Installer.Build nupkg");

        using var archive = ZipFile.OpenRead(nupkg!);
        _packageContents = string.Join(
            Environment.NewLine,
            archive.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal));

        var nuspecEntry = archive.Entries.SingleOrDefault(
            e => e.FullName.EndsWith(".nuspec", StringComparison.Ordinal) && !e.FullName.Contains('/'));
        await Assert.That(nuspecEntry).IsNotNull().Because("package has no .nuspec at its root");

        using var reader = new StreamReader(nuspecEntry!.Open());
        _nuspec = reader.ReadToEnd();
    }

    [After(Class)]
    public static void Cleanup()
    {
        if (Directory.Exists(_outputDir))
        {
            try { Directory.Delete(_outputDir, recursive: true); }
            catch { /* best effort */ }
        }
    }

    [Test]
    [Arguments("Instella.Installer.Build.dll")]                   // the task assembly itself
    [Arguments("Instella.Core.dll")]                              // PayloadAppender's static initialiser reads PayloadFooterReader from it
    [Arguments("Microsoft.Extensions.FileSystemGlobbing.dll")]    // payload filter glob matching
    public async Task Package_carriesTaskDependency_besideTheTask(string assembly)
    {
        await Assert.That(Entries()).Contains($"tasks/{Tfm}/{assembly}").Because($"{assembly} is missing from tasks/{Tfm}/. The task cannot resolve it at " +
            $"runtime, so a consumer's first publish will fail.{Environment.NewLine}" +
            $"Package contained:{Environment.NewLine}{_packageContents}");
    }

    [Test]
    public async Task Package_doesNotShipMSBuildAssemblies()
    {
        var msbuild = Entries()
            .Where(e => Path.GetFileName(e).StartsWith("Microsoft.Build", StringComparison.Ordinal))
            .ToArray();

        await Assert.That(msbuild).IsEmpty().Because("MSBuild assemblies are provided by the host and must not be packed; " +
            $"shipping them risks loading a conflicting version. Found: {string.Join(", ", msbuild)}");
    }

    /// <summary>
    /// The other half of step 6's fix, and the half that leaves no trace in the
    /// packed file list: <c>PrivateAssets="all"</c> stops
    /// <c>Microsoft.Build.Framework</c> / <c>Microsoft.Build.Utilities.Core</c>
    /// being declared as nuspec <em>dependencies</em>. Without it every consumer
    /// of this package drags MSBuild into its own restore graph — the classic
    /// task-package conflict. Dropping <c>PrivateAssets</c> while keeping
    /// <c>ExcludeAssets="runtime"</c> leaves every file-based assertion in this
    /// fixture green, so the nuspec has to be asserted directly.
    ///
    /// <c>Instella.Core</c> is the one dependency that must be declared: it is
    /// vendored into <c>tasks/</c> (a NuGet dependency cannot satisfy the task at
    /// run time), and declaring it as well is what keeps the embedded version
    /// visible to audit and SBOM tooling.
    /// </summary>
    [Test]
    public async Task Package_declaresOnlyInstellaCoreAsADependency()
    {
        var dependencies = XDocument.Parse(_nuspec)
            .Descendants()
            .Where(e => e.Name.LocalName == "dependency")
            .Select(e => e.Attribute("id")?.Value ?? "(unnamed)")
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        await Assert.That(dependencies).IsEquivalentTo(new[] { "Instella.Core" }, CollectionOrdering.Matching).Because("MSBuild assemblies are supplied by the host and must not be declared, or every " +
            "consumer drags MSBuild into its restore graph; Instella.Core must be declared so " +
            "the vendored copy's version stays on the record. " +
            $"Found: {string.Join(", ", dependencies)}");
    }

    [Test]
    public async Task Package_carriesTheMSBuildIntegrationFiles()
    {
        await Assert.That(Entries()).Contains("build/Instella.Installer.Build.props");
        await Assert.That(Entries()).Contains("build/Instella.Installer.Build.targets");
        await Assert.That(Entries()).Contains("build/Instella.Installer.App.manifest");
    }

    private static string[] Entries() =>
        _packageContents.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Walks up from the test assembly until the directory holding Instella.sln
    /// is found, so the test does not depend on the working directory.
    /// </summary>
    private static async Task<string> RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Instella.sln")))
        {
            dir = dir.Parent;
        }

        await Assert.That(dir).IsNotNull().Because("walked past the filesystem root without finding Instella.sln");
        return dir!.FullName;
    }

    private static (int ExitCode, string Output) Run(string fileName, string arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(fileName, arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };

        process.Start();

        // Read both pipes concurrently. Draining stdout to completion first
        // deadlocks if the child fills the stderr buffer while we are still
        // blocked on stdout — and this runs inside the merge gate, so a hang
        // there stalls the whole run instead of failing it.
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(PackTimeoutMs))
        {
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            Assert.Fail($"'{fileName} {arguments}' did not exit within {PackTimeoutMs} ms.");
        }

        Task.WaitAll([stdout, stderr], PackTimeoutMs);
        return (process.ExitCode, stdout.Result + stderr.Result);
    }
}
