using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Core.Processes;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Runtime.Tests.Transactions;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Migrations;

/// <summary>Every migration action: what it does, what it refuses, preview, and BeforeCommit undo.</summary>
public class MigrationActionTests
{
    private MigrationTestBed _bed = null!;
    private InstallContext _context = null!;

    [Before(Test)]
    public void SetUp()
    {
        _bed = new MigrationTestBed();
        _context = null!;
    }

    private string OldExe => _bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
    private string OldPdb => _bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.pdb");
    private string NewExe => Path.Combine(_bed.InstallPath, "ExampleApp.exe");

    private void SeedOldCopy()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.pdb");
    }

    private async Task<MigrationExecutionResult> Run(TestMigration m)
    {
        _context = _bed.Context();
        return await MigrationExecution.RunAsync(m, _context, CancellationToken.None);
    }

    private static TestMigration Body(Func<TestMigration, Task> body, MigrationTiming timing = MigrationTiming.AfterCommit) =>
        new("test", timing) { Body = (m, _) => body(m) };

    // ---- StopProcessesInAsync --------------------------------------------------------------

    [Test]
    public async Task StopProcesses_ClosesProgramsRunningFromTheFolder()
    {
        SeedOldCopy();
        _bed.Processes.Start(OldExe);
        var elsewhere = _bed.PathOf(KnownFolder.LocalAppData, "Other/Other.exe");
        _bed.AddFile(KnownFolder.LocalAppData, "Other/Other.exe");
        _bed.Processes.Start(elsewhere);

        var result = await Run(Body(m => m.StopProcessesInAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));

        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed).Because(result.Reason ?? string.Empty);
        await Assert.That(_bed.Processes.Closed).IsEquivalentTo(new[] { OldExe }, CollectionOrdering.Matching);
        await Assert.That(_bed.Processes.IsRunning(elsewhere)).IsTrue().Because("only processes from the folder");
        await Assert.That(result.Run.Actions.Single().Kind).IsEqualTo("stop-process");
    }

    [Test]
    public async Task StopProcesses_NothingRunning_IsFine()
    {
        SeedOldCopy();
        var result = await Run(Body(m => m.StopProcessesInAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed);
        await Assert.That(result.Run.Actions).IsEmpty();
    }

    [Test]
    public async Task StopProcesses_FailsWhenAProgramSurvives()
    {
        SeedOldCopy();
        _bed.Processes.Start(OldExe, closes: false);
        var result = await Run(Body(m => m.StopProcessesInAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("still running");
    }

    [Test]
    public async Task StopProcesses_SilentWithoutForceClose_ClosesNothing_AndFails()
    {
        SeedOldCopy();
        _bed.Processes.Start(OldExe);
        _bed.ForceClose = false;
        var result = await Run(Body(m => m.StopProcessesInAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("--force-close");
        await Assert.That(_bed.Processes.IsRunning(OldExe)).IsTrue();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StopProcesses_Interactive_AsksFirst(bool closed)
    {
        SeedOldCopy();
        _bed.Processes.Start(OldExe);
        _bed.ForceClose = false;
        var asked = 0;
        string? askedAbout = null;
        _bed.Prompt = (_, programs) => { asked++; askedAbout = programs.Single(); return closed ? AppRunningChoice.CloseAutomatically : AppRunningChoice.Cancel; };
        var result = await Run(Body(m => m.StopProcessesInAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(asked).IsEqualTo(1);
        await Assert.That(askedAbout).Contains("ExampleApp.exe");
        await Assert.That(_bed.Processes.IsRunning(OldExe)).IsEqualTo(!closed);
        await Assert.That(result.Outcome).IsEqualTo(closed ? MigrationRunOutcome.Completed : MigrationRunOutcome.Failed);
    }

    [Test]
    public async Task StopProcesses_NeverClosesExplorerOrServices()
    {
        SeedOldCopy();
        _bed.Processes.Start(OldExe, canClose: false);
        var result = await Run(Body(m => m.StopProcessesInAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed);
        await Assert.That(_bed.Processes.IsRunning(OldExe)).IsTrue();
    }

    // ---- Run values ------------------------------------------------------------------------

    [Test]
    public async Task RepointRunValue_PointsAtTheNewExecutable_KeepingTheArguments()
    {
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\" --tray");
        bool changed = false;
        var result = await Run(Body(async m => changed = await m.RepointRunValueAsync("ExampleApp", m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed).Because(result.Reason ?? string.Empty);
        await Assert.That(changed).IsTrue();
        await Assert.That(_bed.RunValue("ExampleApp")).IsEqualTo($"\"{NewExe}\" --tray");
    }

    [Test]
    public async Task RepointRunValue_LeavesAValuePointingElsewhere()
    {
        const string other = "\"C:\\Elsewhere\\ExampleApp.exe\"";
        _bed.SetRunValue("ExampleApp", other);
        bool changed = true;
        await Run(Body(async m => changed = await m.RepointRunValueAsync("ExampleApp", m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(changed).IsFalse();
        await Assert.That(_bed.RunValue("ExampleApp")).IsEqualTo(other);
    }

    [Test]
    public async Task RepointRunValue_MissingValue_ReturnsFalse()
    {
        bool changed = true;
        var result = await Run(Body(async m => changed = await m.RepointRunValueAsync("ExampleApp", m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed);
        await Assert.That(changed).IsFalse();
        await Assert.That(_bed.RunValue("ExampleApp")).IsNull().Because("nothing was created");
    }

    [Test]
    public async Task RepointRunValue_InAMachineInstall_UsesHklm()
    {
        _bed.Scope = InstallationScope.SystemWide;
        _bed.InstallPath = Path.Combine(_bed.Folders[KnownFolder.ProgramFiles], "ExampleApp");
        var oldMachineExe = _bed.PathOf(KnownFolder.ProgramFiles, "Vendor/ExampleApp.exe");
        _bed.SetRunValue("ExampleApp", $"\"{oldMachineExe}\"");
        await Run(Body(m => m.RepointRunValueAsync("ExampleApp", m.Folder(KnownFolder.ProgramFiles, "Vendor"), default)));
        await Assert.That(_bed.Platform.Registry.Get(RegistryHive.LocalMachine, RunCommand.RunKey, "ExampleApp")).IsEqualTo($"\"{Path.Combine(_bed.InstallPath, "ExampleApp.exe")}\"");
    }

    [Test]
    public async Task DeleteRunValue_OnlyWhenItPointsIntoTheFolder()
    {
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\"");
        _bed.SetRunValue("Other", "\"C:\\Elsewhere\\Other.exe\"");
        bool a = false, b = true, c = true;
        await Run(Body(async m =>
        {
            var folder = m.Folder(KnownFolder.LocalAppData, "ExampleApp");
            a = await m.DeleteRunValueAsync("ExampleApp", folder, default);
            b = await m.DeleteRunValueAsync("Other", folder, default);
            c = await m.DeleteRunValueAsync("Missing", folder, default);
        }));
        await Assert.That((a, b, c)).IsEqualTo((true, false, false));
        await Assert.That(_bed.RunValue("ExampleApp")).IsNull();
        await Assert.That(_bed.RunValue("Other")).IsNotNull();
    }

    [Test]
    public async Task AdoptRunValue_RecordsTheValueForUninstall()
    {
        _bed.SetRunValue("ExampleApp", $"\"{NewExe}\"");
        bool adopted = false, missing = true;
        await Run(Body(async m =>
        {
            adopted = await m.AdoptRunValueAsync("ExampleApp", default);
            missing = await m.AdoptRunValueAsync("Missing", default);
            await m.AdoptRunValueAsync("ExampleApp", default);
        }));
        await Assert.That((adopted, missing)).IsEqualTo((true, false));
        await Assert.That(_context.Migrations.Adopted).IsEquivalentTo(new[] { new ManifestAdoptedItem("run-value", "ExampleApp", true, "test") }, CollectionOrdering.Matching).Because("adopted once");
        await Assert.That(_bed.RunValue("ExampleApp")).IsEqualTo($"\"{NewExe}\"").Because("adoption writes nothing");
    }

    // ---- DeleteFilesAsync ------------------------------------------------------------------

    [Test]
    public async Task DeleteFiles_DeletesOnlyTheNamedFiles_AndSkipsMissingOnes()
    {
        SeedOldCopy();
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/settings.json");
        var count = 0;
        var result = await Run(Body(async m => count = await m.DeleteFilesAsync(
            m.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe", "ExampleApp.pdb", "Missing.dll"], default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed).Because(result.Reason ?? string.Empty);
        await Assert.That(count).IsEqualTo(2);
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsFalse();
        await Assert.That(_bed.FileSystem.Exists(OldPdb)).IsFalse();
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/settings.json"))).IsTrue();
    }

    [Test]
    public async Task DeleteFiles_AcceptsRelativePathsInsideTheFolder()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/lib/old.dll");
        await Run(Body(m => m.DeleteFilesAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["lib/old.dll"], default)));
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/lib/old.dll"))).IsFalse();
    }

    [Test]
    [Arguments("*.exe")]
    [Arguments("Example?pp.exe")]
    [Arguments("../Other/Other.exe")]
    [Arguments(@"C:\Windows\notepad.exe")]
    [Arguments("")]
    public async Task DeleteFiles_RefusesUnsafeNames_BeforeDeletingAnything(string bad)
    {
        SeedOldCopy();
        var result = await Run(Body(m => m.DeleteFilesAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe", bad], default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).StartsWith("DeleteFiles:");
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsTrue().Because("nothing deleted");
    }

    [Test]
    public async Task DeleteFiles_AFileThatCannotBeDeleted_FailsTheMigration()
    {
        SeedOldCopy();
        var faulty = new FaultInjectingFileSystem(_bed.FileSystem);
        faulty.Arm(1);
        _bed.FileSystemOverride = faulty;
        var result = await Run(Body(m => m.DeleteFilesAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe", "ExampleApp.pdb"], default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("injected fault");
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsFalse();
        await Assert.That(_bed.FileSystem.Exists(OldPdb)).IsTrue();
    }

    // ---- DeleteFolderIfEmptyAsync ----------------------------------------------------------

    [Test]
    public async Task DeleteFolderIfEmpty_OnlyWhenEmpty()
    {
        SeedOldCopy();
        bool first = true, second = false, missing = true;
        await Run(Body(async m =>
        {
            var folder = m.Folder(KnownFolder.LocalAppData, "ExampleApp");
            first = await m.DeleteFolderIfEmptyAsync(folder, default);
            await m.DeleteFilesAsync(folder, ["ExampleApp.exe", "ExampleApp.pdb"], default);
            second = await m.DeleteFolderIfEmptyAsync(folder, default);
            missing = await m.DeleteFolderIfEmptyAsync(m.Folder(KnownFolder.LocalAppData, "Nothing"), default);
        }));
        await Assert.That((first, second, missing)).IsEqualTo((false, true, false));
        await Assert.That(_bed.FileSystem.DirectoryExists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp"))).IsFalse();
    }

    [Test]
    public async Task DeleteFolderIfEmpty_KeepsAFolderWithFilesInSubfolders()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/logs/today.log");
        bool deleted = true;
        await Run(Body(async m => deleted = await m.DeleteFolderIfEmptyAsync(m.Folder(KnownFolder.LocalAppData, "ExampleApp"), default)));
        await Assert.That(deleted).IsFalse();
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/logs/today.log"))).IsTrue();
    }

    // ---- RunProgramAsync -------------------------------------------------------------------

    [Test]
    public async Task RunProgram_RunsWithTheArguments_AndReturnsTheExitCode()
    {
        _bed.AddFile(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe");
        var exe = _bed.PathOf(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe");
        _bed.Programs.ExitCode = 3010;
        var code = 0;
        var result = await Run(Body(async m => code = await m.RunProgramAsync(exe, ["/S", "/keepdata"], [0, 3010], default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed).Because(result.Reason ?? string.Empty);
        await Assert.That(code).IsEqualTo(3010);
        await Assert.That(_bed.Programs.Runs.Single().Exe).IsEquivalentTo(exe, CollectionOrdering.Matching);
        await Assert.That(_bed.Programs.Runs.Single().Args).IsEquivalentTo(new[] { "/S", "/keepdata" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task RunProgram_AnExitCodeOutsideTheList_Fails()
    {
        _bed.AddFile(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe");
        _bed.Programs.ExitCode = 1;
        var result = await Run(Body(m => m.RunProgramAsync(_bed.PathOf(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe"), [], [], default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("exited with 1; success is 0");
    }

    [Test]
    [Arguments("uninstall.exe")]
    [Arguments(@"OldVendor\uninstall.exe")]
    public async Task RunProgram_RefusesRelativePaths(string exe)
    {
        var result = await Run(Body(m => m.RunProgramAsync(exe, [], [0], default)));
        await Assert.That(result.Reason).Contains("is not a full path");
        await Assert.That(_bed.Programs.Runs).IsEmpty();
    }

    [Test]
    public async Task RunProgram_RefusesAMissingProgram()
    {
        var result = await Run(Body(m => m.RunProgramAsync(_bed.PathOf(KnownFolder.ProgramFiles, "Gone/uninstall.exe"), [], [0], default)));
        await Assert.That(result.Reason).Contains("does not exist");
        await Assert.That(_bed.Programs.Runs).IsEmpty();
    }

    // ---- Refusals --------------------------------------------------------------------------

    private async Task<string?> RefusalFor(KnownFolder root, string relative)
    {
        var result = await Run(Body(m => m.DeleteFilesAsync(m.Folder(root, relative), ["x.exe"], default)));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        return result.Reason;
    }

    [Test]
    public async Task Actions_RefuseTheInstallFolder()
    {
        await Assert.That(await RefusalFor(KnownFolder.InstallFolder, "sub")).Contains("for conditions only");
    }

    [Test]
    public async Task Actions_RefuseAFolderInsideTheInstallFolder()
    {
        await Assert.That(await RefusalFor(KnownFolder.LocalAppData, "Programs/ExampleApp/sub")).Contains("folder being installed, or inside it");
    }

    [Test]
    public async Task Actions_RefuseTheInstallFolderThroughAnotherRoot()
    {
        await Assert.That(await RefusalFor(KnownFolder.LocalAppData, "Programs/ExampleApp")).Contains("folder being installed");
    }

    [Test]
    public async Task Actions_RefuseAnAncestorOfTheInstallFolder()
    {
        _bed.InstallPath = _bed.PathOf(KnownFolder.LocalAppData, "Vendor/Apps/ExampleApp");
        await Assert.That(await RefusalFor(KnownFolder.LocalAppData, "Vendor")).Contains("contains the folder being installed");
    }

    [Test]
    [Arguments(KnownFolder.LocalAppData, "Programs")]
    [Arguments(KnownFolder.LocalAppData, "Microsoft")]
    [Arguments(KnownFolder.LocalAppData, "Packages")]
    [Arguments(KnownFolder.LocalAppData, "Temp")]
    [Arguments(KnownFolder.RoamingAppData, "Microsoft")]
    public async Task Actions_RefuseSharedSubfolders(KnownFolder root, string relative)
    {
        await Assert.That(await RefusalFor(root, relative)).Contains("protected folder");
    }

    [Test]
    public async Task Actions_RefuseAnAncestorOfAnotherKnownFolder()
    {
        // The fake Start menu lives under Roaming/Microsoft/Windows/Start Menu/Programs.
        await Assert.That(await RefusalFor(KnownFolder.RoamingAppData, "Microsoft/Windows")).Contains("protected folder");
    }

    [Test]
    public async Task Actions_RefuseAFolderHoldingAnInstellaInstallation()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/" + InstellaOwnedPaths.InstalledManifest, "{}");
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/x.exe");
        await Assert.That(await RefusalFor(KnownFolder.LocalAppData, "ExampleApp")).Contains("holds an Instella installation");
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/x.exe"))).IsTrue();
    }

    [Test]
    public async Task Actions_RefuseAFolderContainingANestedInstellaInstallation()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "Vendor/App/" + InstellaOwnedPaths.InstalledManifest, "{}");
        _bed.AddFile(KnownFolder.LocalAppData, "Vendor/App/App.exe");
        var appExe = _bed.PathOf(KnownFolder.LocalAppData, "Vendor/App/App.exe");
        _bed.Processes.Start(appExe);

        var delete = await Run(Body(m => m.DeleteFilesAsync(m.Folder(KnownFolder.LocalAppData, "Vendor"), ["App/App.exe"], default)));
        await Assert.That(delete.Reason).Contains("contains the Instella installation");
        await Assert.That(_bed.FileSystem.Exists(appExe)).IsTrue();

        var stop = await Run(Body(m => m.StopProcessesInAsync(m.Folder(KnownFolder.LocalAppData, "Vendor"), default)));
        await Assert.That(stop.Reason).Contains("contains the Instella installation");
        await Assert.That(_bed.Processes.IsRunning(appExe)).IsTrue().Because("its programs are not closed either");
    }

    [Test]
    public async Task Actions_RefuseAFolderInsideAnInstellaInstallation()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "Vendor/App/" + InstellaOwnedPaths.InstalledManifest, "{}");
        _bed.AddFile(KnownFolder.LocalAppData, "Vendor/App/cache/x.exe");
        await Assert.That(await RefusalFor(KnownFolder.LocalAppData, "Vendor/App/cache")).Contains("inside the Instella installation");
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "Vendor/App/cache/x.exe"))).IsTrue();
    }

    [Test]
    public async Task Actions_RefuseATreeThatCannotBeCheckedForInstallations()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "Vendor/x.exe");
        _bed.AddFile(KnownFolder.LocalAppData, "Vendor/private/y.dat");
        _bed.FileSystem.DenyReads(_bed.PathOf(KnownFolder.LocalAppData, "Vendor/private"));
        await Assert.That(await RefusalFor(KnownFolder.LocalAppData, "Vendor")).Contains("cannot be checked for Instella installations");
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "Vendor/x.exe"))).IsTrue();
    }

    [Test]
    public async Task Actions_RefusePerUserFoldersInAMachineInstall()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/x.exe");
        _bed.Scope = InstallationScope.SystemWide;
        await Assert.That(await RefusalFor(KnownFolder.LocalAppData, "ExampleApp")).Contains("per-user folder");
    }

    [Test]
    public async Task EveryFolderAction_RefusesTheSameWay()
    {
        var bad = (Func<TestMigration, MigrationFolder>)(m => m.Folder(KnownFolder.InstallFolder, "sub"));
        foreach (var action in new Func<TestMigration, Task>[]
                 {
                     m => m.StopProcessesInAsync(bad(m), default),
                     m => m.RepointRunValueAsync("ExampleApp", bad(m), default),
                     m => m.DeleteRunValueAsync("ExampleApp", bad(m), default),
                     m => m.DeleteFilesAsync(bad(m), ["x"], default),
                     m => m.DeleteFolderIfEmptyAsync(bad(m), default),
                 })
        {
            var result = await Run(Body(action));
            await Assert.That(result.Reason).Contains("refused").And.Contains("for conditions only");
        }
    }

    // ---- Preview ---------------------------------------------------------------------------

    [Test]
    public async Task Preview_ReportsEveryAction_AndChangesNothing()
    {
        SeedOldCopy();
        _bed.Processes.Start(OldExe);
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\"");
        _bed.AddFile(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe");
        _bed.Preview = true;
        var before = _bed.FileSystem.Snapshot().Keys.ToList();

        var result = await Run(Body(async m =>
        {
            var folder = m.Folder(KnownFolder.LocalAppData, "ExampleApp");
            await m.StopProcessesInAsync(folder, default);
            await Assert.That(await m.RepointRunValueAsync("ExampleApp", folder, default)).IsTrue();
            await Assert.That(await m.AdoptRunValueAsync("ExampleApp", default)).IsTrue();
            await Assert.That(await m.DeleteFilesAsync(folder, ["ExampleApp.exe", "ExampleApp.pdb"], default)).IsEqualTo(2);
            await Assert.That(await m.DeleteFolderIfEmptyAsync(folder, default)).IsTrue().Because("would be empty after the deletes");
            await Assert.That(await m.RunProgramAsync(_bed.PathOf(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe"), [], [0], default)).IsEqualTo(0);
            await Assert.That(await m.DeleteRunValueAsync("ExampleApp", folder, default)).IsTrue();
        }));

        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed).Because(result.Reason ?? string.Empty);
        await Assert.That(result.Run.Actions.Select(a => a.Kind)).IsEquivalentTo(new[]
        {
            "stop-process", "run-value-repoint", "run-value-adopt", "delete-file", "delete-file", "delete-folder", "run-program", "run-value-delete",
        }, CollectionOrdering.Matching);
        await Assert.That(result.Run.Actions.All(a => a.Preview)).IsTrue();
        await Assert.That(_bed.FileSystem.Snapshot().Keys).IsEquivalentTo(before);
        await Assert.That(_bed.Processes.IsRunning(OldExe)).IsTrue();
        await Assert.That(_bed.RunValue("ExampleApp")).IsEqualTo($"\"{OldExe}\"");
        await Assert.That(_bed.Programs.Runs).IsEmpty();
        await Assert.That(_context.Migrations.Adopted).IsEmpty();
        await Assert.That(_context.Migrations.Completed).IsEmpty().Because("a preview never records completion");
        await Assert.That(_bed.Log.Lines).Contains(x => x.Contains("preview: would delete-file", StringComparison.Ordinal));
    }

    // ---- BeforeCommit undo -----------------------------------------------------------------

    [Test]
    public async Task BeforeCommit_Failure_UndoesEveryAction_AndCallsRollback()
    {
        SeedOldCopy();
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\" --tray");
        _bed.SetRunValue("Helper", $"\"{_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/Helper.exe")}\"");
        var m = Body(async t =>
        {
            var folder = t.Folder(KnownFolder.LocalAppData, "ExampleApp");
            await t.RepointRunValueAsync("ExampleApp", folder, default);
            await t.DeleteRunValueAsync("Helper", folder, default);
            await t.AdoptRunValueAsync("ExampleApp", default);
            await t.DeleteFilesAsync(folder, ["ExampleApp.exe", "ExampleApp.pdb"], default);
            await t.DeleteFolderIfEmptyAsync(folder, default);
            throw new InvalidOperationException("custom code failed");
        }, MigrationTiming.BeforeCommit);

        var result = await Run(m);

        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.RolledBack);
        await Assert.That(result.Reason).IsEqualTo("custom code failed");
        await Assert.That(m.Rollbacks).IsEqualTo(1);
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsTrue();
        await Assert.That(_bed.FileSystem.Exists(OldPdb)).IsTrue();
        await Assert.That(_bed.RunValue("ExampleApp")).IsEqualTo($"\"{OldExe}\" --tray");
        await Assert.That(_bed.RunValue("Helper")).IsNotNull();
        await Assert.That(_context.Migrations.Adopted).IsEmpty();
        await Assert.That(_context.Migrations.Completed).IsEmpty();
        await Assert.That(_bed.FileSystem.DirectoryExists(Path.Combine(_bed.Root, "undo", "test"))).IsFalse().Because("the undo copies are gone");
    }

    [Test]
    public async Task BeforeCommit_Success_KeepsUndoCopies_UntilTheInstallCompletes()
    {
        SeedOldCopy();
        var m = Body(t => t.DeleteFilesAsync(t.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe"], default), MigrationTiming.BeforeCommit);
        var result = await Run(m);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed);
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsFalse();
        await Assert.That(_bed.FileSystem.DirectoryExists(Path.Combine(_bed.Root, "undo"))).IsTrue();
        await Assert.That(_context.CompletionActions).Count().IsEqualTo(1);

        await _context.CompletionActions.Single()();
        await Assert.That(_bed.FileSystem.DirectoryExists(Path.Combine(_bed.Root, "undo"))).IsFalse();
    }

    [Test]
    public async Task BeforeCommit_ALaterFailure_RollsTheMigrationBack()
    {
        SeedOldCopy();
        var m = Body(t => t.DeleteFilesAsync(t.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe"], default), MigrationTiming.BeforeCommit);
        var step = new MigrationStep(m);
        var context = _bed.Context();
        var executed = await new StepExecutor([step, new FailingStep()]).ExecuteAsync(context, null, CancellationToken.None);
        await Assert.That(executed.Success).IsFalse();
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsTrue().Because("restored");
        await Assert.That(m.Rollbacks).IsEqualTo(1);
        await Assert.That(context.Migrations.Records.Single().Outcome).IsEqualTo(MigrationRunOutcome.RolledBack);
        await Assert.That(context.Migrations.Completed).IsEmpty();
    }

    [Test]
    public async Task AfterCommit_Failure_UndoesNothing()
    {
        SeedOldCopy();
        var m = Body(async t =>
        {
            await t.DeleteFilesAsync(t.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe"], default);
            throw new InvalidOperationException("boom");
        });
        var result = await Run(m);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(m.Rollbacks).IsEqualTo(0).Because("RollbackAsync is for BeforeCommit only");
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsFalse().Because("best effort: what was done stays done");
    }

    // ---- Execution -------------------------------------------------------------------------

    [Test]
    public async Task Execution_RecordsCompletion_OnlyForRunOnceSuccesses()
    {
        var once = await Run(new TestMigration("once"));
        await Assert.That(_context.Migrations.Completed).IsEquivalentTo(new[] { "once" }, CollectionOrdering.Matching);
        await Assert.That(once.Outcome).IsEqualTo(MigrationRunOutcome.Completed);

        await Run(new TestMigration("every-time") { RunOnceValue = false });
        await Assert.That(_context.Migrations.Completed).IsEmpty();

        await Run(new TestMigration("skipped") { WhenFactory = t => t.IsUpgrade() });
        await Assert.That(_context.Migrations.Completed).IsEmpty();
        await Assert.That(_context.Migrations.Records.Single().Outcome).IsEqualTo(MigrationRunOutcome.Skipped);

        await Run(new TestMigration("failed") { Body = (_, _) => throw new IOException("nope") });
        await Assert.That(_context.Migrations.Completed).IsEmpty();
    }

    [Test]
    public async Task Execution_SkipsAMigrationTheInstallationAlreadyCompleted()
    {
        _bed.Mode = InstallerMode.Repair;
        _bed.PreviousVersion = new Version(2, 0, 0);
        _bed.PreviouslyCompleted = ["done"];
        var m = new TestMigration("done");
        var result = await Run(m);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.AlreadyCompleted);
        await Assert.That(m.Executions).IsEqualTo(0);

        var notOnce = new TestMigration("done") { RunOnceValue = false };
        await Run(notOnce);
        await Assert.That(notOnce.Executions).IsEqualTo(1).Because("RunOnce = false ignores the record");
    }

    [Test]
    public async Task Execution_LogsWithTheMigrationPrefix_AndASummary()
    {
        SeedOldCopy();
        await Run(new TestMigration("replace-old-copy")
        {
            DisplayNameValue = "Removing the old copy",
            Body = (t, _) => t.DeleteFilesAsync(t.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe"], default),
        });
        var lines = _bed.Log.Lines.Where(l => l.Contains("migration[")).ToList();
        await Assert.That(lines).All(x => x.Contains("migration[replace-old-copy]: ", StringComparison.Ordinal));
        await Assert.That(lines).Contains(x => x.Contains("start (Removing the old copy)", StringComparison.Ordinal));
        await Assert.That(lines).Contains(x => x.Contains("completed: delete-file", StringComparison.Ordinal));
    }

    [Test]
    public async Task Execution_LogsTheSkipReason()
    {
        await Run(new TestMigration { WhenFactory = t => t.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe") });
        await Assert.That(_bed.Log.Lines).Contains("INFO migration[test-migration]: skipped: FileExists(LocalAppData/ExampleApp/ExampleApp.exe) is false");
    }

    [Test]
    public async Task Execution_ContextAndLogAreAvailableInTheBody_NotAfter()
    {
        MigrationContext? seen = null;
        var m = new TestMigration { Body = (t, _) => { seen = t.Ctx; return Task.CompletedTask; } };
        await Run(m);
        await Assert.That(seen!.Mode).IsEqualTo(InstallerMode.FirstInstall);
        await Assert.That(seen.GetFolderPath(KnownFolder.LocalAppData)).IsEqualTo(_bed.Folders[KnownFolder.LocalAppData]);
        Assert.ThrowsExactly<InvalidOperationException>(() => _ = m.Ctx);
    }

    private sealed class FailingStep : IInstallStepExecution
    {
        public string Name => "fails";
        public InstallStage Stage => InstallStage.Finalize;
        public int Weight => 1;
        public Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken) =>
            Task.FromResult(StepResult.Fail("later step failed"));
    }
}
