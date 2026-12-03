using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Migrations;

namespace Instella.Installer.Runtime.Tests.Migrations;

/// <summary>
/// Reads and writes the installer is not allowed to do: every one fails the migration with the
/// reason (or, for a condition, skips it), never crashes, and BeforeCommit still undoes what it can.
/// </summary>
public class MigrationAccessDeniedTests
{
    private MigrationTestBed _bed = null!;
    private InstallContext _context = null!;

    [Before(Test)]
    public void SetUp()
    {
        _bed = new MigrationTestBed();
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.pdb");
    }

    private string OldFolder => _bed.PathOf(KnownFolder.LocalAppData, "ExampleApp");
    private string OldExe => _bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
    private string OldPdb => _bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.pdb");

    private async Task<MigrationExecutionResult> Run(Func<TestMigration, Task> body, MigrationTiming timing = MigrationTiming.AfterCommit,
        Func<TestMigration, Condition>? when = null)
    {
        _context = _bed.Context();
        var m = new TestMigration("denied", timing) { Body = (t, _) => body(t), WhenFactory = when ?? (_ => Condition.Always) };
        return await MigrationExecution.RunAsync(m, _context, CancellationToken.None);
    }

    private static MigrationFolder Old(TestMigration t) => t.Folder(KnownFolder.LocalAppData, "ExampleApp");

    // ---- Files -----------------------------------------------------------------------------

    [Test]
    public async Task DeletingFromAWriteProtectedFolder_FailsWithTheReason_AndDeletesNothing()
    {
        _bed.FileSystem.DenyWrites(OldFolder);
        var result = await Run(t => t.DeleteFilesAsync(Old(t), ["ExampleApp.exe", "ExampleApp.pdb"], default));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("could not delete").And.Contains("denied");
        await Assert.That(_bed.FileSystem.Exists(OldExe) && _bed.FileSystem.Exists(OldPdb)).IsTrue();
        await Assert.That(_context.Migrations.Completed).IsEmpty().Because("not recorded: it is tried again next time");
    }

    [Test]
    public async Task OneWriteProtectedFile_FailsAfterTheFilesBeforeIt()
    {
        _bed.FileSystem.DenyWrites(OldPdb);
        var result = await Run(t => t.DeleteFilesAsync(Old(t), ["ExampleApp.exe", "ExampleApp.pdb"], default));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("ExampleApp.pdb");
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsFalse().Because("AfterCommit is best effort: what was done stays done");
    }

