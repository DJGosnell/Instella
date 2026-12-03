using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Runtime.UI.Widgets;
using Instella.Installer.Testing;

namespace Instella.Installer.Runtime.Tests.Services;

/// <summary>
/// The account surface around the built-in <c>service-account</c> page: the new
/// <see cref="ServiceAccount"/> kinds, the reserved flags, the masked <see cref="PasswordInput"/>
/// widget whose value never enters <see cref="PageState"/>, when the page is shown, and the check it
/// runs when the user presses Next.
/// </summary>
[NotInParallel("Environment")]
public class ServiceAccountPageTests
{
    private const string User = @"CORP\svc-app";
    private const string Password = "Pa55-w0rd-7f3c9e1d";

    private static InstallerBuilder App() => InstellaInstaller.Create()
        .WithApp("App", "com.example.app", new Version(1, 0))
        .WithExecutableName("App.exe")
        .WithElevation(ElevationMode.SystemWide);

    private static FrozenConfig Config(Action<WindowsBuilder> windows) =>
        ((InstellaInstallerImpl)App().OnWindows(windows).Build()).ConfigForTests;

    private static InstalledManifest Existing(string? account) => new()
    {
        AppName = "App",
        AppId = "com.example.app",
        Version = new Version(0, 9, 0),
        InstallDirectory = @"C:\App",
        ExecutableName = "App.exe",
        InstalledAt = DateTime.UtcNow,
        Files = [],
        Services = [new ManifestService("App.Svc", "App.exe", account, ManifestService.Automatic, true)],
    };

    // ---- ServiceAccount ----

    [Test]
    public async Task ManagedServiceAccount_KeepsTheName()
    {
        await Assert.That(ServiceAccount.ManagedServiceAccount(@"CORP\app$").ToString()).Contains(@"CORP\app$");
    }

    [Test]
    [Arguments("")]
    [Arguments(@"CORP\app")]
    [Arguments("app$")]
    public void ManagedServiceAccount_RefusesANameThatIsNotDomainBackslashNameDollar(string name)
    {
        Assert.ThrowsExactly<ArgumentException>(() => ServiceAccount.ManagedServiceAccount(name));
    }

    [Test]
    public async Task FromInstaller_AcceptsNoDefaultOrADefaultUser()
    {
        await Assert.That(ServiceAccount.FromInstaller()).IsNotNull();
        await Assert.That(ServiceAccount.FromInstaller(User)).IsNotNull();
    }

    // ---- reserved flags ----

    [Test]
    [Arguments("service-account")]
    [Arguments("--service-account")]
    [Arguments("service-password-file")]
    [Arguments("--service-password-file")]
    public async Task TheServiceAccountFlags_AreReserved(string name)
    {
        var builder = App();
        builder.AddCliFlag<string>(name, defaultValue: "");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("reserved");
    }

    [Test]
    public async Task APlainServicePasswordFlag_IsNotReserved_ItSimplyDoesNotExist()
    {
        await Assert.That(ReservedCliFlags.All).Contains("--service-account").And.Contains("--service-password-file");
        await Assert.That(ReservedCliFlags.All).DoesNotContain("--service-password");
    }

    // ---- PasswordInput ----

    [Test]
    public async Task PageBuilder_PasswordInput_AddsAMaskedWidget()
    {
        var spec = new PageBuilder("p").PasswordInput("pw", "Password:").Build();

        var widget = spec.Widgets.OfType<PasswordInput>().Single();
        await Assert.That(widget.Id).IsEqualTo("pw");
        await Assert.That(widget.Label).IsEqualTo("Password:");
    }

    [Test]
    public async Task MapCliFlag_OntoAPasswordInput_IsRefusedByBuild()
    {
        var builder = App()
            .AddPage("creds", p => p.PasswordInput("pw", "Password:"))
            .AddCliFlag<string>("pw")
            .MapCliFlag("pw", "creds.pw");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("creds.pw").And.Contains("PasswordInput");
    }

    [Test]
    public async Task SeedingAPage_PutsNothingInPageState_ForAPasswordInput()
    {
        var spec = new PageBuilder("p").TextInput("user", "User:", "alice").PasswordInput("pw", "Password:").Build();
        var state = new PageState();

        PreviewModeRunner.SeedWidgetDefaults(spec, state);

        await Assert.That(state.Snapshot().Keys).IsEquivalentTo(new[] { "user" });
    }

    [Test]
    public async Task AnEnteredPassword_IsNotReadableThroughPageState_AndIsClearedAfterUse()
    {
        var state = new PageState();
        var buffer = Password.ToCharArray();

        state.SetSecret("pw", buffer);

        using (Assert.Multiple())
        {
            await Assert.That(state.Text("pw")).IsEmpty();
            await Assert.That(state.Get<object?>("pw", null)).IsNull();
            await Assert.That(state.TryGet<object?>("pw", out _)).IsFalse();
            await Assert.That(state.Snapshot().Keys).DoesNotContain("pw");
            await Assert.That(string.Join("|", state.Snapshot().Values)).DoesNotContain(Password);
        }
        string? seen = null;
        state.UsePassword("pw", span => seen = new string(span));
        await Assert.That(seen).IsEqualTo(Password).Because("the author reads it through UsePassword only");

        state.ClearSecrets();

        await Assert.That(buffer).All(x => Equals(x, '\0')).Because("the buffer is zeroed");
        state.UsePassword("pw", span => seen = new string(span));
        await Assert.That(seen).IsEmpty();
    }

