using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Migrations;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Migrations;

/// <summary>Registration and <c>Build()</c> validation of install migrations.</summary>
public class MigrationBuilderTests
{
    private static InstallerBuilder App() => InstellaInstaller.Create().WithApp("ExampleApp", "com.example.app", new Version(1, 0));

    private static FrozenConfig Config(InstallerBuilder builder) => ((InstellaInstallerImpl)builder.Build()).ConfigForTests;

    private static string BuildError(InstallerBuilder builder) =>
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build())!.Message;

    private sealed class Registered : InstallMigration
    {
        public override string Id => "registered";
        protected override Condition When() => IsFirstInstall();
        protected override Task ExecuteAsync(CancellationToken ct) => Task.CompletedTask;
    }

    [Test]
    public async Task AddMigrationOfT_CreatesTheClass_AndFreezesIt()
    {
        var config = Config(App().AddMigration<Registered>());
        await Assert.That(config.MigrationsOrEmpty.Single()).IsTypeOf<Registered>();
    }

    [Test]
    public async Task AddMigrationInstance_KeepsTheInstance()
    {
        var m = new TestMigration("instance");
        await Assert.That(Config(App().AddMigration(m)).MigrationsOrEmpty.Single()).IsSameReferenceAs(m);
    }

    [Test]
    public async Task WithoutMigrations_TheConfigHasNone()
    {
        var config = Config(App());
        await Assert.That(config.MigrationsOrEmpty).IsEmpty();
        await Assert.That(config.AppManagedRunValuesOrEmpty).IsEmpty();
    }

    [Test]
    public async Task Migrations_AreSortedByTimingOrderAndId_WhateverTheRegistrationOrder()
    {
        var all = new[]
        {
            new TestMigration("z-after", MigrationTiming.AfterCommit),
            new TestMigration("uninstall", MigrationTiming.Uninstall) { RunOnceValue = false, WhenFactory = m => m.IsUninstall() },
            new TestMigration("a-after", MigrationTiming.AfterCommit),
            new TestMigration("late-before", MigrationTiming.BeforeCommit, order: 5),
            new TestMigration("early-after", MigrationTiming.AfterCommit, order: -1),
            new TestMigration("b-before", MigrationTiming.BeforeCommit),
        };
        var expected = new[] { "b-before", "late-before", "early-after", "a-after", "z-after", "uninstall" };
        for (var seed = 0; seed < 5; seed++)
        {
            var shuffled = all.OrderBy(_ => Random.Shared.Next()).ToList();
            var builder = App();
            foreach (var m in shuffled) builder.AddMigration(m);
            await Assert.That(Config(builder).MigrationsOrEmpty.Select(m => m.Id)).IsEquivalentTo(expected, CollectionOrdering.Matching);
        }
    }

    [Test]
    [Arguments("")]
    [Arguments("Upper")]
    [Arguments("-leading")]
    [Arguments("trailing.")]
    [Arguments("has space")]
    [Arguments("slash/id")]
    [Arguments("colon:id")]
    public async Task InvalidIds_AreRefused(string id)
    {
        await Assert.That(BuildError(App().AddMigration(new TestMigration(id)))).Contains("the id must be");
    }

    [Test]
    public async Task AnIdLongerThan64_IsRefused()
    {
        await Assert.That(BuildError(App().AddMigration(new TestMigration(new string('a', 65))))).Contains("the id must be");
        await Assert.That(() => App().AddMigration(new TestMigration(new string('a', 64))).Build()).ThrowsNothing();
    }

    [Test]
    [Arguments("a")]
    [Arguments("replace-pre-instella-copy")]
    [Arguments("v1.2_settings")]
    public async Task ValidIds_AreAccepted(string id)
    {
        await Assert.That(() => App().AddMigration(new TestMigration(id)).Build()).ThrowsNothing();
    }

    [Test]
    public async Task DuplicateIds_AreRefused_AcrossTimings()
    {
        var error = BuildError(App()
            .AddMigration(new TestMigration("same", MigrationTiming.BeforeCommit))
            .AddMigration(new TestMigration("same", MigrationTiming.AfterCommit)));
        await Assert.That(error).Contains("same id");
    }

    [Test]
    public async Task ABlankDisplayName_IsRefused()
    {
        await Assert.That(BuildError(App().AddMigration(new TestMigration { DisplayNameValue = " " }))).Contains("DisplayName");
    }

    [Test]
    public async Task AnUndefinedTiming_IsRefused()
    {
        await Assert.That(BuildError(App().AddMigration(new TestMigration { TimingValue = (MigrationTiming)42 }))).Contains("Timing 42");
    }

    [Test]
    public async Task AnUninstallMigration_MustNotBeRunOnce()
    {
        await Assert.That(BuildError(App().AddMigration(new TestMigration("u", MigrationTiming.Uninstall) { RunOnceValue = true }))).Contains("RunOnce must be false");
        await Assert.That(new TestMigration("u", MigrationTiming.Uninstall).RunOnce).IsFalse().Because("the default for uninstall migrations");
        await Assert.That(new TestMigration("i").RunOnce).IsTrue().Because("the default for install migrations");
    }

    [Test]
    public async Task WhenReadingContext_IsRefused_WithTheRule()
    {
        var m = new TestMigration { WhenFactory = t => t.Ctx.Mode == InstallerMode.Upgrade ? Condition.Always : Condition.Always };
        await Assert.That(BuildError(App().AddMigration(m))).Contains("When() may only compose conditions");
    }

    [Test]
    public async Task AnInvalidVersionRange_IsABuildError()
    {
        var m = new TestMigration { WhenFactory = t => t.UpgradingFrom(">=one") };
        await Assert.That(BuildError(App().AddMigration(m))).Contains("invalid condition");
    }

    [Test]
    public async Task AnInstallMigrationThatOnlyRunsOnUninstall_IsRefused()
    {
        var m = new TestMigration { WhenFactory = t => t.IsUninstall() & t.IsWindows() };
        await Assert.That(BuildError(App().AddMigration(m))).Contains("would never run");
    }

    [Test]
    public async Task AnUninstallMigrationThatNeedsAnUpgrade_IsRefused()
    {
        var m = new TestMigration("u", MigrationTiming.Uninstall) { RunOnceValue = false, WhenFactory = t => t.UpgradingFrom("<2.0") };
        await Assert.That(BuildError(App().AddMigration(m))).Contains("would never run");
    }

    [Test]
    public async Task ContradictoryModes_AreRefused()
    {
        var m = new TestMigration { WhenFactory = t => t.IsFirstInstall() & t.IsRepair() };
        await Assert.That(BuildError(App().AddMigration(m))).Contains("would never run");
    }

    [Test]
    public async Task ReachableModeCombinations_AreAccepted()
    {
        await Assert.That(() => App().AddMigration(new TestMigration("a") { WhenFactory = t => !t.IsUninstall() }).Build()).ThrowsNothing();
        await Assert.That(() => App().AddMigration(new TestMigration("b") { WhenFactory = t => t.IsUninstall() | t.IsRepair() }).Build()).ThrowsNothing();
        await Assert.That(() => App().AddMigration(new TestMigration("c", MigrationTiming.Uninstall)
            { RunOnceValue = false, WhenFactory = t => !(t.IsRepair() & t.IsWindows()) }).Build()).ThrowsNothing();
    }

    [Test]
    public async Task UserStepsMayNotUseTheMigrationPrefix()
    {
        var builder = App().AddStep("migration:mine", s => s.Execute((_, _, _) => Task.FromResult(StepResult.Ok)).NoRollbackNeeded("test"));
        await Assert.That(BuildError(builder)).Contains("reserved for migrations");
    }

    [Test]
    public async Task AppManagedAutoStart_IsRecorded_OnceEach()
    {
        var config = Config(App().WithAppManagedAutoStart("ExampleApp").WithAppManagedAutoStart("exampleapp").WithAppManagedAutoStart("Helper"));
        await Assert.That(config.AppManagedRunValuesOrEmpty).IsEquivalentTo(new[] { "ExampleApp", "Helper" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("")]
    [Arguments("  ")]
    [Arguments(@"Run\ExampleApp")]
    public void AppManagedAutoStart_RefusesBadNames(string name)
    {
        Assert.ThrowsExactly<ArgumentException>(() => App().WithAppManagedAutoStart(name));
    }

    [Test]
    public async Task AppManagedAutoStart_MayNotNameInstellasOwnValue()
    {
        await Assert.That(BuildError(App().WithAutoStart().WithAppManagedAutoStart("com.example.app"))).Contains("WithAutoStart()");
        await Assert.That(() => App().WithAppManagedAutoStart("com.example.app").Build()).ThrowsNothing().Because("fine without WithAutoStart");
    }

    [Test]
    public void AddMigration_RefusesNull()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => App().AddMigration(null!));
    }
}
