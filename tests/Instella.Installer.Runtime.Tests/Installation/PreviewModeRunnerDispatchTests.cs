using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Core;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Routing + dispatch behaviour of the <c>--preview</c> short-circuit
/// in <see cref="InstellaInstallerImpl.RunAsync"/> and
/// <see cref="PreviewModeRunner"/>. The widget-host launch is stubbed via
/// <see cref="PreviewHostLauncher"/> so these tests run cross-platform without
/// spinning up a native window.
/// </summary>
[NotInParallel("Statics")]
public sealed class PreviewModeRunnerDispatchTests
{
    private static FrozenConfig MinimalConfig(bool previewEnabled = true)
    {
        var b = new InstallerBuilder();
        b.WithApp("Preview Test", "com.example.preview", new Version(1, 0, 0));
        if (previewEnabled) b.EnablePreview();
        var installer = (InstellaInstallerImpl)b.Build();
        return installer.ConfigForTests;
    }

    private sealed class NullLogger : IInstellaLogger
    {
        public bool IsEnabled(InstellaLogLevel level) => true;
        public void Trace(string m) { }
        public void Debug(string m) { }
        public void Info(string m) { }
        public void Warn(string m) { }
        public void Error(string m, Exception? e = null) { }
        public IDisposable Scope(string s) => NullScope.Instance;
        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    [Test]
    public async Task PreviewWithoutOptIn_returnsUsageInvalidArgs()
    {
        var b = new InstallerBuilder();
        b.WithApp("Preview Test", "com.example.preview", new Version(1, 0, 0));
        // Intentionally no EnablePreview().
        var installer = b.Build();

        var exit = await installer.RunAsync(new[] { "--preview" }, CancellationToken.None);

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.UsageInvalidArgs);
    }

    [Test]
    public async Task EmitManifestBeatsPreview_whenBothPresent()
    {
        // Build an installer with preview enabled and pass --emit-manifest AND
        // --preview on the same command line. --emit-manifest must win so build
        // tooling isn't accidentally hijacked by a --preview in a parent's env.
        var b = new InstallerBuilder();
        b.WithApp("Preview Test", "com.example.preview", new Version(1, 0, 0));
        b.EnablePreview();
        var installer = b.Build();

        var tempManifest = Path.Combine(Path.GetTempPath(), $"preview-dispatch-{Guid.NewGuid():N}.json");
        try
        {
            var exit = await installer.RunAsync(
                new[] { "--emit-manifest", tempManifest, "--preview" },
                CancellationToken.None);

            await Assert.That(exit).IsEqualTo((int)InstellaExitCode.Success);
            await Assert.That(File.Exists(tempManifest)).IsTrue().Because("--emit-manifest should still write the JSON file");
        }
        finally
        {
            if (File.Exists(tempManifest)) File.Delete(tempManifest);
        }
    }

    [Test]
    public async Task PreviewManage_returnsSuccess_withStdoutReport()
    {
        var config = MinimalConfig();
        var stdout = new StringWriter();
        PreviewHostLauncher launcher = (t, pages, states, ip) => PreviewHostOutcome.Completed;
        var runner = new PreviewModeRunner(config, new NullLogger(), stdout, launcher);

        var args = new PreviewCliArgs(
            PreviewFlagPresent: true,
            Mode: InstallerMode.Manage,
            Speed: PreviewSpeed.Fast,
            FailAtStep: null);

        var exit = await runner.RunAsync(args, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.Success);
        await Assert.That(stdout.ToString()).Contains("preview[manage]");
        await Assert.That(stdout.ToString()).Contains("Preview Test");
    }

    [Test]
    public async Task PreviewCleanup_returnsSuccess_withStdoutReport()
    {
        var config = MinimalConfig();
        var stdout = new StringWriter();
        PreviewHostLauncher launcher = (t, pages, states, ip) => PreviewHostOutcome.Completed;
        var runner = new PreviewModeRunner(config, new NullLogger(), stdout, launcher);

        var args = new PreviewCliArgs(true, InstallerMode.Cleanup, PreviewSpeed.Fast, null);

        var exit = await runner.RunAsync(args, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.Success);
        await Assert.That(stdout.ToString()).Contains("preview[cleanup]");
    }

    [Test]
    public async Task PreviewWizard_hostCancels_returnsUserCancelled()
    {
        var config = MinimalConfig();
        var stdout = new StringWriter();
        PreviewHostLauncher launcher = (t, pages, states, ip) => PreviewHostOutcome.Cancelled;
        var runner = new PreviewModeRunner(config, new NullLogger(), stdout, launcher);

        var args = new PreviewCliArgs(true, InstallerMode.FirstInstall, PreviewSpeed.Fast, null);

        var exit = await runner.RunAsync(args, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.UserCancelled);
    }

    [Test]
    public async Task PreviewWizard_hostCompletes_runsSimulatedPipeline()
    {
        var config = MinimalConfig();
        var stdout = new StringWriter();
        var titleSeen = string.Empty;
        var isPreviewSeen = false;
        PreviewHostLauncher launcher = (title, pages, states, isPreview) =>
        {
            titleSeen = title;
            isPreviewSeen = isPreview;
            return PreviewHostOutcome.Completed;
        };
        var runner = new PreviewModeRunner(config, new NullLogger(), stdout, launcher);

        var args = new PreviewCliArgs(true, InstallerMode.FirstInstall, PreviewSpeed.Fast, null);

        var exit = await runner.RunAsync(args, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.Success);
        await Assert.That(isPreviewSeen).IsTrue();
        // PreviewModeRunner passes the raw app name; each widget host decorates
        // the title with PreviewMarker.DecorateTitle(title, IsPreview). If the runner
        // decorated it too, the window title would carry the preview suffix twice.
        await Assert.That(titleSeen).IsEqualTo("Preview Test");
        await Assert.That(titleSeen).DoesNotContain("PREVIEW");
        await Assert.That(stdout.ToString()).Contains("simulating");
    }

