using System.IO;

namespace Instella.Installer.Runtime.Tests.Services;

/// <summary>Custom and gMSA service accounts are documented: the services guide, the security model, llm.md and the packages release notes.</summary>
public class ServiceAccountDocsTests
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
    public async Task TheGuide_HasAnAccountsSection_CoveringAccountsFlagsTheVariableAndTheLogonRight()
    {
        var guide = Read("docs/windows-services.md");
        await Assert.That(guide).Contains("## Accounts");
        await Assert.That(guide).Contains("ManagedServiceAccount").And.Contains("FromInstaller");
        await Assert.That(guide).Contains("--service-account").And.Contains("--service-password-file");
        await Assert.That(guide).Contains("INSTELLA_SERVICE_PASSWORD").And.Contains("WithServicePasswordVariable");
        await Assert.That(guide).Contains("SeServiceLogonRight");
        await Assert.That(guide).Contains("no `--service-password`").IgnoringCase().Because("the guide says why there is no password flag");
    }

    [Test]
    public async Task TheSecurityModel_NotesCredentialHandling()
    {
        var security = Read("docs/security-model.md");
        await Assert.That(security).Contains("INSTELLA_SERVICE_PASSWORD").And.Contains("PasswordInput");
        await Assert.That(security).Contains("SeServiceLogonRight");
    }

    [Test]
    public async Task LlmMd_ListsTheReservedFlagsAndThePasswordWidget()
    {
        var llm = Read("llm.md");
        await Assert.That(llm).Contains("--service-account").And.Contains("--service-password-file");
        await Assert.That(llm).Contains("PasswordInput");
        await Assert.That(llm).Contains("ManagedServiceAccount").And.Contains("FromInstaller");
    }

    [Test]
    public async Task TheReleaseNotes_MentionTheAccountsAndTheNewReservedFlags()
    {
        var notes = Read("docs/releases/packages/0.1.0.md");
        await Assert.That(notes).Contains("FromInstaller").And.Contains("--service-account").And.Contains("--service-password-file");
    }
}
