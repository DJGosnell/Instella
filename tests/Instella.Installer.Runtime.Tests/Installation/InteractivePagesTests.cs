using System;
using System.Linq;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Runtime.UI.Widgets;
using TUnit.Core.Enums;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Exercises <see cref="InteractivePages"/>, the pure page
/// composition helper for the interactive install flow. Tests the happy-
/// path page order + synthetic page shape + user-page filtering + Error /
/// Complete page on-demand construction.
/// </summary>
public sealed class InteractivePagesTests
{
    private static FrozenConfig MinimalConfig(Action<InstallerBuilder>? configure = null)
    {
        var b = new InstallerBuilder();
        b.WithApp("QuickNotes", "com.example.quicknotes", new Version(1, 2, 0));
        b.WithPublisher("Example Corp");
        b.WithDescription("A note-taking demonstration app.");
        configure?.Invoke(b);
        var installer = (InstellaInstallerImpl)b.Build();
        return installer.ConfigForTests;
    }

    [Test]
    public async Task BuildHappyPathPages_minimalConfig_producesWelcomeOptionsProgress()
    {
        var pages = InteractivePages.BuildHappyPathPages(MinimalConfig(), InstallerMode.FirstInstall, "C:\\Install");

        await Assert.That(pages.Select(p => p.Id)).IsEquivalentTo(new[]
        {
            InteractivePageIds.Welcome,
            InteractivePageIds.Options,
            InteractivePageIds.Progress,
        }, CollectionOrdering.Matching);
    }