    [Test]
    public async Task PreviewFailInjection_maps_to_InstallGeneralFailure()
    {
        var config = MinimalConfig();
        var stdout = new StringWriter();
        PreviewHostLauncher launcher = (t, pages, states, ip) => PreviewHostOutcome.Completed;
        var runner = new PreviewModeRunner(config, new NullLogger(), stdout, launcher);

        // `extract-payload` is a known built-in step name; valid for install simulation.
        var args = new PreviewCliArgs(true, InstallerMode.FirstInstall, PreviewSpeed.Fast, "extract-payload");

        var exit = await runner.RunAsync(args, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.InstallGeneralFailure);
    }

    [Test]
    public async Task PreviewUnknownFailStep_returns_UsageInvalidArgs()
    {
        var config = MinimalConfig();
        var stdout = new StringWriter();
        PreviewHostLauncher launcher = (t, pages, states, ip) => PreviewHostOutcome.Completed;
        var runner = new PreviewModeRunner(config, new NullLogger(), stdout, launcher);

        var args = new PreviewCliArgs(true, InstallerMode.FirstInstall, PreviewSpeed.Fast, "does-not-exist");

        var exit = await runner.RunAsync(args, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.UsageInvalidArgs);
        await Assert.That(stdout.ToString()).Contains("does-not-exist");
    }

    [Test]
    public async Task BuildPageSpecs_includes_welcomeAndCompleteSynthetic()
    {
        var config = MinimalConfig();
        var runner = new PreviewModeRunner(config, new NullLogger(), TextWriter.Null,
            (t, p, s, ip) => PreviewHostOutcome.Completed);

        var pages = runner.BuildPageSpecs(InstallerMode.FirstInstall);

        await Assert.That(pages).Count().IsGreaterThanOrEqualTo(2);
        await Assert.That(pages[0].Id).IsEqualTo("preview-welcome");
        await Assert.That(pages[^1].Id).IsEqualTo("preview-complete");
    }

    // Every wizard mode (Install / Upgrade / Repair / Update / Uninstall) routes
    // through the same preview dispatch, so one mode cannot drift from the others.
    [Test]
    [Arguments(InstallerMode.FirstInstall)]
    [Arguments(InstallerMode.Upgrade)]
    [Arguments(InstallerMode.Repair)]
    [Arguments(InstallerMode.Update)]
    [Arguments(InstallerMode.Uninstall)]
    public async Task PreviewWizard_allModes_succeed_whenHostCompletes(InstallerMode mode)
    {
        var config = MinimalConfig();
        var stdout = new StringWriter();
        PreviewHostLauncher launcher = (t, pages, states, ip) => PreviewHostOutcome.Completed;
        var runner = new PreviewModeRunner(config, new NullLogger(), stdout, launcher);

        var args = new PreviewCliArgs(true, mode, PreviewSpeed.Fast, null);

        var exit = await runner.RunAsync(args, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.Success);
    }

    // `.EnablePreview()` on the builder InstellaInstaller.Create() returns must not throw.
    [Test]
    public async Task EnablePreview_defaultBuilder_doesNotThrow()
    {
        InstallerBuilder builder = InstellaInstaller.Create();
        builder.WithApp("Preview", "com.example.preview", new Version(1, 0, 0));
        await Assert.That(() => builder.EnablePreview()).ThrowsNothing();
    }

    // BuildPageSpecs must pre-seed PageState from widget
    // defaults so ContinueWhen predicates see the initial values. Rather
    // than authoring a PageBuilder through its public API (Build() is
    // internal), construct the PageSpec directly.
    [Test]
    public async Task SeedWidgetDefaults_seedsTextInputAndCheckBox()
    {
        var page = PageSpecFromWidgets("p",
            new TextInput("Your name", "Alice") { Id = "name" },
            new CheckBox("Opt in", true) { Id = "optin" });

        var state = new PageState();
        PreviewModeRunner.SeedWidgetDefaults(page, state);

        await Assert.That(state.Text("name")).IsEqualTo("Alice");
        await Assert.That(state.Bool("optin")).IsTrue();
    }

    [Test]
    public async Task SeedWidgetDefaults_skipsReadOnlyWidgets()
    {
        var page = PageSpecFromWidgets("p",
            new Heading("Hi"),
            new Paragraph("Welcome"));

        var state = new PageState();
        await Assert.That(() => PreviewModeRunner.SeedWidgetDefaults(page, state)).ThrowsNothing();
        // Heading / Paragraph have no Id — state remains empty.
        await Assert.That(state.Text("headingText", "empty")).IsEqualTo("empty");
    }

    [Test]
    public async Task SeedWidgetDefaults_seedsFolderPickerAndDropdown()
    {
        var page = PageSpecFromWidgets("p",
            new FolderPicker("Install path", "C:\\Default") { Id = "installpath" },
            new Dropdown("Channel", new[] { "stable", "beta" }, "stable") { Id = "channel" });

        var state = new PageState();
        PreviewModeRunner.SeedWidgetDefaults(page, state);

        await Assert.That(state.Text("installpath")).IsEqualTo("C:\\Default");
        await Assert.That(state.Text("channel")).IsEqualTo("stable");
    }

    private static PageSpec PageSpecFromWidgets(string id, params Widget[] widgets)
    {
        return new PageSpec(
            Id: id,
            Widgets: widgets,
            ContinueWhen: null,
            OnEnter: null, OnLeave: null, OnValidate: null,
            AllowedModes: new HashSet<InstallerMode> { InstallerMode.FirstInstall },
            When: null);
    }
}
