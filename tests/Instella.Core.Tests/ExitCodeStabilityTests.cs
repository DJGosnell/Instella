using Instella.Core.Installation;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests;

/// <summary>
/// Integer values of <see cref="InstellaExitCode"/> are the public contract
/// scripts rely on. Reordering or renumbering silently breaks enterprise
/// deployment scripts that branch on <c>%errorlevel%</c>. Lock the values down
/// with explicit assertions so any future edit is caught at test time.
/// </summary>
public class ExitCodeStabilityTests
{
    // Read through a call so the values are checked at run time; asserting a constant directly is refused by the analyzer.
    private static int Code(InstellaExitCode code) => (int)code;

    [Test] public async Task Success_Is_0() => await Assert.That(Code(InstellaExitCode.Success)).IsEqualTo(0);
    [Test] public async Task UserCancelled_Is_1() => await Assert.That(Code(InstellaExitCode.UserCancelled)).IsEqualTo(1);

    [Test] public async Task Install_Range_Is_10_To_15()
    {
        await Assert.That(Code(InstellaExitCode.InstallGeneralFailure)).IsEqualTo(10);
        await Assert.That(Code(InstellaExitCode.InstallPrereqFailed)).IsEqualTo(11);
        await Assert.That(Code(InstellaExitCode.InstallIntegrityFailed)).IsEqualTo(12);
        await Assert.That(Code(InstellaExitCode.InstallRollbackCompletedWithWarnings)).IsEqualTo(13);
        await Assert.That(Code(InstellaExitCode.InstallSilentMissingState)).IsEqualTo(14);
        await Assert.That(Code(InstellaExitCode.InstallAppUpgradeFailed)).IsEqualTo(15);
    }

    [Test] public async Task Update_Range_Is_20_To_25()
    {
        await Assert.That(Code(InstellaExitCode.UpdateGeneralFailure)).IsEqualTo(20);
        await Assert.That(Code(InstellaExitCode.UpdateServerUnreachable)).IsEqualTo(21);
        await Assert.That(Code(InstellaExitCode.UpdateRolledBack)).IsEqualTo(22);
        await Assert.That(Code(InstellaExitCode.UpdateRollbackFailed)).IsEqualTo(23);
        await Assert.That(Code(InstellaExitCode.UpdateAppCouldNotClose)).IsEqualTo(24);
        await Assert.That(Code(InstellaExitCode.UpdateAppUpgradeFailed)).IsEqualTo(25);
    }

    [Test] public async Task Uninstall_Range_Is_30_To_32()
    {
        await Assert.That(Code(InstellaExitCode.UninstallGeneralFailure)).IsEqualTo(30);
        await Assert.That(Code(InstellaExitCode.UninstallManifestMissing)).IsEqualTo(31);
        await Assert.That(Code(InstellaExitCode.UninstallFilesLocked)).IsEqualTo(32);
    }

    [Test] public async Task Usage_Range_Is_40_To_41()
    {
        await Assert.That(Code(InstellaExitCode.UsageInvalidArgs)).IsEqualTo(40);
        await Assert.That(Code(InstellaExitCode.UsageUnknownMode)).IsEqualTo(41);
    }

    [Test] public async Task Platform_Range_Is_50_To_52()
    {
        await Assert.That(Code(InstellaExitCode.UnsupportedPlatform)).IsEqualTo(50);
        await Assert.That(Code(InstellaExitCode.InsufficientPrivileges)).IsEqualTo(51);
        await Assert.That(Code(InstellaExitCode.InstallationBusy)).IsEqualTo(52);
    }
}

public class StepResultTests
{
    [Test] public async Task Ok_Is_Success_With_No_Error_Or_Warnings()
    {
        var r = StepResult.Ok;
        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Error).IsNull();
        await Assert.That(r.Warnings).IsNull();
    }

    [Test] public async Task Fail_Carries_Error()
    {
        var r = StepResult.Fail("boom");
        await Assert.That(r.Success).IsFalse();
        await Assert.That(r.Error).IsEqualTo("boom");
    }

    [Test] public async Task OkWithWarnings_Carries_Warnings_But_Is_Success()
    {
        var r = StepResult.OkWithWarnings(new[] { "w1", "w2" });
        await Assert.That(r.Success).IsTrue();
        await Assert.That(r.Error).IsNull();
        await Assert.That(r.Warnings!).IsEquivalentTo(new[] { "w1", "w2" }, CollectionOrdering.Matching);
    }
}

public class InstallStageOrderingTests
{
    // Read through a call so the values are checked at run time; asserting a constant directly is refused by the analyzer.
    private static int Stage(InstallStage stage) => (int)stage;

    [Test] public async Task Stages_Appear_In_Canonical_Order()
    {
        // Integer ordering matters: <, > comparisons against stages are
        // used when slotting custom steps before/after a given stage.
        await Assert.That(Stage(InstallStage.Prereqs)).IsLessThan(Stage(InstallStage.Extract));
        await Assert.That(Stage(InstallStage.Extract)).IsLessThan(Stage(InstallStage.Register));
        await Assert.That(Stage(InstallStage.Register)).IsLessThan(Stage(InstallStage.Finalize));
    }
}
