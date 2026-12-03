using System.Reflection;
using Instella.CLI.Templates;

namespace Instella.CLI.Tests;

/// <summary>
/// The CLI and the packages are released with separate versions (Version.props): a generated
/// installer project references the packages version, a generated CI workflow installs the CLI
/// version. Run with -p:InstellaCliVersion=... to check the two stay apart when they differ.
/// </summary>
public class ComponentVersionTests
{
    private string _dir = null!;

    private static string Expected(string key) =>
        typeof(ComponentVersionTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == key).Value!;

    [Before(Test)]
    public void SetUp()
    {
        _dir = Path.Combine(Path.GetTempPath(), "instella-cli-version-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    [After(Test)]
    public void TearDown()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Test]
    public async Task PackageVersion_IsThePackagesVersionFromVersionProps()
    {
        await Assert.That(ProjectTemplate.PackageVersion).IsEqualTo(Expected("ExpectedPackagesVersion"));
    }

    [Test]
    public async Task CliVersion_IsTheCliVersionFromVersionProps_WithoutBuildMetadata()
    {
        await Assert.That(ProjectTemplate.CliVersion).IsEqualTo(Expected("ExpectedCliVersion"));
        await Assert.That(ProjectTemplate.CliVersion).DoesNotContain("+");
    }

    [Test]
    public async Task Init_ReferencesTheRuntimeAndBuildPackagesAtThePackagesVersion()
    {
        await ProjectTemplate.ExtractAsync(_dir, new TemplateOptions { AppName = "Demo", PublisherKey = "KEY" });
        var csproj = File.ReadAllText(Path.Combine(_dir, "Demo.Installer", "Demo.Installer.csproj"));
        var packages = Expected("ExpectedPackagesVersion");

        await Assert.That(csproj).Contains($"<PackageReference Include=\"Instella.Installer.Runtime\" Version=\"{packages}\" />");
        await Assert.That(csproj).Contains($"<PackageReference Include=\"Instella.Installer.Build\" Version=\"{packages}\" />");
    }

    [Test]
    public async Task CiInit_InstallsTheCliAtTheCliVersion()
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

        await Assert.That(yaml).Contains($"dotnet tool install --global instella-cli --version {Expected("ExpectedCliVersion")}");
    }
}
