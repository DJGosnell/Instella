using System;
using System.Linq;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Runners;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Pins the step names / stages that
/// <see cref="PreviewStepLists"/> produces per mode. The names are part of
/// the observable surface via <c>--preview-fail=&lt;step-name&gt;</c>, so a
/// rename here silently breaks CLI help output.
/// </summary>
public sealed class PreviewStepListsTests
{
    private static FrozenConfig Config()
    {
        var b = new InstallerBuilder();
        b.WithApp("Preview Test", "com.example.preview", new Version(1, 0, 0));
        var installer = (InstellaInstallerImpl)b.Build();
        return installer.ConfigForTests;
    }

    [Test]
    public async Task Build_install_returnsOfflineInstallSteps()
    {
        var steps = PreviewStepLists.Build(Config(), InstallerMode.FirstInstall);
        var names = steps.Select(s => s.Name).ToList();

        await Assert.That(names).Contains("prerequisites");
        await Assert.That(names).Contains("extract-payload");
        await Assert.That(names).Contains("write-manifest");
    }

    [Test]
    [Arguments(InstallerMode.FirstInstall)]
    [Arguments(InstallerMode.Upgrade)]
    [Arguments(InstallerMode.Repair)]
    public async Task Build_installFamily_sameStepList(InstallerMode mode)
    {
        var install = PreviewStepLists.Build(Config(), InstallerMode.FirstInstall).Select(s => s.Name).ToArray();
        var other = PreviewStepLists.Build(Config(), mode).Select(s => s.Name).ToArray();
        await Assert.That(other).IsEquivalentTo(install, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Build_update_returnsSyntheticUpdateSteps()
    {
        var steps = PreviewStepLists.Build(Config(), InstallerMode.Update);
        await Assert.That(steps.Select(s => s.Name)).IsEquivalentTo(new[]
        {
            "download-update", "extract-update", "replace-files", "app-upgrade", "finalize-update",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Build_uninstall_returnsSyntheticUninstallSteps()
    {
        var steps = PreviewStepLists.Build(Config(), InstallerMode.Uninstall);
        await Assert.That(steps.Select(s => s.Name)).IsEquivalentTo(new[]
        {
            "remove-shortcuts", "remove-file-associations", "remove-path-entry",
            "remove-auto-start", "unregister-uninstall-entry", "delete-files",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Build_manageAndCleanup_returnsEmptyList()
    {
        await Assert.That(PreviewStepLists.Build(Config(), InstallerMode.Manage)).IsEmpty();
        await Assert.That(PreviewStepLists.Build(Config(), InstallerMode.Cleanup)).IsEmpty();
    }

    [Test]
    public async Task Build_install_mergesUserSteps()
    {
        var b = new InstallerBuilder();
        b.WithApp("Preview Test", "com.example.preview", new Version(1, 0, 0));
        b.AddStep("custom-user-step", s => s
            .InStage(InstallStage.Register)
            .Execute((ctx, p, ct) => System.Threading.Tasks.Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("test"));
        var installer = (InstellaInstallerImpl)b.Build();

        var steps = PreviewStepLists.Build(installer.ConfigForTests, InstallerMode.FirstInstall);

        await Assert.That(steps.Select(s => s.Name)).Contains("custom-user-step");
    }
}
