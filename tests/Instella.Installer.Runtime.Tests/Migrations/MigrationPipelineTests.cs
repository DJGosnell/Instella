using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Core;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Installation.BuiltIn;
using Instella.Installer.Runtime.Installation.Builders;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Runtime.Runners;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Migrations;

/// <summary>Migrations inside the real install pipeline: position, run-once, failure rules, manifest.</summary>
public class MigrationPipelineTests
{
    private MigrationTestBed _bed = null!;

    [Before(Test)]
    public void SetUp() => _bed = new MigrationTestBed();

    private static InstallerBuilder App(string version = "2.0") =>
        InstellaInstaller.Create().WithApp("ExampleApp", "com.example.app", Version.Parse(version)).WithExecutableName("ExampleApp.exe");

    private static FrozenConfig Config(InstallerBuilder builder) => ((InstellaInstallerImpl)builder.Build()).ConfigForTests;

    private static IReadOnlyList<IInstallStepExecution> Steps(FrozenConfig config) =>
        StepOrdering.BuildOrderedSteps(OfflineInstallRunner.BuildDefaultSteps(), config.UserSteps, config.MigrationsOrEmpty);

    private static StepExecuteAsync Ok => (_, _, _) => Task.FromResult(StepResult.Ok);

    private static MemoryStream Payload()
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in new Dictionary<string, string> { ["ExampleApp.exe"] = "new exe", ["lib/core.dll"] = "dll" })
            {
                using var s = zip.CreateEntry(path).Open();
                s.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        ms.Position = 0;
        return ms;
    }

    /// <summary>Installs <paramref name="config"/> through the built-in pipeline on the bed's fakes.</summary>
    private async Task<(ExecutionResult Result, InstallContext Context)> InstallAsync(FrozenConfig config, CancellationToken ct = default)
    {
        var existing = await new InstallManifestWriter(_bed.FileSystem).ReadAsync(_bed.InstallPath, CancellationToken.None);
        var mode = existing is null ? InstallerMode.FirstInstall
            : existing.Version == config.AppVersion ? InstallerMode.Repair : InstallerMode.Upgrade;
        var options = new InstallOptions { InstallPath = _bed.InstallPath, Elevation = ElevationMode.PerUser };
        var context = InstallContextFactory.Create(config, mode, _bed.InstallPath, options, _bed.Platform, _bed.FileSystem, _bed.Log,
            payload: Payload(), existing: existing);
        context.Migrations = _bed.Runtime();
        var result = await new StepExecutor(Steps(config)).ExecuteAsync(context, null, ct);
        context.PayloadArchive?.Dispose();
        return (result, context);
    }

    private Task<InstalledManifest?> ManifestAsync() =>
        new InstallManifestWriter(_bed.FileSystem).ReadAsync(_bed.InstallPath, CancellationToken.None);

    // ---- Position --------------------------------------------------------------------------

    [Test]
    public async Task BeforeCommit_RunsJustBeforeWriteManifest_AfterCommit_RunsLast()
    {
        var config = Config(App()
            .AddStep("user-register", s => s.Execute(Ok).NoRollbackNeeded("t"))
            .AddStep("user-finalize", s => s.InStage(InstallStage.Finalize).Execute(Ok).NoRollbackNeeded("t"))
            .AddStep("user-before-manifest", s => s.InStage(InstallStage.Finalize).Before("write-manifest").Execute(Ok).NoRollbackNeeded("t"))
            .AddMigration(new TestMigration("after-b"))
            .AddMigration(new TestMigration("after-a"))
            .AddMigration(new TestMigration("before", MigrationTiming.BeforeCommit))
            .AddMigration(new TestMigration("uninstall-only", MigrationTiming.Uninstall) { RunOnceValue = false }));
        var names = Steps(config).Select(s => s.Name).ToList();

        int At(string name) => names.IndexOf(name);
        await Assert.That(At("migration:before")).IsEqualTo(At("write-manifest") - 1);
        await Assert.That(At("migration:before")).IsGreaterThan(At("user-register"));
        await Assert.That(At("migration:before")).IsGreaterThan(At("user-before-manifest"));
        await Assert.That(At("migration:before")).IsGreaterThan(At("register-uninstall-entry"));
        await Assert.That(names.TakeLast(2)).IsEquivalentTo(new[] { "migration:after-a", "migration:after-b" }, CollectionOrdering.Matching).Because("sorted by id, after everything");
        await Assert.That(At("user-finalize")).IsGreaterThan(At(CommitTransactionStep.StepName));
        await Assert.That(names).DoesNotContain("migration:uninstall-only");
    }

    [Test]
    public async Task WithoutMigrations_TheStepListIsUnchanged()
    {
        var config = Config(App());
        await Assert.That(Steps(config).Select(s => s.Name)).IsEquivalentTo(StepOrdering.BuildOrderedSteps(OfflineInstallRunner.BuildDefaultSteps(), config.UserSteps).Select(s => s.Name), CollectionOrdering.Matching);
    }

    [Test]
    public async Task TheProgressPage_ShowsTheDisplayName()
    {
        var config = Config(App().AddMigration(new TestMigration("replace-old-copy") { DisplayNameValue = "Removing the previous copy" }));
        await Assert.That(StepDisplayNames.Map(Steps(config))["migration:replace-old-copy"]).IsEqualTo("Removing the previous copy");
    }

    [Test]
    public async Task PreviewLists_IncludeMigrations()
    {
        var config = Config(App().AddMigration(new TestMigration("m")));
        await Assert.That(PreviewStepLists.Build(config, InstallerMode.FirstInstall).Select(s => s.Name)).Contains("migration:m");
        await Assert.That(new SimulatedStepExecutor(PreviewStepLists.Build(config, InstallerMode.Upgrade), PreviewSpeed.Fast, "migration:m")).IsNotNull().Because("--preview-fail can name a migration step");
    }

    // ---- Run-once and the manifest ---------------------------------------------------------

    [Test]
    public async Task CompletedMigrations_ReachTheInstalledManifest()
    {
        var before = new TestMigration("before", MigrationTiming.BeforeCommit);
        var after = new TestMigration("after");
        var (result, _) = await InstallAsync(Config(App().AddMigration(before).AddMigration(after)
            .AddMigration(new TestMigration("not-applicable") { WhenFactory = t => t.IsUpgrade() })
            .AddMigration(new TestMigration("every-time") { RunOnceValue = false })));

        await Assert.That(result.Success).IsTrue().Because(result.Error ?? string.Empty);
        await Assert.That((await ManifestAsync())!.CompletedMigrations).IsEquivalentTo(new[] { "after", "before" }, CollectionOrdering.Matching);
        await Assert.That(_bed.Log.Lines).Contains(x => x.Contains("migrations: 3 completed (before, after, every-time), 1 skipped (not-applicable)", StringComparison.Ordinal));
    }

    [Test]
    public async Task ACompletedMigration_NeverRunsAgain_AcrossRepairAndUpgrade()
    {
        var m = new TestMigration("once");
        await InstallAsync(Config(App().AddMigration(m)));
        await Assert.That(m.Executions).IsEqualTo(1);

        var (repair, ctx) = await InstallAsync(Config(App().AddMigration(m)));
        await Assert.That(repair.Success).IsTrue().Because(repair.Error ?? string.Empty);
        await Assert.That(ctx.Mode).IsEqualTo(InstallerMode.Repair);
        await Assert.That(m.Executions).IsEqualTo(1).Because("a repair keeps the record");

        var added = new TestMigration("added-in-3");
        var (upgrade, _) = await InstallAsync(Config(App("3.0").AddMigration(m).AddMigration(added)));
        await Assert.That(upgrade.Success).IsTrue().Because(upgrade.Error ?? string.Empty);
        await Assert.That(m.Executions).IsEqualTo(1);
        await Assert.That(added.Executions).IsEqualTo(1);
        await Assert.That((await ManifestAsync())!.CompletedMigrations).IsEquivalentTo(new[] { "added-in-3", "once" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AnUpgradeWithoutTheMigration_KeepsItsRecord()
    {
        await InstallAsync(Config(App().AddMigration(new TestMigration("dropped-later"))));
        await InstallAsync(Config(App("3.0")));
        await Assert.That((await ManifestAsync())!.CompletedMigrations).IsEquivalentTo(new[] { "dropped-later" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AMigrationSkippedByItsCondition_RunsOnALaterInstall()
    {
        var m = new TestMigration("later") { WhenFactory = t => t.FileExists(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe") };
        await InstallAsync(Config(App().AddMigration(m)));
        await Assert.That((await ManifestAsync())!.CompletedMigrations).IsNull();

        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        await InstallAsync(Config(App().AddMigration(m)));
        await Assert.That(m.Executions).IsEqualTo(1);
        await Assert.That((await ManifestAsync())!.CompletedMigrations).IsEquivalentTo(new[] { "later" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AppManagedAutoStart_AndAdoptions_ReachTheManifest()
    {
        _bed.SetRunValue("Adopted", "\"C:\\x\\a.exe\"");
        var config = Config(App().WithAppManagedAutoStart("ExampleApp")
            .AddMigration(new TestMigration("adopter") { Body = (t, _) => t.AdoptRunValueAsync("Adopted", default) }));
        await InstallAsync(config);
        await Assert.That((await ManifestAsync())!.AdoptedItems).IsEquivalentTo(new[]
        {
            new ManifestAdoptedItem("run-value", "ExampleApp", true, "app-managed"),
            new ManifestAdoptedItem("run-value", "Adopted", true, "adopter"),
        }, CollectionOrdering.Matching);

        // A later version without either keeps them for uninstall.
        await InstallAsync(Config(App("3.0")));
        await Assert.That((await ManifestAsync())!.AdoptedItems).Count().IsEqualTo(2);
    }

    // ---- Failure rules ---------------------------------------------------------------------

    [Test]
    public async Task AnAfterCommitFailure_IsAWarning_AndTheInstallIsKept()
    {
        var failing = new TestMigration("fails") { Body = (_, _) => throw new IOException("disk said no") };
        var (result, _) = await InstallAsync(Config(App().AddMigration(failing)));

        await Assert.That(result.Success).IsTrue().Because(result.Error ?? string.Empty);
        var record = result.Steps.Single(s => s.Name == "migration:fails");
        await Assert.That(record.Outcome).IsEqualTo(StepOutcome.SucceededWithWarnings);
        await Assert.That(record.Warnings!.Single()).Contains("disk said no");
        await Assert.That(_bed.FileSystem.Exists(Path.Combine(_bed.InstallPath, "ExampleApp.exe"))).IsTrue().Because("committed");
        var manifest = (await ManifestAsync())!;
        await Assert.That(manifest.CompletedMigrations).IsNull().Because("a failure is not recorded; it runs again next time");
        await Assert.That(_bed.Log.Warnings).Contains(x => x.Contains("migration[fails]: failed: disk said no", StringComparison.Ordinal));
    }

    [Test]
    public async Task ABeforeCommitFailure_FailsTheInstall_AndRollsItBack()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        var failing = new TestMigration("fails", MigrationTiming.BeforeCommit)
        {
            Body = async (t, _) =>
            {
                await t.DeleteFilesAsync(t.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe"], default);
                throw new IOException("disk said no");
            },
        };
        var (result, _) = await InstallAsync(Config(App().AddMigration(failing)));

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Error).IsEqualTo("migration 'fails' failed: disk said no");
        await Assert.That(failing.Rollbacks).IsEqualTo(1);
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe"))).IsTrue().Because("undone");
        await Assert.That(await ManifestAsync()).IsNull().Because("the commit never happened");
        await Assert.That(_bed.FileSystem.Exists(Path.Combine(_bed.InstallPath, "ExampleApp.exe"))).IsFalse();
    }

    [Test]
    public async Task ALaterFailure_RollsABeforeCommitMigrationBack()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        var m = new TestMigration("before", MigrationTiming.BeforeCommit)
        {
            Body = (t, _) => t.DeleteFilesAsync(t.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe"], default),
        };
        var after = new TestMigration("after");
        var config = Config(App().AddMigration(m).AddMigration(after)
            .AddStep("fails-after-commit", s => s.InStage(InstallStage.Finalize)
                .Execute((_, _, _) => Task.FromResult(StepResult.Fail("custom step failed"))).NoRollbackNeeded("t")));

        var (result, _) = await InstallAsync(config);

        await Assert.That(result.Success).IsFalse();
        await Assert.That(m.Rollbacks).IsEqualTo(1);
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe"))).IsTrue();
        await Assert.That(after.Executions).IsEqualTo(0).Because("AfterCommit migrations run only once everything else succeeded");
    }

    [Test]
    public async Task CancellingAfterTheCommit_SkipsAfterCommitMigrations_AndKeepsTheInstall()
    {
        using var cts = new CancellationTokenSource();
        var after = new TestMigration("after");
        var config = Config(App().AddMigration(after)
            .AddStep("cancel", s => s.InStage(InstallStage.Finalize).Execute((_, _, _) =>
            {
                cts.Cancel();
                return Task.FromResult(StepResult.Ok);
            }).NoRollbackNeeded("t")));

        var (result, _) = await InstallAsync(config, cts.Token);

        await Assert.That(result.Success).IsTrue().Because(result.Error ?? string.Empty);
        await Assert.That(after.Executions).IsEqualTo(0);
        await Assert.That(result.Steps.Single(s => s.Name == "migration:after").Outcome).IsEqualTo(StepOutcome.Skipped);
        await Assert.That(await ManifestAsync()).IsNotNull();
    }

    [Test]
    public async Task ABestEffortStepThatThrows_NeverFailsTheInstall()
    {
        var steps = new List<IInstallStepExecution>(Steps(Config(App()))) { new ThrowingBestEffortStep() };
        var options = new InstallOptions { InstallPath = _bed.InstallPath, Elevation = ElevationMode.PerUser };
        var context = InstallContextFactory.Create(Config(App()), InstallerMode.FirstInstall, _bed.InstallPath, options, _bed.Platform,
            _bed.FileSystem, _bed.Log, payload: Payload());
        var result = await new StepExecutor(steps).ExecuteAsync(context, null, CancellationToken.None);
        await Assert.That(result.Success).IsTrue().Because(result.Error ?? string.Empty);
        await Assert.That(result.Steps.Last().Outcome).IsEqualTo(StepOutcome.SucceededWithWarnings);
    }

    [Test]
    public async Task UndoCopies_AreDeleted_WhenAFailurePastAPointOfNoReturnKeepsTheMigration()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        var m = new TestMigration("before", MigrationTiming.BeforeCommit)
        {
            Body = (t, _) => t.DeleteFilesAsync(t.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe"], default),
        };
        var config = Config(App().AddMigration(m)
            .AddStep("ponr", s => s.Execute(Ok).NoRollbackNeeded("t").PointOfNoReturn("data converted"))
            .AddStep("fails-later", s => s.InStage(InstallStage.Finalize).After("ponr")
                .Execute((_, _, _) => Task.FromResult(StepResult.Fail("custom step failed"))).NoRollbackNeeded("t")));

        var (result, _) = await InstallAsync(config);

        await Assert.That(result.Success).IsFalse();
        await Assert.That(m.Rollbacks).IsEqualTo(0).Because("rollback stops at the point of no return; the migration stands");
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe"))).IsFalse();
        await Assert.That(_bed.FileSystem.DirectoryExists(Path.Combine(_bed.Root, "undo"))).IsFalse().Because("no orphaned undo copies in %TEMP%");
    }

    [Test]
    public async Task UndoCopies_AreDeleted_OnceTheInstallSucceeds()
    {
        _bed.AddFile(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe");
        var m = new TestMigration("before", MigrationTiming.BeforeCommit)
        {
            Body = (t, _) => t.DeleteFilesAsync(t.Folder(KnownFolder.LocalAppData, "ExampleApp"), ["ExampleApp.exe"], default),
        };
        var (result, _) = await InstallAsync(Config(App().AddMigration(m)));
        await Assert.That(result.Success).IsTrue().Because(result.Error ?? string.Empty);
        await Assert.That(_bed.FileSystem.Exists(_bed.PathOf(KnownFolder.LocalAppData, "ExampleApp/ExampleApp.exe"))).IsFalse();
        await Assert.That(_bed.FileSystem.DirectoryExists(Path.Combine(_bed.Root, "undo"))).IsFalse();
    }

    private sealed class ThrowingBestEffortStep : IInstallStepExecution, IBestEffortStep
    {
        public string Name => "throws";
        public InstallStage Stage => InstallStage.Finalize;
        public int Weight => 1;
        public bool IsBestEffort => true;
        public Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("bug");
    }
}
