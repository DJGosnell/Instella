using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Migrations;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Testing.Tests;

/// <summary>The public <see cref="MigrationHarness"/>, driven the way an app's tests would use it.</summary>
public class MigrationHarnessTests
{
    /// <summary>The anonymized case from the docs: a copy of ExampleApp installed without Instella.</summary>
    private sealed class ReplaceLegacyCopy : InstallMigration
    {
        public override string Id => "replace-pre-instella-copy";
        public override string DisplayName => "Removing the previous copy of ExampleApp";

        private MigrationFolder OldCopy => Folder(KnownFolder.LocalAppData, "ExampleApp");

        protected override Condition When() =>
            IsFirstInstallOrUpgrade()
            & FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe")
            & !InstellaInstallationAt(KnownFolder.LocalAppData, "ExampleApp");

        protected override async Task ExecuteAsync(CancellationToken ct)
        {
            await StopProcessesInAsync(OldCopy, ct);
            await RepointRunValueAsync("ExampleApp", OldCopy, ct);
            await DeleteFilesAsync(OldCopy, ["ExampleApp.exe", "ExampleApp.pdb"], ct);
            await DeleteFolderIfEmptyAsync(OldCopy, ct);
        }
    }

    private sealed class Delegated(string id, MigrationTiming timing, Func<Delegated, Condition> when, Func<Delegated, CancellationToken, Task> body)
        : InstallMigration
    {
        public override string Id => id;
        public override MigrationTiming Timing => timing;
        public override bool RunOnce => timing != MigrationTiming.Uninstall;
        public int Rollbacks { get; private set; }
        protected override Condition When() => when(this);
        protected override Task ExecuteAsync(CancellationToken ct) => body(this, ct);
        protected override Task RollbackAsync(CancellationToken ct) { Rollbacks++; return Task.CompletedTask; }
        public MigrationContext Ctx() => Context;
        public MigrationFolder F(KnownFolder root, string relative) => Folder(root, relative);
        public Condition Upgrading(string range) => UpgradingFrom(range);
        public Condition Uninstalling() => IsUninstall();
        public Condition Registry(RegistryHive hive, string key, string name) => RegistryValueExists(hive, key, name);
        public Task<int> Delete(MigrationFolder folder, params string[] names) => DeleteFilesAsync(folder, names, CancellationToken.None);
        public Task<int> Run(string exe) => RunProgramAsync(exe, ["/S"], [0], CancellationToken.None);
        public Task Stop(MigrationFolder folder) => StopProcessesInAsync(folder, CancellationToken.None);
        public Task<bool> Adopt(string name) => AdoptRunValueAsync(name, CancellationToken.None);
        public Task<bool> DeleteRun(string name, MigrationFolder folder) => DeleteRunValueAsync(name, folder, CancellationToken.None);
    }