    [Test]
    public async Task BeforeCommit_AWriteProtectedFile_RollsBackTheFilesAlreadyDeleted()
    {
        _bed.FileSystem.DenyWrites(OldPdb);
        var result = await Run(t => t.DeleteFilesAsync(Old(t), ["ExampleApp.exe", "ExampleApp.pdb"], default), MigrationTiming.BeforeCommit);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.RolledBack);
        await Assert.That(result.Reason).Contains("denied");
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsTrue().Because("restored from the undo copy");
        await Assert.That(_bed.FileSystem.Exists(OldPdb)).IsTrue();
    }

    [Test]
    public async Task BeforeCommit_AnUndoFolderThatCannotBeWritten_FailsBeforeDeletingAnything()
    {
        _bed.FileSystem.DenyWrites(Path.Combine(_bed.Root, "undo"));
        var result = await Run(t => t.DeleteFilesAsync(Old(t), ["ExampleApp.exe"], default), MigrationTiming.BeforeCommit);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.RolledBack);
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsTrue().Because("no undo copy, no delete");
    }

    [Test]
    public async Task BeforeCommit_AnUndoThatIsDenied_IsAWarning_NotACrash()
    {
        var result = await Run(async t =>
        {
            await t.DeleteFilesAsync(Old(t), ["ExampleApp.exe"], default);
            _bed.FileSystem.DenyWrites(OldFolder);   // the folder became read-only in the meantime
            throw new InvalidOperationException("custom code failed");
        }, MigrationTiming.BeforeCommit);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.RolledBack);
        await Assert.That(_bed.Log.Warnings).Contains(x => x.Contains("rollback: could not restore", StringComparison.Ordinal) && x.Contains("denied", StringComparison.Ordinal));

        // The undo copy is the only copy left: it must survive the rollback and the clean-up.
        var kept = _bed.FileSystem.EnumerateFiles(Path.Combine(_bed.Root, "undo", "denied")).ToList();
        await Assert.That(kept.Select(Path.GetFileName)).IsEquivalentTo(new string?[] { "0-ExampleApp.exe", "undo.json" }).Because("the copy, and the journal the next installer run retries from");
        kept.RemoveAll(k => k.EndsWith("undo.json", StringComparison.Ordinal));
        await Assert.That(_bed.Log.Warnings).Contains(x => x.Contains("are kept in", StringComparison.Ordinal) && x.Contains(Path.Combine(_bed.Root, "undo", "denied"), StringComparison.Ordinal));
        await Assert.That(_context.Migrations.UndoCopiesKept).IsTrue();
        foreach (var completion in _context.CompletionActions) await completion();
        await Assert.That(_bed.FileSystem.Exists(kept[0])).IsTrue().Because("the completion clean-up leaves kept copies alone");
    }

    [Test]
    public async Task BeforeCommit_AFullUndo_StillDeletesTheCopies()
    {
        var result = await Run(async t =>
        {
            await t.DeleteFilesAsync(Old(t), ["ExampleApp.exe"], default);
            throw new InvalidOperationException("custom code failed");
        }, MigrationTiming.BeforeCommit);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.RolledBack);
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsTrue();
        await Assert.That(_bed.FileSystem.DirectoryExists(Path.Combine(_bed.Root, "undo", "denied"))).IsFalse();
        await Assert.That(_context.Migrations.UndoCopiesKept).IsFalse();
    }

    [Test]
    public async Task AFolderWhoseContentsCannotBeListed_IsNotDeleted_AndFails()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/private/secret.dat");
        _bed.FileSystem.DenyReads(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/private"));
        var result = await Run(t => t.DeleteFolderIfEmptyAsync(Old(t), default));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("cannot be checked for Instella installations").And.Contains("denied");
        await Assert.That(_bed.FileSystem.DirectoryExists(OldFolder)).IsTrue();
    }

    [Test]
    public async Task AFolderThatCannotBeRemoved_IsLeftInPlace()
    {
        _bed.AddDirectory(KnownFolder.LocalAppData, "Empty");
        _bed.FileSystem.DenyWrites(_bed.PathOf(KnownFolder.LocalAppData, "Empty"));
        bool deleted = true;
        var result = await Run(async t => deleted = await t.DeleteFolderIfEmptyAsync(t.Folder(KnownFolder.LocalAppData, "Empty"), default));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Completed);
        await Assert.That(deleted).IsFalse();
        await Assert.That(_bed.Log.Lines).Contains(x => x.Contains("could not be removed", StringComparison.Ordinal) && x.Contains("denied", StringComparison.Ordinal));
    }

    [Test]
    public async Task AnUnreadableFolder_LooksAbsent_SoTheConditionSkips()
    {
        // File.Exists cannot tell "denied" from "absent"; conditions see an absent file.
        _bed.FileSystem.DenyReads(OldFolder);
        var result = await Run(t => t.DeleteFilesAsync(Old(t), ["ExampleApp.exe"], default),
            when: t => t.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe"));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Skipped);
        await Assert.That(_context.Migrations.Completed).IsEmpty();
    }

    [Test]
    public async Task AConditionThatCannotBeEvaluated_Skips_NeverFails()
    {
        _bed.FileSystemOverride = new ThrowingReads(_bed.FileSystem);
        foreach (var timing in new[] { MigrationTiming.BeforeCommit, MigrationTiming.AfterCommit })
        {
            var result = await Run(_ => Task.CompletedTask, timing, t => t.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe"));
            await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Skipped).Because(timing.ToString());
            await Assert.That(result.Reason).Contains("could not evaluate the condition").And.Contains("UnauthorizedAccessException");
        }
        await Assert.That(_bed.Log.Warnings).Contains(x => x.Contains("tried again the next time", StringComparison.Ordinal));
    }

    [Test]
    public async Task InTheInstallPipeline_ABeforeCommitConditionThatCannotBeRead_DoesNotFailTheInstall()
    {
        _bed.FileSystemOverride = new ThrowingReads(_bed.FileSystem);
        var context = _bed.Context();
        var step = new MigrationStep(new TestMigration("b", MigrationTiming.BeforeCommit)
            { WhenFactory = t => t.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe") });
        var result = await new StepExecutor([step]).ExecuteAsync(context, null, CancellationToken.None);
        await Assert.That(result.Success).IsTrue().Because(result.Error ?? string.Empty);
    }

    // ---- Registry --------------------------------------------------------------------------

    [Test]
    public async Task RepointingAWriteProtectedRunValue_FailsWithTheReason()
    {
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\"");
        _bed.Platform.DenyRegistryWrites(RegistryHive.CurrentUser, RunCommand.RunKey);
        var result = await Run(t => t.RepointRunValueAsync("ExampleApp", Old(t), default));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("could not write Run value 'ExampleApp'").And.Contains("denied");
        await Assert.That(_bed.RunValue("ExampleApp")).IsEqualTo($"\"{OldExe}\"");
    }

    [Test]
    public async Task DeletingAWriteProtectedRunValue_FailsWithTheReason()
    {
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\"");
        _bed.Platform.DenyRegistryWrites(RegistryHive.CurrentUser, RunCommand.RunKey);
        var result = await Run(t => t.DeleteRunValueAsync("ExampleApp", Old(t), default));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("could not delete Run value").And.Contains("denied");
        await Assert.That(_bed.RunValue("ExampleApp")).IsNotNull();
    }

    [Test]
    public async Task AnUnreadableRunKey_SkipsAConditionOnIt_EvenNegated()
    {
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\"");
        _bed.Platform.DenyRegistryReads(RegistryHive.CurrentUser, RunCommand.RunKey);
        var result = await Run(t => t.DeleteFilesAsync(Old(t), ["ExampleApp.exe"], default), when: t => !t.RunValueExists("ExampleApp"));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Skipped);
        await Assert.That(result.Reason).Contains("could not be read");
        await Assert.That(_bed.FileSystem.Exists(OldExe)).IsTrue();
    }

    [Test]
    [Arguments("repoint")]
    [Arguments("delete")]
    [Arguments("adopt")]
    public async Task AnUnreadableRunKey_FailsTheRunValueActions(string which)
    {
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\"");
        _bed.Platform.DenyRegistryReads(RegistryHive.CurrentUser, RunCommand.RunKey);
        var result = await Run(t => which switch
        {
            "repoint" => t.RepointRunValueAsync("ExampleApp", Old(t), default),
            "delete" => t.DeleteRunValueAsync("ExampleApp", Old(t), default),
            _ => t.AdoptRunValueAsync("ExampleApp", default),
        });
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("could not read Run value 'ExampleApp'").And.Contains("denied");
    }

    [Test]
    public async Task AFileThatCannotBeRead_FailsDeleteFiles_InsteadOfLookingAbsent()
    {
        _bed.FileSystem.DenyReads(OldPdb);
        var result = await Run(t => t.DeleteFilesAsync(Old(t), ["ExampleApp.pdb"], default));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
        await Assert.That(result.Reason).Contains("cannot be read");
    }

    [Test]
    public async Task AProcessLookupThatFails_FailsStopProcesses()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "Locked/app.exe");
        _bed.FileSystem.DenyReads(_bed.PathOf(KnownFolder.LocalAppData, "Locked"));
        var result = await Run(t => t.StopProcessesInAsync(t.Folder(KnownFolder.LocalAppData, "Locked"), default));
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.Failed);
    }

    [Test]
    public async Task AProgramThatCannotBeRead_IsNotRun()
    {
        _bed.AddFile(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe");
        _bed.FileSystem.DenyReads(_bed.PathOf(KnownFolder.ProgramFiles, "OldVendor"));
        var result = await Run(t => t.RunProgramAsync(_bed.PathOf(KnownFolder.ProgramFiles, "OldVendor/uninstall.exe"), [], [0], default));
        await Assert.That(result.Reason).Contains("cannot be read");
        await Assert.That(_bed.Programs.Runs).IsEmpty();
    }

    [Test]
    public async Task BeforeCommit_ARunValueThatCannotBeRestored_IsAWarning()
    {
        _bed.SetRunValue("ExampleApp", $"\"{OldExe}\"");
        var result = await Run(async t =>
        {
            await t.RepointRunValueAsync("ExampleApp", Old(t), default);
            _bed.Platform.DenyRegistryWrites(RegistryHive.CurrentUser, RunCommand.RunKey);
            throw new InvalidOperationException("custom code failed");
        }, MigrationTiming.BeforeCommit);
        await Assert.That(result.Outcome).IsEqualTo(MigrationRunOutcome.RolledBack);
        await Assert.That(_bed.Log.Warnings).Contains(x => x.Contains("rollback: could not restore Run value 'ExampleApp'", StringComparison.Ordinal));
    }

    [Test]
    public async Task Uninstall_AnAdoptedValueThatCannotBeDeleted_IsAWarning()
    {
        var installed = Path.Combine(_bed.InstallPath, "ExampleApp.exe");
        _bed.SetRunValue("ExampleApp", $"\"{installed}\"");
        _bed.Platform.DenyRegistryWrites(RegistryHive.CurrentUser, RunCommand.RunKey);
        var manifest = new InstalledManifest
        {
            AppName = "ExampleApp", AppId = "com.example.app", Version = new Version(2, 0, 0), InstallDirectory = _bed.InstallPath,
            ExecutableName = "ExampleApp.exe", InstalledAt = DateTime.UtcNow, Files = [], InstalledPerUser = true,
            AdoptedItems = [new ManifestAdoptedItem("run-value", "ExampleApp", true, "m")],
        };
        await MigrationPipeline.RemoveAdoptedItemsAsync(manifest, _bed.InstallPath, [], _bed.Platform, _bed.Log, CancellationToken.None);
        await Assert.That(_bed.Log.Warnings).Contains(x => x.Contains("could not remove Run value 'ExampleApp'", StringComparison.Ordinal) && x.Contains("denied", StringComparison.Ordinal));
    }

    /// <summary>A file system whose existence checks throw, as a broken network share or driver can.</summary>
    private sealed class ThrowingReads(IFileSystem inner) : IFileSystem
    {
        public bool Exists(string path) => throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");
        public bool DirectoryExists(string path) => throw new UnauthorizedAccessException($"Access to the path '{path}' is denied.");
        public Task<FileSystemResult> CopyFileAsync(string source, string dest, bool overwrite, CancellationToken ct) => inner.CopyFileAsync(source, dest, overwrite, ct);
        public Task<FileSystemResult> MoveFileAsync(string source, string dest, bool overwrite, CancellationToken ct) => inner.MoveFileAsync(source, dest, overwrite, ct);
        public Task<FileSystemResult> DeleteFileAsync(string path, CancellationToken ct) => inner.DeleteFileAsync(path, ct);
        public Task<FileSystemResult> CreateDirectoryAsync(string path, CancellationToken ct) => inner.CreateDirectoryAsync(path, ct);
        public Task<FileSystemResult> DeleteDirectoryAsync(string path, bool recursive, CancellationToken ct) => inner.DeleteDirectoryAsync(path, recursive, ct);
        public Task<FileSystemResult<byte[]>> ReadAllBytesAsync(string path, CancellationToken ct) => inner.ReadAllBytesAsync(path, ct);
        public Task<FileSystemResult> WriteAllBytesAsync(string path, byte[] data, CancellationToken ct) => inner.WriteAllBytesAsync(path, data, ct);
        public Task<FileSystemResult<Stream>> OpenReadAsync(string path, CancellationToken ct) => inner.OpenReadAsync(path, ct);
        public Task<FileSystemResult<Stream>> OpenWriteAsync(string path, CancellationToken ct) => inner.OpenWriteAsync(path, ct);
        public Task<string> ComputeSha256Async(string path, CancellationToken ct) => inner.ComputeSha256Async(path, ct);
        public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", bool recursive = false) => inner.EnumerateFiles(path, searchPattern, recursive);
        public long GetFileSize(string path) => inner.GetFileSize(path);
    }
}
