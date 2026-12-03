using System;
using System.IO;

namespace Instella.Installer.Runtime.Tests.Services;

/// <summary>The Windows services feature is documented: its own guide, llm.md and the packages release notes.</summary>
public class ServiceDocsTests
{
    private static string Repo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Instella.sln")))
            dir = dir.Parent;
        if (dir is null) Assert.Fail("the repository root (Instella.sln) was not found");
        return dir!.FullName;
    }

    private static string Read(string relative)
    {
        var path = Path.Combine(Repo(), relative);
        if (!File.Exists(path)) Assert.Fail($"{relative} does not exist");
        return File.ReadAllText(path);
    }

    [Test]
    public async Task TheGuide_CoversTheBuilderTheStepsExit16AndSecurity()
    {
        var guide = Read("docs/windows-services.md");
        await Assert.That(guide).Contains("AddService").And.Contains("ServiceBuilder").And.Contains("RunAs").And.Contains("StartFailureIsWarning");
        await Assert.That(guide).Contains("register-services").And.Contains("stop-services").And.Contains("start-services");
        await Assert.That(guide).Contains("InstallServiceFailed").And.Contains("16");
        await Assert.That(guide).Contains("SystemWide");
        await Assert.That(guide).Contains("## Security").IgnoringCase();
    }

    [Test]
    public async Task LlmMd_DescribesTheBuilderTheStepsAndExit16()
    {
        var llm = Read("llm.md");
        await Assert.That(llm).Contains("AddService(");
        await Assert.That(llm).Contains("`register-services`").And.Contains("`stop-services`").And.Contains("`start-services`");
        await Assert.That(llm).Contains("InstallServiceFailed");
        await Assert.That(llm).Contains("docs/windows-services.md");
    }

    [Test]
    public async Task AddServicesApiDoc_SaysUninstallStopsAndDeletesTheService()
    {
        var builders = Read("src/Instella.Installer.Runtime/Builders/PlatformBuilders.cs");
        await Assert.That(builders).DoesNotContain("uninstall leaves the service registered");
        await Assert.That(builders).Contains("uninstall stops and deletes it");
    }

    [Test]
    public async Task TheGuide_CoversUninstallUpdatesRecoveryAndExits26And33()
    {
        var guide = Read("docs/windows-services.md");
        await Assert.That(guide).Contains("UpdateServiceFailed").And.Contains("UninstallServiceFailed");
        await Assert.That(guide).Contains("marked for deletion");
        await Assert.That(guide).Contains("--recover");
        await Assert.That(guide).DoesNotContain("do not stop, reconfigure or delete services yet");
        await Assert.That(Read("llm.md")).Contains("UpdateServiceFailed").And.Contains("UninstallServiceFailed");
    }

    [Test]
    public async Task TheReleaseNotes_MentionWindowsServices()
    {
        await Assert.That(Read("docs/releases/packages/0.1.0.md")).Contains("AddService");
    }
}
