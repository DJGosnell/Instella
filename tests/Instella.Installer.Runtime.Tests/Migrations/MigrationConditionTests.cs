using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Testing;

namespace Instella.Installer.Runtime.Tests.Migrations;

/// <summary>Every migration condition, true and false, and how they combine.</summary>
public class MigrationConditionTests
{
    private MigrationTestBed _bed = null!;
    private TestMigration _m = null!;

    [Before(Test)]
    public void SetUp()
    {
        _bed = new MigrationTestBed();
        _m = new TestMigration();
    }

    private Task<(bool Value, string? Reason)> Eval(Condition c) => _bed.EvaluateAsync(c);

    // ---- Modes -----------------------------------------------------------------------------

    [Test]
    [Arguments(InstallerMode.FirstInstall, true, false, true, false, false)]
    [Arguments(InstallerMode.Upgrade, false, true, true, false, false)]
    [Arguments(InstallerMode.Repair, false, false, false, true, false)]
    [Arguments(InstallerMode.Uninstall, false, false, false, false, true)]
    public async Task ModeConditions_FollowTheMode(InstallerMode mode, bool first, bool upgrade, bool firstOrUpgrade, bool repair, bool uninstall)
    {
        _bed.Mode = mode;
        await Assert.That((await Eval(_m.IsFirstInstall())).Value).IsEqualTo(first);
        await Assert.That((await Eval(_m.IsUpgrade())).Value).IsEqualTo(upgrade);
        await Assert.That((await Eval(_m.IsFirstInstallOrUpgrade())).Value).IsEqualTo(firstOrUpgrade);
        await Assert.That((await Eval(_m.IsRepair())).Value).IsEqualTo(repair);
        await Assert.That((await Eval(_m.IsUninstall())).Value).IsEqualTo(uninstall);
    }

    [Test]
    public async Task AFalseMode_SaysWhatTheModeIs()
    {
        _bed.Mode = InstallerMode.Repair;
        await Assert.That((await Eval(_m.IsUpgrade())).Reason).IsEqualTo("IsUpgrade() is false (the mode is Repair)");
    }

    // ---- Versions --------------------------------------------------------------------------

    [Test]
    [Arguments("1.5", "<2.0", true)]
    [Arguments("2.0", "<2.0", false)]
    [Arguments("2", "<=2.0.0", true)]
    [Arguments("1.3", "=1.3.0", true)]
    [Arguments("1.3.0.0", "1.3", true)]
    [Arguments("1.4", "1.3", false)]
    [Arguments("1.0", ">=1.0 <2.0", true)]
    [Arguments("2.0", ">=1.0 <2.0", false)]
    [Arguments("0.9", ">=1.0 <2.0", false)]
    [Arguments("3.1", ">3", true)]
    [Arguments("7.7.7", "*", true)]
    public async Task UpgradingFrom_MatchesTheRange(string previous, string range, bool expected)
    {
        _bed.Mode = InstallerMode.Upgrade;
        _bed.PreviousVersion = Version.Parse(previous.Contains('.') ? previous : previous + ".0");
        await Assert.That((await Eval(_m.UpgradingFrom(range))).Value).IsEqualTo(expected);
    }

