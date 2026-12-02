using System.Reflection;
using Instella.CLI.Templates;
using NUnit.Framework;

namespace Instella.CLI.Tests;

/// <summary>
/// The CLI and the packages are released with separate versions (Version.props): a generated
/// installer project references the packages version, a generated CI workflow installs the CLI
/// version. Run with -p:InstellaCliVersion=... to check the two stay apart when they differ.
/// </summary>
[TestFixture]
public class ComponentVersionTests
{
    private string _dir = null!;

    private static string Expected(string key) =>
        typeof(ComponentVersionTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == key).Value!;

    [SetUp]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "instella-cli-version-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Test]
    public void PackageVersion_IsThePackagesVersionFromVersionProps()
    {
        Assert.That(ProjectTemplate.PackageVersion, Is.EqualTo(Expected("ExpectedPackagesVersion")));
    }

    [Test]
    public void CliVersion_IsTheCliVersionFromVersionProps_WithoutBuildMetadata()
    {
        Assert.That(ProjectTemplate.CliVersion, Is.EqualTo(Expected("ExpectedCliVersion")));
        Assert.That(ProjectTemplate.CliVersion, Does.Not.Contain("+"));
    }

    [Test]
    public async Task Init_ReferencesTheRuntimeAndBuildPackagesAtThePackagesVersion()
    {
        await ProjectTemplate.ExtractAsync(_dir, new TemplateOptions { AppName = "Demo", PublisherKey = "KEY" });
        var csproj = File.ReadAllText(Path.Combine(_dir, "Demo.Installer", "Demo.Installer.csproj"));
        var packages = Expected("ExpectedPackagesVersion");

        Assert.That(csproj, Does.Contain($"<PackageReference Include=\"Instella.Installer.Runtime\" Version=\"{packages}\" />"));
        Assert.That(csproj, Does.Contain($"<PackageReference Include=\"Instella.Installer.Build\" Version=\"{packages}\" />"));
    }

    [Test]
    public void CiInit_InstallsTheCliAtTheCliVersion()
    {
        var yaml = CiTemplate.Generate(new CiOptions
        {
            Host = CiHost.GitHub,
            Signing = CiSigning.Manual,
            AppProject = "src/Demo/Demo.csproj",
            InstallerProject = "src/Demo.Installer/Demo.Installer.csproj",
            PackageId = "com.example.demo",
            ServerUrl = "https://updates.example.com",
            AppName = "Demo",
        });

        Assert.That(yaml, Does.Contain($"dotnet tool install --global instella-cli --version {Expected("ExpectedCliVersion")}"));
    }
}