    private static MigrationHarness OldCopyScenario()
    {
        var harness = MigrationHarness.For<ReplaceLegacyCopy>()
            .WithFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe", "old exe")
            .WithFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.pdb", "old pdb")
            .WithFile(KnownFolder.RoamingAppData, "ExampleApp/settings.json", "{}")
            .WithRunningProcess(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        return harness.WithRunValue("ExampleApp", $"\"{harness.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe")}\"");
    }

    [Test]
    public async Task TheOldCopy_IsReplaced()
    {
        var result = await OldCopyScenario().RunAsync();

        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Completed).Because(result.Error ?? result.SkipReason ?? "");
        await Assert.That(result.Ran).IsTrue();
        await Assert.That(result.RecordedAsCompleted).IsTrue();
        await Assert.That(result.StoppedProcesses.Single()).Contains("ExampleApp.exe");
        await Assert.That(result.DeletedFiles.Select(Path.GetFileName)).IsEquivalentTo(new string?[] { "ExampleApp.exe", "ExampleApp.pdb" }, CollectionOrdering.Matching);
        await Assert.That(result.FolderExists(KnownFolder.LocalAppData, "ExampleApp")).IsFalse();
        await Assert.That(result.FileExists(KnownFolder.RoamingAppData, "ExampleApp/settings.json")).IsTrue().Because("user data is never touched");
        await Assert.That(result.RunValue("ExampleApp")).IsEqualTo($"\"{result.PathOf(KnownFolder.InstallFolder, "ExampleApp.exe")}\"");
        await Assert.That(result.RegistryChanges.Single().Name).IsEqualTo("ExampleApp");
        await Assert.That(result.LogLines).Contains(m => m.Contains("migration[replace-pre-instella-copy]: completed", StringComparison.Ordinal));
    }

    [Test]
    public async Task WithoutTheOldCopy_ItIsSkipped_WithTheReason()
    {
        var result = await MigrationHarness.For<ReplaceLegacyCopy>().RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Skipped);
        await Assert.That(result.Ran).IsFalse();
        await Assert.That(result.SkipReason).IsEqualTo("FileExists(LocalAppData/ExampleApp/ExampleApp.exe) is false");
        await Assert.That(result.RecordedAsCompleted).IsFalse();
    }

    [Test]
    public async Task AnOldCopyThatIsAnInstellaInstallation_IsLeftAlone()
    {
        var result = await OldCopyScenario().WithInstellaInstallation(KnownFolder.LocalAppData, "ExampleApp").RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Skipped);
        await Assert.That(result.SkipReason).Contains("InstellaInstallationAt");
        await Assert.That(result.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe")).IsTrue();
    }

    [Test]
    public async Task AlreadyCompleted_IsSkipped()
    {
        var result = await OldCopyScenario().Mode(InstallerMode.Repair).AlreadyCompleted().RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.AlreadyCompleted);
        await Assert.That(result.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe")).IsTrue();
    }

    [Test]
    public async Task Preview_PlansEverything_AndChangesNothing()
    {
        var result = await OldCopyScenario().Preview().RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Completed);
        await Assert.That(result.PlannedActions).Count().IsEqualTo(5);
        await Assert.That(result.PlannedActions).All(a => a.StartsWith("would ", StringComparison.Ordinal));
        await Assert.That(result.DeletedFiles).IsEmpty();
        await Assert.That(result.StoppedProcesses).IsEmpty();
        await Assert.That(result.RegistryChanges).IsEmpty();
        await Assert.That(result.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe")).IsTrue();
        await Assert.That(result.RecordedAsCompleted).IsFalse();
    }

    [Test]
    public async Task AProgramThatWillNotClose_FailsTheMigration()
    {
        var harness = MigrationHarness.For<ReplaceLegacyCopy>()
            .WithRunningProcess(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe", closes: false);
        var result = await harness.RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Failed);
        await Assert.That(result.Error).Contains("still running");
        await Assert.That(result.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe")).IsTrue();
        await Assert.That(result.RecordedAsCompleted).IsFalse();
    }

    [Test]
    public async Task WithoutForceClose_ASilentInstallClosesNothing()
    {
        var result = await OldCopyScenario().ForceClose(false).RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Failed);
        await Assert.That(result.Error).Contains("--force-close");
    }

    [Test]
    public async Task Elevated_MeansAMachineInstall_WherePerUserFoldersAreOffLimits()
    {
        var result = await OldCopyScenario().Elevated().RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Skipped);
        await Assert.That(result.SkipReason).Contains("per-user folder");
    }

    [Test]
    public async Task FailLaterStep_RollsABeforeCommitMigrationBack()
    {
        Delegated? m = null;
        m = new Delegated("before", MigrationTiming.BeforeCommit, _ => Condition.Always,
            (t, _) => t.Delete(t.F(KnownFolder.ProgramData, "OldVendor"), "old.dll"));
        var result = await MigrationHarness.For(m).WithFile(KnownFolder.ProgramData, "OldVendor/old.dll").FailLaterStep().RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.RolledBack);
        await Assert.That(result.Error).IsEqualTo("a later step failed");
        await Assert.That(result.FileExists(KnownFolder.ProgramData, "OldVendor/old.dll")).IsTrue().Because("restored");
        await Assert.That(m.Rollbacks).IsEqualTo(1);
        await Assert.That(result.RecordedAsCompleted).IsFalse();
    }

    [Test]
    public async Task ABeforeCommitFailure_IsRolledBack()
    {
        var m = new Delegated("before", MigrationTiming.BeforeCommit, _ => Condition.Always, async (t, _) =>
        {
            await t.Delete(t.F(KnownFolder.ProgramData, "OldVendor"), "old.dll");
            throw new IOException("nope");
        });
        var result = await MigrationHarness.For(m).WithFile(KnownFolder.ProgramData, "OldVendor/old.dll").RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.RolledBack);
        await Assert.That(result.Error).IsEqualTo("nope");
        await Assert.That(result.FileExists(KnownFolder.ProgramData, "OldVendor/old.dll")).IsTrue();
    }

    [Test]
    public async Task PreviousVersion_MakesAnUpgrade()
    {
        var m = new Delegated("settings-v1", MigrationTiming.AfterCommit, t => t.Upgrading("<2.0"), (_, _) => Task.CompletedTask);
        await Assert.That((await MigrationHarness.For(m).PreviousVersion("1.4").RunAsync()).Outcome).IsEqualTo(MigrationOutcome.Completed);
        await Assert.That((await MigrationHarness.For(m).PreviousVersion("2.0").RunAsync()).Outcome).IsEqualTo(MigrationOutcome.Skipped);
        await Assert.That((await MigrationHarness.For(m).RunAsync()).SkipReason).Contains("not an upgrade");
    }

    [Test]
    public async Task AnUninstallMigration_RunsInUninstallMode()
    {
        var m = new Delegated("goodbye", MigrationTiming.Uninstall, t => t.Uninstalling(),
            async (t, _) => await t.DeleteRun("Helper", t.F(KnownFolder.LocalAppData, "ExampleAppHelper")));
        var harness = MigrationHarness.For(m).WithFile(KnownFolder.LocalAppData, "ExampleAppHelper/helper.exe");
        harness.WithRunValue("Helper", $"\"{harness.PathOf(KnownFolder.LocalAppData, "ExampleAppHelper/helper.exe")}\"");
        var result = await harness.RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Completed);
        await Assert.That(result.RunValue("Helper")).IsNull();
        await Assert.That(result.RecordedAsCompleted).IsFalse().Because("uninstall migrations are not run-once");
        await Assert.That(result.RegistryChanges.Single().After).IsNull();
    }

    [Test]
    public async Task Programs_AreRecorded_AndTheirExitCodeChecked()
    {
        var harness = MigrationHarness.For(new Delegated("old-uninstaller", MigrationTiming.AfterCommit, _ => Condition.Always,
            async (t, _) => await t.Run(Path.Combine(t.Ctx().GetFolderPath(KnownFolder.ProgramFiles)!, "OldVendor", "uninstall.exe"))));
        harness.WithFile(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe");
        var ok = await harness.RunAsync();
        await Assert.That(ok.Outcome).IsEqualTo(MigrationOutcome.Completed);
        await Assert.That(ok.ProgramsRun.Single()).EndsWith("uninstall.exe /S");

        var failed = await harness.ProgramExitCode(5).RunAsync();
        await Assert.That(failed.Outcome).IsEqualTo(MigrationOutcome.Failed);
        await Assert.That(failed.Error).Contains("exited with 5");
    }

    [Test]
    public async Task RegistryValues_CanBeSeeded_AndAdopted()
    {
        var m = new Delegated("adopt", MigrationTiming.AfterCommit,
            t => t.Registry(RegistryHive.CurrentUser, @"Software\ExampleApp", "Theme"),
            async (t, _) => await t.Adopt("ExampleApp"));
        var result = await MigrationHarness.For(m)
            .WithRegistryValue(RegistryHive.CurrentUser, @"Software\ExampleApp", "Theme", "dark")
            .WithRunValue("ExampleApp", "\"C:\\x\\ExampleApp.exe\"")
            .RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Completed);
        await Assert.That(result.AdoptedItems.Single()).IsEqualTo(new ManifestAdoptedItem("run-value", "ExampleApp", true, "adopt"));
        await Assert.That(result.RegistryChanges).IsEmpty().Because("adoption writes nothing");
    }

    [Test]
    public async Task WithFolder_AndWithApp()
    {
        var m = new Delegated("folder", MigrationTiming.AfterCommit, _ => Condition.Always, (_, _) => Task.CompletedTask);
        var harness = MigrationHarness.For(m).WithApp("Other", "com.other", "Other.exe").WithFolder(KnownFolder.ProgramData, "Other/cache");
        var result = await harness.RunAsync();
        await Assert.That(result.FolderExists(KnownFolder.ProgramData, "Other/cache")).IsTrue();
        await Assert.That(result.PathOf(KnownFolder.InstallFolder, "")).EndsWith(Path.Combine("Programs", "Other"));
    }

    [Test]
    public async Task AMigrationBuildWouldRefuse_IsRefusedHereToo()
    {
        var bad = new Delegated("Not Valid", MigrationTiming.AfterCommit, _ => Condition.Always, (_, _) => Task.CompletedTask);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => MigrationHarness.For(bad).RunAsync());
    }

    [Test]
    public async Task DenyWrites_OnTheOldCopy_FailsTheMigration_AndKeepsIt()
    {
        var result = await OldCopyScenario().DenyWrites(KnownFolder.LocalAppData, "ExampleApp").RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Failed);
        await Assert.That(result.Error).Contains("denied");
        await Assert.That(result.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.pdb")).IsTrue();
        await Assert.That(result.RecordedAsCompleted).IsFalse();
    }

    [Test]
    public async Task DenyReads_MakesTheOldCopyLookAbsent()
    {
        var result = await OldCopyScenario().DenyReads(KnownFolder.LocalAppData, "ExampleApp").RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Skipped);
        await Assert.That(result.SkipReason).Contains("FileExists");
    }

    [Test]
    public async Task DenyRunKeyWrites_FailsTheRepoint()
    {
        var result = await OldCopyScenario().DenyRunKeyWrites().RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Failed);
        await Assert.That(result.Error).Contains("could not write Run value");
        await Assert.That(result.RunValue("ExampleApp")).Contains(@"ExampleApp\ExampleApp.exe").Or.Contains("ExampleApp/ExampleApp.exe");
    }

    [Test]
    public async Task DenyRunKeyReads_FailsAnActionThatReadsIt()
    {
        var m = new Delegated("adopt", MigrationTiming.AfterCommit, _ => Condition.Always, async (t, _) => await t.Adopt("ExampleApp"));
        var result = await MigrationHarness.For(m).WithRunValue("ExampleApp", "\"C:\\x\\a.exe\"").DenyRunKeyReads().RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Failed);
        await Assert.That(result.Error).Contains("could not read Run value");
        await Assert.That(result.AdoptedItems).IsEmpty();
    }

    [Test]
    public async Task DenyRunKeyReads_SkipsTheOldCopyMigration()
    {
        // The ExampleApp migration repoints the Run value; it is never done on a guess.
        var result = await OldCopyScenario().DenyRunKeyReads().RunAsync();
        await Assert.That(result.Outcome).IsEqualTo(MigrationOutcome.Failed);
        await Assert.That(result.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe")).IsTrue().Because("stopped before deleting");
    }

    [Test]
    public void For_RefusesNull()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => MigrationHarness.For(null!));
    }
}