    [Test]
    [Arguments(InstallerMode.FirstInstall)]
    [Arguments(InstallerMode.Repair)]
    public async Task UpgradingFrom_IsFalseOutsideAnUpgrade(InstallerMode mode)
    {
        _bed.Mode = mode;
        _bed.PreviousVersion = mode == InstallerMode.Repair ? new Version(2, 0, 0) : null;
        var (value, reason) = await Eval(_m.UpgradingFrom("*"));
        await Assert.That(value).IsFalse();
        await Assert.That(reason).Contains("not an upgrade");
    }

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("one")]
    [Arguments("~1.0")]
    [Arguments(">=")]
    [Arguments("1.0 || 2.0")]
    [Arguments("v1.0")]
    public void UpgradingFrom_RefusesBadSyntax(string range)
    {
        Assert.ThrowsExactly<ArgumentException>(() => _m.UpgradingFrom(range));
    }

    [Test]
    public async Task UpgradingFrom_PrintsCanonically()
    {
        await Assert.That(_m.UpgradingFrom(">=1 <2.0").ToString()).IsEqualTo("UpgradingFrom(>=1.0.0 <2.0.0)");
    }

    // ---- Paths -----------------------------------------------------------------------------

    [Test]
    public async Task FileExists_AndFolderExists()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        await Assert.That((await Eval(_m.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe"))).Value).IsTrue();
        await Assert.That((await Eval(_m.FileExists(KnownFolder.LocalAppData, @"ExampleApp\ExampleApp.exe"))).Value).IsTrue().Because("either separator");
        await Assert.That((await Eval(_m.FileExists(KnownFolder.LocalAppData, "ExampleApp/Missing.exe"))).Value).IsFalse();
        await Assert.That((await Eval(_m.FileExists(KnownFolder.LocalAppData, "ExampleApp"))).Value).IsFalse().Because("a folder is not a file");
        await Assert.That((await Eval(_m.FolderExists(KnownFolder.LocalAppData, "ExampleApp"))).Value).IsTrue();
        await Assert.That((await Eval(_m.FolderExists(KnownFolder.LocalAppData, "Other"))).Value).IsFalse();
        await Assert.That((await Eval(_m.FileExists(KnownFolder.RoamingAppData, "ExampleApp/ExampleApp.exe"))).Value).IsFalse().Because("another root");
    }

    [Test]
    [Arguments(KnownFolder.ProgramFiles)]
    [Arguments(KnownFolder.ProgramFilesX86)]
    [Arguments(KnownFolder.ProgramData)]
    [Arguments(KnownFolder.RoamingAppData)]
    public async Task EveryKnownFolder_Resolves(KnownFolder root)
    {
        _bed.AddFile(root, "Vendor/app.exe");
        await Assert.That((await Eval(_m.FileExists(root, "Vendor/app.exe"))).Value).IsTrue();
    }

    [Test]
    public async Task StartMenuPrograms_FollowsTheScope()
    {
        _bed.FileSystem.AddFile(Path.Combine(_bed.UserStartMenu, "ExampleApp.lnk"), [1]);
        await Assert.That((await Eval(_m.FileExists(KnownFolder.StartMenuPrograms, "ExampleApp.lnk"))).Value).IsTrue();
        _bed.Scope = InstallationScope.SystemWide;
        await Assert.That((await Eval(_m.FileExists(KnownFolder.StartMenuPrograms, "ExampleApp.lnk"))).Value).IsFalse().Because("all users' Start menu");
        _bed.FileSystem.AddFile(Path.Combine(_bed.CommonStartMenu, "ExampleApp.lnk"), [1]);
        await Assert.That((await Eval(_m.FileExists(KnownFolder.StartMenuPrograms, "ExampleApp.lnk"))).Value).IsTrue();
    }

    [Test]
    public async Task InstallFolder_WorksInConditions()
    {
        _bed.AddFile(KnownFolder.InstallFolder, "legacy.cfg");
        await Assert.That((await Eval(_m.FileExists(KnownFolder.InstallFolder, "legacy.cfg"))).Value).IsTrue();
    }

    [Test]
    [Arguments(KnownFolder.LocalAppData)]
    [Arguments(KnownFolder.RoamingAppData)]
    public async Task PerUserFolders_CannotBeCheckedInAMachineInstall(KnownFolder root)
    {
        _bed.AddFile(root, "ExampleApp/ExampleApp.exe");
        _bed.Scope = InstallationScope.SystemWide;
        await Assert.That(await Unknown(_m.FileExists(root, "ExampleApp/ExampleApp.exe"))).Contains("per-user folder").And.Contains("machine-wide");
        await Assert.That(await Unknown(!_m.FileExists(root, "ExampleApp/ExampleApp.exe"))).Contains("per-user folder").Because("\"cannot check\" is never read as \"false\", so ! cannot make it true");
    }

    [Test]
    public async Task AFolderMissingOnThisPlatform_CannotBeChecked()
    {
        _bed.Folders.Remove(KnownFolder.ProgramFilesX86);
        await Assert.That(await Unknown(_m.FolderExists(KnownFolder.ProgramFilesX86, "Vendor"))).Contains("does not exist on this platform");
    }

    [Test]
    public async Task AnUnreadableFile_CannotBeChecked_UnderAnyOperator()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        _bed.FileSystem.DenyReads(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp"));
        await Assert.That(await Unknown(_m.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe"))).Contains("cannot be read");
        await Assert.That(await Unknown(!_m.FolderExists(KnownFolder.LocalAppData, "ExampleApp"))).Contains("cannot be read");
        await Assert.That(await Unknown(!_m.InstellaInstallationAt(KnownFolder.LocalAppData, "ExampleApp"))).Contains("cannot be read");
    }

    [Test]
    public async Task AnUnreadableRunKey_CannotBeChecked()
    {
        _bed.SetRunValue("ExampleApp", "\"C:\\x\\a.exe\"");
        _bed.Platform.DenyRegistryReads(Instella.Core.Platform.RegistryHive.CurrentUser, RunCommand.RunKey);
        await Assert.That(await Unknown(!_m.RunValueExists("ExampleApp"))).Contains("could not be read").And.Contains("denied");
        await Assert.That(await Unknown(!_m.RunValuePointsInto("ExampleApp", _m.Folder(KnownFolder.LocalAppData, "x")))).Contains("could not be read");
        await Assert.That(await Unknown(!_m.RegistryValueExists(Instella.Core.Platform.RegistryHive.CurrentUser, RunCommand.RunKey, "ExampleApp"))).Contains("could not be read");
    }

    [Test]
    public async Task AProcessLookupThatFails_CannotBeChecked()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        _bed.FileSystem.DenyReads(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp"));
        await Assert.That(await Unknown(!_m.ProcessRunningIn(_m.Folder(KnownFolder.LocalAppData, "ExampleApp")))).Contains("could not be found");
    }

    /// <summary>Asserts the condition cannot be evaluated, and returns why.</summary>
    private async Task<string> Unknown(Condition condition) =>
        (await Assert.ThrowsExactlyAsync<ConditionEvaluationException>(() => Eval(condition)))!.Message;

    [Test]
    public async Task InstellaInstallationAt_LooksForTheManifest()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        await Assert.That((await Eval(_m.InstellaInstallationAt(KnownFolder.LocalAppData, "ExampleApp"))).Value).IsFalse();
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/" + InstellaOwnedPaths.InstalledManifest, "{}");
        await Assert.That((await Eval(_m.InstellaInstallationAt(KnownFolder.LocalAppData, "ExampleApp"))).Value).IsTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments("../escape")]
    [Arguments("a/../../b")]
    [Arguments(@"C:\absolute")]
    [Arguments("/rooted")]
    [Arguments("wild*.exe")]
    [Arguments("what?.exe")]
    [Arguments("CON")]
    [Arguments("ads:stream")]
    public void UnsafeRelativePaths_AreRefusedWhenTheConditionIsBuilt(string relative)
    {
        Assert.ThrowsExactly<ArgumentException>(() => _m.FileExists(KnownFolder.LocalAppData, relative));
        Assert.ThrowsExactly<ArgumentException>(() => _m.Folder(KnownFolder.LocalAppData, relative));
    }

    // ---- Registry --------------------------------------------------------------------------

    [Test]
    public async Task RunValueExists_ReadsTheScopesRunKey()
    {
        await Assert.That((await Eval(_m.RunValueExists("ExampleApp"))).Value).IsFalse();
        _bed.SetRunValue("ExampleApp", "\"C:\\x\\ExampleApp.exe\"");
        await Assert.That((await Eval(_m.RunValueExists("ExampleApp"))).Value).IsTrue();
        _bed.Scope = InstallationScope.SystemWide;
        await Assert.That((await Eval(_m.RunValueExists("ExampleApp"))).Value).IsFalse().Because("HKCU's value is not HKLM's");
        _bed.SetRunValue("ExampleApp", "\"C:\\x\\ExampleApp.exe\"");
        await Assert.That((await Eval(_m.RunValueExists("ExampleApp"))).Value).IsTrue();
    }

    [Test]
    public async Task RunValuePointsInto_ComparesTheExecutablesFolder()
    {
        var oldExe = _bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        var folder = _m.Folder(KnownFolder.LocalAppData, "ExampleApp");
        await Assert.That((await Eval(_m.RunValuePointsInto("ExampleApp", folder))).Reason).Contains("no Run value");

        _bed.SetRunValue("ExampleApp", $"\"{oldExe}\" --tray");
        await Assert.That((await Eval(_m.RunValuePointsInto("ExampleApp", folder))).Value).IsTrue();

        _bed.SetRunValue("ExampleApp", $"\"{_bed.PathOf(KnownFolder.LocalAppData, "ExampleAppOther/ExampleApp.exe")}\"");
        await Assert.That((await Eval(_m.RunValuePointsInto("ExampleApp", folder))).Value).IsFalse().Because("a sibling sharing the prefix");

        _bed.SetRunValue("ExampleApp", "not a path");
        await Assert.That((await Eval(_m.RunValuePointsInto("ExampleApp", folder))).Value).IsFalse();
    }

    [Test]
    public async Task RunValuePointsInto_APerUserFolderInAMachineInstall_CannotBeChecked()
    {
        _bed.Scope = InstallationScope.SystemWide;
        _bed.SetRunValue("ExampleApp", $"\"{Path.Combine(_bed.Folders[KnownFolder.LocalAppData], "ExampleApp", "ExampleApp.exe")}\"");
        await Assert.That(await Unknown(_m.RunValuePointsInto("ExampleApp", _m.Folder(KnownFolder.LocalAppData, "ExampleApp")))).Contains("per-user folder");
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments(@"Run\Name")]
    public void RunValueNames_AreValidated(string? name)
    {
        Assert.Throws<ArgumentException>(() => _m.RunValueExists(name!));
    }

    [Test]
    public async Task RegistryValueExists_ByHive()
    {
        _bed.Platform.Registry.Set(RegistryHive.CurrentUser, @"Software\ExampleApp", "Theme", InstellaRegistryValueKind.String, "dark");
        _bed.Platform.Registry.Set(RegistryHive.LocalMachine, @"Software\ExampleApp", "Edition", InstellaRegistryValueKind.String, "pro");

        await Assert.That((await Eval(_m.RegistryValueExists(RegistryHive.CurrentUser, @"Software\ExampleApp", "Theme"))).Value).IsTrue();
        await Assert.That((await Eval(_m.RegistryValueExists(RegistryHive.CurrentUser, @"Software\ExampleApp", "Missing"))).Value).IsFalse();
        await Assert.That((await Eval(_m.RegistryValueExists(RegistryHive.LocalMachine, @"Software\ExampleApp", "Edition"))).Value).IsTrue();
        await Assert.That((await Eval(_m.RegistryValueExists(RegistryHive.AutoFromScope, @"Software\ExampleApp", "Theme"))).Value).IsTrue().Because("per-user → HKCU");

        _bed.Scope = InstallationScope.SystemWide;
        await Assert.That(await Unknown(_m.RegistryValueExists(RegistryHive.CurrentUser, @"Software\ExampleApp", "Theme"))).Contains("HKCU");
        await Assert.That((await Eval(_m.RegistryValueExists(RegistryHive.AutoFromScope, @"Software\ExampleApp", "Edition"))).Value).IsTrue().Because("machine → HKLM");
    }

    // ---- Processes -------------------------------------------------------------------------

    [Test]
    public async Task ProcessRunningIn_FindsProgramsHoldingFilesInTheFolder()
    {
        var folder = _m.Folder(KnownFolder.LocalAppData, "ExampleApp");
        var exe = _bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        await Assert.That((await Eval(_m.ProcessRunningIn(folder))).Value).IsFalse();

        _bed.Processes.Start(exe);
        var (value, reason) = await Eval(_m.ProcessRunningIn(folder));
        await Assert.That(value).IsTrue();
        await Assert.That(reason).Contains("ExampleApp.exe");
    }

    [Test]
    public async Task ProcessRunningIn_IgnoresProcessesThatAreNeverClosed()
    {
        var exe = _bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/shell.dll");
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/shell.dll");
        _bed.Processes.Start(exe, canClose: false);
        await Assert.That((await Eval(_m.ProcessRunningIn(_m.Folder(KnownFolder.LocalAppData, "ExampleApp")))).Value).IsFalse();
    }

    // ---- Platform, scope, custom -----------------------------------------------------------

    [Test]
    public async Task PlatformAndScope()
    {
        await Assert.That((await Eval(_m.IsWindows())).Value).IsTrue();
        await Assert.That((await Eval(_m.IsPerUserInstall())).Value).IsTrue();
        await Assert.That((await Eval(_m.IsMachineInstall())).Value).IsFalse();
        _bed.Scope = InstallationScope.SystemWide;
        _bed.Platform = new FakePlatformServices(TargetPlatform.Linux);
        await Assert.That((await Eval(_m.IsWindows())).Reason).Contains("Linux");
        await Assert.That((await Eval(_m.IsPerUserInstall())).Value).IsFalse();
        await Assert.That((await Eval(_m.IsMachineInstall())).Value).IsTrue();
    }

    [Test]
    public async Task ConditionFrom_SeesTheContext()
    {
        _bed.Mode = InstallerMode.Upgrade;
        _bed.PreviousVersion = new Version(1, 2, 0);
        var c = Condition.From(ctx => ctx.PreviousVersion == new Version(1, 2, 0) && ctx.AppId == "com.example.app", "custom check");
        await Assert.That((await Eval(c)).Value).IsTrue();
        await Assert.That(c.ToString()).IsEqualTo("custom check");
        await Assert.That((await Eval(Condition.From(_ => false))).Reason).IsEqualTo("custom condition is false");
    }

    [Test]
    public async Task AThrowingCustomCondition_IsNotFalse_ItThrows()
    {
        // "false" would become "true" under !, so a check that never completed must not have a value.
        var ex = await Assert.ThrowsExactlyAsync<ConditionEvaluationException>(() => Eval(Condition.From(_ => throw new InvalidOperationException("boom"), "fragile")));
        await Assert.That(ex!.Message).IsEqualTo("fragile threw InvalidOperationException: boom");
        await Assert.ThrowsExactlyAsync<ConditionEvaluationException>(() => Eval(!Condition.From(_ => throw new IOException("x"))));
    }

    [Test]
    [Arguments("not")]
    [Arguments("and")]
    [Arguments("or")]
    public async Task AMigrationWhoseCustomConditionThrows_IsSkipped_WhateverTheOperators(string shape)
    {
        var failing = Condition.From(_ => throw new UnauthorizedAccessException("denied"), "already migrated");
        var m = new TestMigration
        {
            WhenFactory = t => shape switch
            {
                "not" => t.IsFirstInstall() & !failing,
                "and" => !(failing & t.IsWindows()),
                _ => !(failing | t.IsRepair()),
            },
        };
        var result = await MigrationExecution.RunAsync(m, _bed.Context(), CancellationToken.None);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Skipped);
        await Assert.That(result.Reason).IsEqualTo("could not evaluate the condition: already migrated threw UnauthorizedAccessException: denied");
        await Assert.That(m.Executions).IsEqualTo(0).Because("the migration never acts on a check that did not complete");
    }

    [Test]
    public async Task Always_IsTrue()
    {
        await Assert.That((await Eval(Condition.Always)).Value).IsTrue();
    }

    // ---- Combinators -----------------------------------------------------------------------

    [Test]
    public async Task And_Or_Not_Combine_AndShortCircuit()
    {
        var evaluated = 0;
        var counting = Condition.From(_ => { evaluated++; return true; }, "counting");
        var no = Condition.From(_ => false, "no");

        await Assert.That((await Eval(no & counting)).Value).IsFalse();
        await Assert.That(evaluated).IsEqualTo(0).Because("& stops at the first false");
        await Assert.That((await Eval(Condition.Always | counting)).Value).IsTrue();
        await Assert.That(evaluated).IsEqualTo(0).Because("| stops at the first true");
        await Assert.That((await Eval(counting & Condition.Always)).Value).IsTrue();
        await Assert.That((await Eval(!no)).Value).IsTrue();
        await Assert.That((await Eval(!Condition.Always)).Reason).IsEqualTo("Always is true");
        await Assert.That((await Eval(no | no)).Reason).IsEqualTo("neither (no is false) nor (no is false)");
    }

    [Test]
    public async Task AFalseAnd_ReportsTheLeafThatWasFalse()
    {
        _bed.Mode = InstallerMode.Upgrade;
        var c = _m.IsFirstInstallOrUpgrade() & _m.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        await Assert.That((await Eval(c)).Reason).IsEqualTo("FileExists(LocalAppData/ExampleApp/ExampleApp.exe) is false");
    }

    [Test]
    public async Task Conditions_PrintReadably()
    {
        var folder = _m.Folder(KnownFolder.LocalAppData, "ExampleApp");
        var c = _m.IsFirstInstallOrUpgrade() & (_m.RunValueExists("A") | _m.ProcessRunningIn(folder)) & !_m.InstellaInstallationAt(KnownFolder.LocalAppData, "ExampleApp");
        await Assert.That(c.ToString()).IsEqualTo(
            "IsFirstInstallOrUpgrade() & (RunValueExists(A) | ProcessRunningIn(LocalAppData/ExampleApp)) & !InstellaInstallationAt(LocalAppData/ExampleApp)");
        await Assert.That((!(_m.IsRepair() & _m.IsWindows())).ToString()).IsEqualTo("!(IsRepair() & IsWindows())");
        await Assert.That(_m.RunValuePointsInto("A", folder).ToString()).IsEqualTo("RunValuePointsInto(A, LocalAppData/ExampleApp)");
        await Assert.That(_m.RegistryValueExists(RegistryHive.CurrentUser, @"Software\X", "V").ToString()).IsEqualTo(@"RegistryValueExists(CurrentUser\Software\X\V)");
        await Assert.That(folder.ToString()).IsEqualTo("LocalAppData/ExampleApp");
    }

    [Test]
    public async Task PossibleModes_FollowTheAlgebra()
    {
        await Assert.That(_m.IsUpgrade().PossibleModes).IsEqualTo(ModeSet.Upgrade);
        await Assert.That((_m.IsUpgrade() | _m.IsRepair()).PossibleModes).IsEqualTo(ModeSet.Upgrade | ModeSet.Repair);
        await Assert.That((_m.IsFirstInstallOrUpgrade() & _m.IsUpgrade()).PossibleModes).IsEqualTo(ModeSet.Upgrade);
        await Assert.That((!_m.IsUninstall()).PossibleModes).IsEqualTo(ModeSet.Install);
        await Assert.That((!(_m.IsUninstall() & _m.IsWindows())).PossibleModes).IsEqualTo(ModeSet.All).Because("! of a compound is conservative");
        await Assert.That(_m.UpgradingFrom("*").PossibleModes).IsEqualTo(ModeSet.Upgrade);
        await Assert.That((!_m.UpgradingFrom("*")).PossibleModes).IsEqualTo(ModeSet.All);
        await Assert.That(_m.IsWindows().PossibleModes).IsEqualTo(ModeSet.All);
    }

    [Test]
    public void CombiningNull_Throws()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => _ = Condition.Always & null!);
        Assert.ThrowsExactly<ArgumentNullException>(() => _ = null! | Condition.Always);
        Assert.ThrowsExactly<ArgumentNullException>(() => _ = !(Condition)null!);
        Assert.ThrowsExactly<ArgumentNullException>(() => Condition.From(null!));
    }

    [Test]
    public void ContextAndLog_ThrowOutsideARun()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = _m.Ctx);
    }

}