    [Test, RunOn(OS.Windows)]
    public async Task BuildHappyPathPages_fromInstallerService_insertsServiceAccountPageBetweenOptionsAndProgress()
    {
        var config = MinimalConfig(b => b
            .WithExecutableName("App.exe")
            .WithElevation(ElevationMode.SystemWide)
            .OnWindows(w => w.AddService("App.Svc", s => s.RunAs(ServiceAccount.FromInstaller(@"CORP\svc")))));

        var pages = InteractivePages.BuildHappyPathPages(config, InstallerMode.FirstInstall, "C:\\Install");

        await Assert.That(pages.Select(p => p.Id)).IsEquivalentTo(new[]
        {
            InteractivePageIds.Welcome,
            InteractivePageIds.Options,
            ServiceAccountPage.Id,
            InteractivePageIds.Progress,
        }, CollectionOrdering.Matching);
        var page = pages.Single(p => p.Id == ServiceAccountPage.Id);
        await Assert.That(page.Widgets.OfType<TextInput>().Single().Default).IsEqualTo(@"CORP\svc");
        await Assert.That(page.Widgets.OfType<PasswordInput>().Select(w => w.Id)).IsEquivalentTo(new string?[] { ServiceAccountPage.PasswordId, ServiceAccountPage.ConfirmId }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task BuildHappyPathPages_withUserPages_insertsBetweenWelcomeAndOptions()
    {
        var config = MinimalConfig(b => b.AddPage("license", p => p
            .Heading("License")
            .ScrollableText("text")
            .CheckBox("accepted", "I accept")
            .ContinueWhen(s => s.Bool("accepted"))));

        var pages = InteractivePages.BuildHappyPathPages(config, InstallerMode.FirstInstall, "C:\\Install");

        await Assert.That(pages.Select(p => p.Id)).IsEquivalentTo(new[]
        {
            InteractivePageIds.Welcome,
            "license",
            InteractivePageIds.Options,
            InteractivePageIds.Progress,
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task BuildHappyPathPages_userPageWithWrongMode_isFilteredOut()
    {
        // User page is only allowed in Upgrade; we're running FirstInstall.
        var config = MinimalConfig(b => b.AddPage("upgrade-only", p => p
            .Heading("Upgrade")
            .InModes(InstallerMode.Upgrade)));

        var pages = InteractivePages.BuildHappyPathPages(config, InstallerMode.FirstInstall, "C:\\Install");

        await Assert.That(pages.Select(p => p.Id)).DoesNotContain("upgrade-only");
    }

    [Test]
    public async Task BuildHappyPathPages_userPageWithMatchingMode_isIncluded()
    {
        var config = MinimalConfig(b => b.AddPage("upgrade-only", p => p
            .Heading("Upgrade")
            .InModes(InstallerMode.Upgrade)));

        var pages = InteractivePages.BuildHappyPathPages(config, InstallerMode.Upgrade, "C:\\Install");

        await Assert.That(pages.Select(p => p.Id)).Contains("upgrade-only");
    }

    [Test]
    public async Task BuildWelcomePage_includesAppNameVersionPublisher()
    {
        var page = InteractivePages.BuildWelcomePage(MinimalConfig());
        var texts = page.Widgets.OfType<Heading>().Select(h => h.Text).Concat(
            page.Widgets.OfType<Paragraph>().Select(p => p.Text)).ToArray();

        await Assert.That(texts.Any(t => t.Contains("QuickNotes"))).IsTrue();
        await Assert.That(texts.Any(t => t.Contains("1.2.0"))).IsTrue();
        await Assert.That(texts.Any(t => t.Contains("Example Corp"))).IsTrue();
        await Assert.That(texts.Any(t => t.Contains("A note-taking demonstration"))).IsTrue();
    }

    [Test]
    public async Task BuildOptionsPage_always_hasFolderPickerBoundToInstallPath()
    {
        var page = InteractivePages.BuildOptionsPage(MinimalConfig(), "C:\\Default");
        var folderPicker = page.Widgets.OfType<FolderPicker>().Single();

        await Assert.That(folderPicker.Id).IsEqualTo(InteractivePageStateKeys.InstallPath);
        await Assert.That(folderPicker.Default).IsEqualTo("C:\\Default");
    }

    [Test]
    public async Task BuildOptionsPage_noShortcutsConfigured_producesNoCheckboxes()
    {
        var page = InteractivePages.BuildOptionsPage(MinimalConfig(), "C:\\Default");
        await Assert.That(page.Widgets.OfType<CheckBox>()).IsEmpty();
    }

    [Test]
    public async Task BuildProgressPage_withoutWithLaunchAfterInstall_hasNoLaunchCheckbox()
    {
        var page = InteractivePages.BuildProgressPage(MinimalConfig());
        await Assert.That(page.Widgets.OfType<CheckBox>()).IsEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task BuildProgressPage_WithLaunchAfterInstall_addsTheLaunchCheckbox(bool checkedByDefault)
    {
        var page = InteractivePages.BuildProgressPage(MinimalConfig(b => b.WithLaunchAfterInstall(checkedByDefault)));

        var launch = page.Widgets.OfType<CheckBox>().Single();
        await Assert.That(launch.Id).IsEqualTo(InteractivePageStateKeys.LaunchApp);
        await Assert.That(launch.Label).IsEqualTo("Launch QuickNotes when I click Finish");
        await Assert.That(launch.Default).IsEqualTo(checkedByDefault);
    }

    [Test]
    public async Task BuildOptionsPage_desktopShortcut_addsDesktopCheckbox()
    {
        var page = InteractivePages.BuildOptionsPage(
            MinimalConfig(b => b.WithShortcuts(s => s.Desktop())),
            "C:\\Default");

        var checkboxes = page.Widgets.OfType<CheckBox>().ToArray();
        await Assert.That(checkboxes.Select(c => c.Id)).IsEquivalentTo(new string?[] { InteractivePageStateKeys.ShortcutDesktop }, CollectionOrdering.Matching);
        await Assert.That(checkboxes[0].Default).IsTrue();
    }

    [Test]
    public async Task BuildOptionsPage_bothShortcuts_addsBothCheckboxes()
    {
        var page = InteractivePages.BuildOptionsPage(
            MinimalConfig(b => b.WithShortcuts(s => s.Desktop().StartMenu())),
            "C:\\Default");

        var checkboxIds = page.Widgets.OfType<CheckBox>().Select(c => c.Id).ToArray();
        await Assert.That(checkboxIds).IsEquivalentTo(new string?[]
        {
            InteractivePageStateKeys.ShortcutDesktop,
            InteractivePageStateKeys.ShortcutStartMenu,
        });
    }

    [Test]
    public async Task BuildOptionsPage_continueWhen_rejectsEmptyInstallPath()
    {
        var page = InteractivePages.BuildOptionsPage(MinimalConfig(), "C:\\Default");
        var state = new PageState();

        // No install path yet.
        await Assert.That(page.ContinueWhen!(state)).IsFalse();

        state.Set(InteractivePageStateKeys.InstallPath, "C:\\Somewhere");
        await Assert.That(page.ContinueWhen!(state)).IsTrue();
    }

    [Test]
    public async Task BuildProgressPage_hasProgressAndStatusLine()
    {
        var page = InteractivePages.BuildProgressPage(MinimalConfig());

        await Assert.That(page.Widgets.OfType<Progress>().Single().Id).IsEqualTo(InteractivePageStateKeys.Progress);
        await Assert.That(page.Widgets.OfType<StatusLine>().Single().Id).IsEqualTo(InteractivePageStateKeys.Status);
    }

    [Test]
    public async Task BuildCompletePage_bakesInstallPathIntoParagraph()
    {
        var page = InteractivePages.BuildCompletePage(MinimalConfig(), "D:\\Apps\\QuickNotes");
        var paragraphTexts = page.Widgets.OfType<Paragraph>().Select(p => p.Text).ToArray();

        await Assert.That(paragraphTexts.Any(t => t.Contains("D:\\Apps\\QuickNotes"))).IsTrue();
    }

    [Test]
    public async Task BuildErrorPage_withMessage_bakesMessageIntoScrollableText()
    {
        var page = InteractivePages.BuildErrorPage(MinimalConfig(), "Extraction failed: disk full", logFilePath: null);
        var scrollable = page.Widgets.OfType<ScrollableText>().Single();

        await Assert.That(scrollable.Text).Contains("Extraction failed");
    }

    [Test]
    public async Task BuildErrorPage_withLogPath_addsLogLineParagraph()
    {
        var page = InteractivePages.BuildErrorPage(MinimalConfig(), "failure", "C:\\Temp\\log.log");
        var paragraphs = page.Widgets.OfType<Paragraph>().Select(p => p.Text).ToArray();

        await Assert.That(paragraphs.Any(t => t.Contains("C:\\Temp\\log.log"))).IsTrue();
    }

    [Test]
    public async Task BuildErrorPage_noLogPath_omitsLogLine()
    {
        var page = InteractivePages.BuildErrorPage(MinimalConfig(), "failure", logFilePath: null);
        var paragraphs = page.Widgets.OfType<Paragraph>().Select(p => p.Text).ToArray();

        await Assert.That(paragraphs.Any(t => t.Contains("Log file:"))).IsFalse();
    }

    [Test]
    public async Task BuildErrorPage_emptyMessage_fallsBackToGenericText()
    {
        var page = InteractivePages.BuildErrorPage(MinimalConfig(), errorMessage: "", logFilePath: null);
        var scrollable = page.Widgets.OfType<ScrollableText>().Single();

        await Assert.That(scrollable.Text).Contains("unable to complete");
    }

    [Test]
    public async Task AllSyntheticPages_haveAllowedModesCoveringEveryMode()
    {
        var config = MinimalConfig();
        var pages = InteractivePages.BuildHappyPathPages(config, InstallerMode.FirstInstall, "C:\\Default")
            .Where(p => p.Id.StartsWith("instella-"))
            .Append(InteractivePages.BuildCompletePage(config, "C:\\x"))
            .Append(InteractivePages.BuildErrorPage(config, "x", null));

        foreach (var page in pages)
        {
            foreach (var mode in Enum.GetValues<InstallerMode>())
                await Assert.That(page.AllowedModes).Contains(mode).Because($"page '{page.Id}' missing mode {mode}");
        }
    }

    // ---- readable failure text and step names ----------------------------------

    [Test]
    public async Task AFailedUserStep_ShowsItsDisplayName_InTheErrorDetails_AndHidesTheLaunchBox()
    {
        var config = MinimalConfig(b => b.WithLaunchAfterInstall().AddStep("drivers", s => s
            .WithDisplayName("Installing drivers")
            .Execute((_, _, _) => System.Threading.Tasks.Task.FromResult(StepResult.Fail("x")))
            .NoRollbackNeeded("test")));
        var page = InteractivePages.BuildProgressPage(config);
        var state = new PageState();
        var result = new Instella.Installer.Runtime.Installation.ExecutionResult(false, "the driver package is missing",
            [new("drivers", InstallStage.Register, Instella.Installer.Runtime.Installation.StepOutcome.Failed, "the driver package is missing")], []);
        var names = Instella.Installer.Runtime.Installation.StepDisplayNames.Map(config.UserSteps);

        InteractiveInstallRunner.ApplyPipelineCompletion(state, result, cancelled: false, _ => { }, _ => { }, names, @"C:\logs\setup.log");

        await Assert.That(state.Bool(InteractivePageStateKeys.Failed)).IsTrue();
        await Assert.That(state.Text(InteractivePageStateKeys.Status)).IsEqualTo("Installation failed.");
        await Assert.That(state.Text(InteractivePageStateKeys.ErrorDetails)).IsEqualTo(
            "Installing drivers failed: the driver package is missing\n\nChanges were rolled back.\n\nLog: C:\\logs\\setup.log");
        var details = page.Widgets.OfType<ScrollableText>().Single(w => w.Id == InteractivePageStateKeys.ErrorDetails);
        var launch = page.Widgets.OfType<CheckBox>().Single(w => w.Id == InteractivePageStateKeys.LaunchApp);
        await Assert.That(details.Visible!(state)).IsTrue().Because("the details show");
        await Assert.That(launch.Visible!(state)).IsFalse().Because("the launch box hides");
        await Assert.That(details.Visible!(new PageState())).IsFalse().Because("no details while installing");
    }

    [Test]
    public async Task RollbackProblems_AreListed()
    {
        var result = new Instella.Installer.Runtime.Installation.ExecutionResult(false, "disk full",
            [new("extract-payload", InstallStage.Extract, Instella.Installer.Runtime.Installation.StepOutcome.Failed, "disk full")],
            ["could not remove the Desktop shortcut"]);
        var names = Instella.Installer.Runtime.Installation.StepDisplayNames.Map(
            Instella.Installer.Runtime.Installation.OfflineInstallRunner.BuildDefaultSteps());

        var text = InteractiveInstallRunner.ErrorDetails(result, "disk full", names, logFilePath: null);

        await Assert.That(text).IsEqualTo(
            "Copying files failed: disk full\n\nChanges were rolled back, with these problems:\n- could not remove the Desktop shortcut");
    }

    [Test]
    [Arguments("commit-transaction", null, "Moving files into place…")]
    [Arguments("extract-payload", "verifying files", "Copying files… (verifying files)")]
    [Arguments("my-step", null, "my-step…")]
    public async Task ProgressStatus_UsesTheDisplayName(string step, string? detail, string expected)
    {
        var names = Instella.Installer.Runtime.Installation.StepDisplayNames.Map(
            Instella.Installer.Runtime.Installation.OfflineInstallRunner.BuildDefaultSteps());

        var text = InteractiveInstallRunner.HostProgressSink.Format(
            new Instella.Installer.Runtime.Installation.OverallProgress(0.5, InstallStage.Finalize, step, detail), names);

        await Assert.That(text).IsEqualTo(expected);
    }
}