    // ---- when the built-in page is shown ----

    [Test]
    public async Task ThePage_IsShownOnAFirstInstall_WhenAServiceUsesFromInstaller()
    {
        var config = Config(w => w.AddService("App.Svc", s => s.RunAs(ServiceAccount.FromInstaller())));

        await Assert.That(ServiceAccountPage.IsShown(config, InstallerMode.FirstInstall, existing: null)).IsTrue();
    }

    [Test]
    public async Task ThePage_IsNeverShown_WithoutFromInstaller()
    {
        var config = Config(w => w.AddService("App.Svc", s => s.RunAs(ServiceAccount.ManagedServiceAccount(@"CORP\app$"))));

        await Assert.That(ServiceAccountPage.IsShown(config, InstallerMode.FirstInstall, existing: null)).IsFalse();
    }

    [Test]
    [Arguments(InstallerMode.Upgrade)]
    [Arguments(InstallerMode.Repair)]
    public async Task ThePage_IsNotShown_OnUpgradeOrRepair_WhenTheInstallationRecordsACustomAccount(InstallerMode mode)
    {
        var config = Config(w => w.AddService("App.Svc", s => s.RunAs(ServiceAccount.FromInstaller())));

        await Assert.That(ServiceAccountPage.IsShown(config, mode, Existing(User))).IsFalse();
    }

    [Test]
    [Arguments(InstallerMode.Upgrade)]
    [Arguments(InstallerMode.Repair)]
    public async Task ThePage_IsShown_OnUpgradeOrRepair_WhenTheInstallationRecordsAnotherKindOfAccount(InstallerMode mode)
    {
        var config = Config(w => w.AddService("App.Svc", s => s.RunAs(ServiceAccount.FromInstaller())));

        await Assert.That(ServiceAccountPage.IsShown(config, mode, Existing(account: null))).IsTrue().Because("the service ran as LocalSystem before: the installer must ask for the new account");
    }

    // ---- the check run on Next ----

    private static Task<string?> Check(FakeCredentialChecker checker, RecordingLogger log, string user, string password, string confirm) =>
        ServiceAccountPage.CheckAsync(user, password.ToCharArray(), confirm.ToCharArray(), checker, log, CancellationToken.None);

    [Test]
    public async Task ThePage_Blocks_UntilBothPasswordsMatchAndAreNotEmpty_WithoutTryingALogon()
    {
        var checker = new FakeCredentialChecker();
        checker.AddUser(User, Password);
        var log = new RecordingLogger(new RecordingSink());

        await Assert.That(await Check(checker, log, User, "", "")).IsNotNull();
        await Assert.That(await Check(checker, log, User, Password, Password + "x")).IsNotNull().And.Contains("match");
        await Assert.That(await Check(checker, log, "", Password, Password)).IsNotNull();
        await Assert.That(checker.Checks).IsEqualTo(0).Because("no logon is tried until the fields are complete");
    }

    [Test]
    public async Task ABadUserNameOrPassword_BlocksThePage_WithTheReason()
    {
        var checker = new FakeCredentialChecker();
        checker.AddUser(User, Password);
        var log = new RecordingLogger(new RecordingSink());

        var reason = await Check(checker, log, User, "wrong-one", "wrong-one");

        await Assert.That(reason).IsNotNull().And.Contains("user name or password").IgnoringCase();
        await Assert.That(checker.Checks).IsEqualTo(1);
    }

    [Test]
    public async Task RightCredentials_LetThePageGo()
    {
        var checker = new FakeCredentialChecker();
        checker.AddUser(User, Password);

        await Assert.That(await Check(checker, new RecordingLogger(new RecordingSink()), User, Password, Password)).IsNull();
    }

    [Test]
    public async Task ALogonTypeNotGranted_IsAccepted_AndLogged()
    {
        var checker = new FakeCredentialChecker();
        checker.AddUser(User, Password);
        checker.DenyLogonType(User);
        var sink = new RecordingSink();

        var reason = await Check(checker, new RecordingLogger(sink), User, Password, Password);

        await Assert.That(reason).IsNull().Because("a refusal other than a bad user name or password does not block");
        await Assert.That(sink.Entries.Select(e => e.Message)).Contains(x => x.Contains(User, StringComparison.Ordinal));
    }

    [Test]
    public async Task TheCheck_NeverLogsThePassword()
    {
        var checker = new FakeCredentialChecker();
        checker.AddUser(User, "something-else");
        var sink = new RecordingSink();
        var log = new RecordingLogger(sink);

        await Check(checker, log, User, Password, Password);
        checker.DenyLogonType(User);
        await Check(checker, log, User, Password, Password);

        await Assert.That(string.Join("\n", sink.Entries.Select(e => e.Message + " " + e.Exception))).DoesNotContain(Password);
    }
}
