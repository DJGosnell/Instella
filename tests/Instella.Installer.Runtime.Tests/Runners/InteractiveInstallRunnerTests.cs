using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Runtime.UI.Widgets;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Runners;

/// <summary>
/// Exercises <see cref="InteractiveInstallRunner"/> without a real window.
/// Pure-logic cases pin the scope/elevation + install-path-resolver behaviour,
/// which must match the silent path; the fake-host cases drive the threading
/// orchestration (pipeline-runs-once, Back-lock-while-running, terminal-lock,
/// exit-code mapping) end to end via an injected <see cref="IInteractiveHost"/>.
/// </summary>
public sealed class InteractiveInstallRunnerTests
{
    private static FrozenConfig MinimalConfig(
        Instella.Core.Manifest.ElevationMode? elevation = null,
        Func<InstallContext, string>? installPathResolver = null)
    {
        var b = new InstallerBuilder();
        b.WithApp("Interactive Test", "com.example.interactive", new Version(1, 0, 0));
        if (elevation is { } e) b.WithElevation(e);
        if (installPathResolver is not null) b.WithInstallPath(installPathResolver);
        var installer = (InstellaInstallerImpl)b.Build();
        return installer.ConfigForTests;
    }

    private static InteractiveInstallRunner NewRunner(FrozenConfig config, InteractiveHostFactory? factory = null)
        => new(config, new NullLogger(), new NoOpPlatformServices(PlatformDetector.Current),
            RealFileSystem.Instance, factory);

    // ---- Pure-logic: scope / elevation -------------------------------------

    [Test]
    public async Task BuildOptions_carriesConfiguredElevation_andResolvesSystemWideScope()
    {
        var runner = NewRunner(MinimalConfig(Instella.Core.Manifest.ElevationMode.SystemWide));

        var options = runner.BuildOptionsFromState(new PageState(), @"C:\Program Files\App");

        await Assert.That(options.Elevation).IsEqualTo(Instella.Core.Manifest.ElevationMode.SystemWide);
        await Assert.That(InstallContextFactory.ResolveScope(options)).IsEqualTo(InstallationScope.SystemWide);
    }

    [Test]
    public async Task BuildOptions_perUserElevation_resolvesPerUserScope()
    {
        var runner = NewRunner(MinimalConfig(Instella.Core.Manifest.ElevationMode.PerUser));

        var options = runner.BuildOptionsFromState(new PageState(), @"C:\Program Files\App");

        await Assert.That(InstallContextFactory.ResolveScope(options)).IsEqualTo(InstallationScope.PerUser);
    }

    // ---- Pure-logic: install-path resolver ---------------------------------

    [Test]
    public async Task ResolveDefaultInstallPath_usesResolver_whenNoExplicitPath()
    {
        var runner = NewRunner(MinimalConfig(installPathResolver: _ => @"C:\Resolved\Path"));
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, null, IsSilent: false);

        await Assert.That(runner.ResolveDefaultInstallPath(dispatch)).IsEqualTo(@"C:\Resolved\Path");
    }

    [Test]
    public async Task ResolveDefaultInstallPath_explicitPathWins_overResolver()
    {
        var runner = NewRunner(MinimalConfig(installPathResolver: _ => @"C:\Resolved\Path"));
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, @"C:\Explicit", IsSilent: false);

        await Assert.That(runner.ResolveDefaultInstallPath(dispatch)).IsEqualTo(@"C:\Explicit");
    }

    // ---- Pure-logic: chosen path + exit-code mapping -----------------------

    [Test]
    public async Task ResolveChosenInstallPath_prefersStateValue_fallsBackWhenEmpty()
    {
        var state = new PageState();
        state.Set(InteractivePageStateKeys.InstallPath, @"C:\User\Picked");
        await Assert.That(InteractiveInstallRunner.ResolveChosenInstallPath(state, @"C:\Fallback")).IsEqualTo(@"C:\User\Picked");
        await Assert.That(InteractiveInstallRunner.ResolveChosenInstallPath(new PageState(), @"C:\Fallback")).IsEqualTo(@"C:\Fallback");
    }

    [Test]
    public async Task MapExitCode_coversAllOutcomes()
    {
        using (Assert.Multiple())
        {
            await Assert.That(InteractiveInstallRunner.MapExitCode(
                InteractiveHostOutcome.Cancelled, InteractiveInstallRunner.PipelineOutcome.NotStarted, null)).IsEqualTo(InstellaExitCode.UserCancelled);
            await Assert.That(InteractiveInstallRunner.MapExitCode(
                InteractiveHostOutcome.Completed, InteractiveInstallRunner.PipelineOutcome.Succeeded, null)).IsEqualTo(InstellaExitCode.Success);
            await Assert.That(InteractiveInstallRunner.MapExitCode(
                InteractiveHostOutcome.Completed, InteractiveInstallRunner.PipelineOutcome.Failed, "boom")).IsEqualTo(InstellaExitCode.InstallGeneralFailure);
            await Assert.That(InteractiveInstallRunner.MapExitCode(
                InteractiveHostOutcome.Completed, InteractiveInstallRunner.PipelineOutcome.Cancelled, null)).IsEqualTo(InstellaExitCode.UserCancelled);
        }
    }

    // ---- Orchestration via fake host ---------------------------------------

    [Test]
    public async Task Run_hostCancelsBeforeProgress_returnsUserCancelled_pipelineNeverStarts()
    {
        FakeHost? captured = null;
        InteractiveHostFactory factory = (title, pages, states) =>
            captured = new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false);
        var runner = NewRunner(MinimalConfig(), factory);
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, @"C:\Temp\App", IsSilent: false);

        var exit = await runner.RunAsync(dispatch, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.UserCancelled);
        await Assert.That(captured!.BackLockCount).IsEqualTo(0).Because("pipeline never started, so Back was never locked");
    }

    [Test]
    public async Task Run_reachesProgress_noPayload_failsGracefully_andRunsPipelineExactlyOnce()
    {
        // MinimalConfig has no embedded payload and no server, so the pipeline
        // fails fast with a clear error — enough to drive the completion handler,
        // the navigation locks, and the exit-code mapping without a real install.
        FakeHost? captured = null;
        InteractiveHostFactory factory = (title, pages, states) =>
            captured = new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Completed, advanceToProgress: true);
        var runner = NewRunner(MinimalConfig(), factory);
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, @"C:\Temp\App", IsSilent: false);

        var exit = await runner.RunAsync(dispatch, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.InstallGeneralFailure);
        // The fake raises PageChanged for the Progress page twice; the runner's
        // pipelineTask null-check must start the pipeline (and lock Back) once.
        await Assert.That(captured!.BackLockCount).IsEqualTo(1).Because("pipeline must start exactly once");
        await Assert.That(captured.NavigationLocked).IsTrue().Because("navigation is locked at terminal state");
    }

    // ---- Early checks: an older installer over a newer installation ---------

    [Test]
    public async Task NewerVersionInstalled_IsReportedOnTheFirstWindow_NotAfterTheWizard()
    {
        // Hand test: the 1.2.0 installer over 1.4.0 walked through the whole wizard and only
        // failed on the Progress page ("A newer version (1.4.0) is already installed").
        var dir = TempDir();
        await WriteInstalledManifestAsync(dir, new Version(2, 0, 0));
        var windows = new List<IReadOnlyList<PageSpec>>();
        InteractiveHostFactory factory = (title, pages, states) =>
        {
            windows.Add(pages);
            return new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Completed, advanceToProgress: false);
        };
        var runner = NewRunner(MinimalConfig(), factory);
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, dir, IsSilent: false);

        var exit = await runner.RunAsync(dispatch, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.UsageInvalidArgs);
        await Assert.That(windows).Count().IsEqualTo(1);
        await Assert.That(windows[0]).Count().IsEqualTo(1).Because("one page saying why, not the wizard");
        await Assert.That(FindProgress(windows[0])).IsEqualTo(-1);
        await Assert.That(PageText(windows[0][0])).Contains("2.0.0").And.Contains("1.0.0");
        // Hand test: the reason (with its path and --allow-downgrade) could not be copied.
        await Assert.That(windows[0][0].Widgets.OfType<ScrollableText>().Single().Text).Contains("--allow-downgrade").Because("the reason is in a read-only text box, so it can be selected and copied");
    }

    [Test]
    public async Task OptionsPage_RefusesAFolderHoldingANewerInstallation()
    {
        var empty = TempDir();
        var newer = TempDir();
        await WriteInstalledManifestAsync(newer, new Version(2, 0, 0));
        string? refusal = null;
        InteractiveHostFactory factory = (title, pages, states) =>
        {
            var options = FindPage(pages, InteractivePageIds.Options);
            return new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false)
            {
                OnRun = host =>
                {
                    states[options].Set(InteractivePageStateKeys.InstallPath, newer);
                    refusal = host.BeforeLeave?.Invoke(options);
                },
            };
        };
        var runner = NewRunner(MinimalConfig(), factory);
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, empty, IsSilent: false);

        await runner.RunAsync(dispatch, CancellationToken.None);

        await Assert.That(refusal).Contains("2.0.0").Because("leaving the options page with that folder is blocked");
    }

    [Test]
    [Arguments("apps\\QuickNotes")]
    [Arguments("")]
    public async Task OptionsPage_BlocksAFolderThatIsNotAFullPath(string typed)
    {
        string? refusal = null;
        InteractiveHostFactory factory = (title, pages, states) =>
        {
            var options = FindPage(pages, InteractivePageIds.Options);
            return new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false)
            {
                OnRun = host =>
                {
                    states[options].Set(InteractivePageStateKeys.InstallPath, typed.Length == 0 ? "   " : typed);
                    refusal = host.BeforeLeave?.Invoke(options);
                },
            };
        };
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, TempDir(), IsSilent: false);

        await NewRunner(MinimalConfig(), factory).RunAsync(dispatch, CancellationToken.None);

        await Assert.That(refusal).StartsWith("Enter a full folder path, for example");
    }

    [Test]
    public async Task OptionsPage_ForAnExistingInstallation_BlocksAnotherFolder()
    {
        // The existing installation is upgraded in place, never copied somewhere else.
        var existing = TempDir();
        await WriteInstalledManifestAsync(existing, new Version(0, 9, 0));
        var elsewhere = TempDir();
        string? refusal = null, same = null;
        InteractiveHostFactory factory = (title, pages, states) =>
        {
            var options = FindPage(pages, InteractivePageIds.Options);
            return new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false)
            {
                OnRun = host =>
                {
                    states[options].Set(InteractivePageStateKeys.InstallPath, elsewhere);
                    refusal = host.BeforeLeave?.Invoke(options);
                    states[options].Set(InteractivePageStateKeys.InstallPath, existing + "\\");
                    same = host.BeforeLeave?.Invoke(options);
                },
            };
        };
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, existing, IsSilent: false,
            Existing: new ExistingInstallation(existing, InstallationScope.PerUser, new Version(0, 9, 0), "HKCU"));

        await NewRunner(MinimalConfig(), factory).RunAsync(dispatch, CancellationToken.None);

        await Assert.That(refusal).Contains("is already installed in").And.Contains("Uninstall it first");
        await Assert.That(same).IsNull().Because("the same folder, however spelled, is fine");
    }

    [Test]
    public async Task WithInstallPath_Throwing_Exits10_WithoutACrash()
    {
        var config = MinimalConfig(installPathResolver: _ => throw new InvalidOperationException("no drive D:"));
        InteractiveHostFactory factory = (title, pages, states) =>
            new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false);

        var exit = await NewRunner(config, factory).RunAsync(
            new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, null, IsSilent: false), CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.InstallGeneralFailure);
    }

    // ---- the pages follow the mode the install will run in -----------------------

    private static FrozenConfig ConfigWithModePages()
    {
        var b = new InstallerBuilder();
        b.WithApp("Interactive Test", "com.example.interactive", new Version(1, 0, 0));
        b.AddPage("license", Pages.License("terms"));
        b.AddPage("whats-new", p => p.Heading("What's new").InModes(InstallerMode.Upgrade));
        b.AddPage("repair-note", p => p.Heading("Repair").InModes(InstallerMode.Repair));
        return ((InstellaInstallerImpl)b.Build()).ConfigForTests;
    }

    private static async Task<List<string>> ShownPageIdsAsync(string dir)
    {
        var shown = new List<string>();
        InteractiveHostFactory factory = (title, pages, states) =>
        {
            shown.AddRange(pages.Select(p => p.Id));
            return new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false);
        };
        await NewRunner(ConfigWithModePages(), factory).RunAsync(
            new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, dir, IsSilent: false), CancellationToken.None);
        return shown;
    }

    [Test]
    public async Task OverAnOlderInstall_TheUpgradePagesShow_AndTheLicenceDoesNot()
    {
        var dir = TempDir();
        await WriteInstalledManifestAsync(dir, new Version(0, 9, 0));

        var shown = await ShownPageIdsAsync(dir);

        await Assert.That(shown).Contains("whats-new");
        await Assert.That(shown).DoesNotContain("license").And.DoesNotContain("repair-note");
    }

    [Test]
    public async Task OverTheSameVersion_TheRepairPagesShow()
    {
        var dir = TempDir();
        await WriteInstalledManifestAsync(dir, new Version(1, 0, 0));

        var shown = await ShownPageIdsAsync(dir);

        await Assert.That(shown).Contains("repair-note");
        await Assert.That(shown).DoesNotContain("license").And.DoesNotContain("whats-new");
    }

    [Test]
    public async Task InAnEmptyFolder_TheFirstInstallPagesShow()
    {
        var shown = await ShownPageIdsAsync(TempDir());

        await Assert.That(shown).Contains("license");
        await Assert.That(shown).DoesNotContain("whats-new").And.DoesNotContain("repair-note");
    }

    [Test]
    public async Task PageHooks_SeeThePredictedMode()
    {
        var dir = TempDir();
        await WriteInstalledManifestAsync(dir, new Version(0, 9, 0));
        InstallerMode? seen = null;
        var b = new InstallerBuilder();
        b.WithApp("Interactive Test", "com.example.interactive", new Version(1, 0, 0));
        b.AddPage("probe", p => p.Heading("x")
            .InModes(InstallerMode.FirstInstall, InstallerMode.Upgrade, InstallerMode.Repair)
            .When(ctx => { seen = ctx.Mode; return true; }));
        InteractiveHostFactory factory = (title, pages, states) =>
            new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false);

        await NewRunner(((InstellaInstallerImpl)b.Build()).ConfigForTests, factory).RunAsync(
            new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, dir, IsSilent: false), CancellationToken.None);

        await Assert.That(seen).IsEqualTo(InstallerMode.Upgrade);
    }

    [Test]
    public async Task OptionsPage_BlocksAFolderHoldingAnUnregisteredCopy()
    {
        var empty = TempDir();
        var copy = TempDir();
        await WriteInstalledManifestAsync(copy, new Version(0, 9, 0));
        string? refusal = null, fresh = null;
        InteractiveHostFactory factory = (title, pages, states) =>
        {
            var options = FindPage(pages, InteractivePageIds.Options);
            return new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false)
            {
                OnRun = host =>
                {
                    states[options].Set(InteractivePageStateKeys.InstallPath, copy);
                    refusal = host.BeforeLeave?.Invoke(options);
                    states[options].Set(InteractivePageStateKeys.InstallPath, System.IO.Path.Combine(empty, "sub"));
                    fresh = host.BeforeLeave?.Invoke(options);
                },
            };
        };
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, empty, IsSilent: false);

        await NewRunner(MinimalConfig(), factory).RunAsync(dispatch, CancellationToken.None);

        await Assert.That(refusal).IsEqualTo(
            "Interactive Test is already installed in that folder. Choose another folder, or run the uninstaller in it.");
        await Assert.That(fresh).IsNull().Because("another empty folder keeps the first-install mode");
    }

    [Test]
    public async Task OptionsPage_OverAnUnregisteredInstall_BlocksMovingAway()
    {
        // --path at a copy with no registry entry: the Upgrade pages are shown, so an empty
        // folder (a first install) can't be chosen instead.
        var copy = TempDir();
        await WriteInstalledManifestAsync(copy, new Version(0, 9, 0));
        string? refusal = null;
        InteractiveHostFactory factory = (title, pages, states) =>
        {
            var options = FindPage(pages, InteractivePageIds.Options);
            return new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Cancelled, advanceToProgress: false)
            {
                OnRun = host =>
                {
                    states[options].Set(InteractivePageStateKeys.InstallPath, TempDir());
                    refusal = host.BeforeLeave?.Invoke(options);
                },
            };
        };

        await NewRunner(MinimalConfig(), factory).RunAsync(
            new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, copy, IsSilent: false), CancellationToken.None);

        await Assert.That(refusal).Contains("is already installed in " + copy);
    }

    [Test]
    public async Task PredictMode_FollowsTheResolverTable_AndChangesNothing()
    {
        var config = MinimalConfig();
        var dispatch = new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, null, IsSilent: false);
        var missing = System.IO.Path.Combine(TempDir(), "missing");
        var leftovers = TempDir();
        var tombstone = System.IO.Path.Combine(leftovers, ".instella", "tombstone");
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(tombstone)!);
        System.IO.File.WriteAllText(tombstone, "x");
        var older = TempDir();
        await WriteInstalledManifestAsync(older, new Version(0, 9, 0));
        var same = TempDir();
        await WriteInstalledManifestAsync(same, new Version(1, 0, 0));
        var newer = TempDir();
        await WriteInstalledManifestAsync(newer, new Version(2, 0, 0));
        var unrelated = TempDir();
        System.IO.File.WriteAllText(System.IO.Path.Combine(unrelated, "notes.txt"), "x");

        async Task<InstallerMode?> Predict(string path, DispatchResult d) =>
            (await InstallModeResolver.PredictModeAsync(config, RealFileSystem.Instance, path, d, CancellationToken.None))?.Mode;

        await Assert.That(await Predict(missing, dispatch)).IsEqualTo(InstallerMode.FirstInstall);
        await Assert.That(await Predict(leftovers, dispatch)).IsEqualTo(InstallerMode.FirstInstall);
        await Assert.That(await Predict(older, dispatch)).IsEqualTo(InstallerMode.Upgrade);
        await Assert.That(await Predict(same, dispatch)).IsEqualTo(InstallerMode.Repair);
        await Assert.That(await Predict(newer, dispatch)).IsNull();
        await Assert.That(await Predict(newer, dispatch with { AllowDowngrade = true })).IsEqualTo(InstallerMode.Upgrade);
        await Assert.That(await Predict(unrelated, dispatch)).IsNull();
        await Assert.That(await Predict(unrelated, dispatch with { Force = true })).IsEqualTo(InstallerMode.FirstInstall);
        await Assert.That(System.IO.File.Exists(tombstone)).IsTrue().Because("a prediction deletes nothing");
    }

    // ---- a lite installer's download failures exit like a silent one -------------------

    [Test]
    public async Task LiteDownload_NetworkFailure_Exits21()
    {
        var exit = await RunLiteAsync(_ => throw new System.Net.Http.HttpRequestException("connection refused"));

        await Assert.That(exit).IsEqualTo(InstellaExitCode.UpdateServerUnreachable);
    }

    [Test]
    public async Task LiteDownload_TrustFailure_Exits12()
    {
        // The server answers the signed-release request with nothing to verify.
        var exit = await RunLiteAsync(_ => new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new System.Net.Http.StringContent("null", System.Text.Encoding.UTF8, "application/json"),
        });

        await Assert.That(exit).IsEqualTo(InstellaExitCode.InstallIntegrityFailed);
    }

    private static async Task<InstellaExitCode> RunLiteAsync(Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> respond)
    {
        using var key = Instella.Core.Trust.ReleaseKeys.Generate();
        var b = new InstallerBuilder();
        b.WithApp("Interactive Test", "com.example.interactive", new Version(1, 0, 0))
            .WithServer("https://updates.example.com")
            .WithPublisherKey(Instella.Core.Trust.ReleaseKeys.PublicKeyOf(key).PublicKey);
        var config = ((InstellaInstallerImpl)b.Build()).ConfigForTests;
        InteractiveHostFactory factory = (title, pages, states) =>
            new FakeHost(states, FindProgress(pages), InteractiveHostOutcome.Completed, advanceToProgress: true);
        var runner = new InteractiveInstallRunner(config, new NullLogger(), new NoOpPlatformServices(PlatformDetector.Current),
            RealFileSystem.Instance, factory) { HttpHandler = new DelegateHandler(respond) };

        return await runner.RunAsync(
            new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, TempDir(), IsSilent: false), CancellationToken.None);
    }

    private sealed class DelegateHandler(Func<System.Net.Http.HttpRequestMessage, System.Net.Http.HttpResponseMessage> respond)
        : System.Net.Http.HttpMessageHandler
    {
        protected override Task<System.Net.Http.HttpResponseMessage> SendAsync(System.Net.Http.HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    [Test]
    public async Task LaunchAfterFinish_GoesThroughTheAppLauncher()
    {
        var dir = TempDir();
        await WriteInstalledManifestAsync(dir, new Version(1, 0, 0));
        var launcher = new RecordingLauncher();
        var runner = new InteractiveInstallRunner(MinimalConfig(), new NullLogger(), new NoOpPlatformServices(PlatformDetector.Current),
            RealFileSystem.Instance, null) { AppLauncher = launcher };

        await runner.LaunchInstalledAppAsync(dir, CancellationToken.None);

        await Assert.That(launcher.Launches).IsEquivalentTo(new[] { (System.IO.Path.Combine(dir, "App.exe"), dir) }, CollectionOrdering.Matching);
    }

    private sealed class RecordingLauncher : Instella.Installer.Runtime.Core.Processes.IAppLauncher
    {
        public List<(string Exe, string Dir)> Launches { get; } = [];
        public void Launch(string exePath, string workingDirectory) => Launches.Add((exePath, workingDirectory));
    }

    private static string TempDir()
    {
        var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "instella-interactive-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(dir);
        return dir;
    }

    private static Task WriteInstalledManifestAsync(string dir, Version version) =>
        new InstallManifestWriter(RealFileSystem.Instance).WriteAsync(dir, new InstalledManifest
        {
            AppName = "Interactive Test", AppId = "com.example.interactive", Version = version, InstallDirectory = dir,
            ExecutableName = "App.exe", InstalledAt = DateTime.UtcNow, Files = [],
        }, CancellationToken.None);

    private static string PageText(PageSpec page) => string.Join("\n", System.Linq.Enumerable.Select(page.Widgets, w => w switch
    {
        Heading h => h.Text,
        Paragraph p => p.Text,
        ScrollableText s => s.Text,
        _ => "",
    }));

    private static int FindPage(IReadOnlyList<PageSpec> pages, string id)
    {
        for (int i = 0; i < pages.Count; i++)
            if (pages[i].Id == id) return i;
        return -1;
    }

    private static int FindProgress(IReadOnlyList<PageSpec> pages)
    {
        for (int i = 0; i < pages.Count; i++)
            if (pages[i].Id == InteractivePageIds.Progress) return i;
        return -1;
    }

    /// <summary>
    /// Test double for <see cref="IInteractiveHost"/> that emulates the message
    /// loop: it raises <see cref="PageChanged"/> for the Progress page (when
    /// configured to advance), then drains posted actions until the pipeline
    /// signals <c>CanFinish</c>, mirroring how the real host's WndProc drains
    /// <c>PostToUiThread</c> work.
    /// </summary>
    private sealed class FakeHost : IInteractiveHost
    {
        private readonly IReadOnlyList<PageState> _states;
        private readonly int _progressIndex;
        private readonly InteractiveHostOutcome _outcome;
        private readonly bool _advanceToProgress;
        private readonly Queue<Action> _posted = new();
        private readonly object _gate = new();

        public bool NavigationLocked;
        public int BackLockCount;

        public FakeHost(IReadOnlyList<PageState> states, int progressIndex, InteractiveHostOutcome outcome, bool advanceToProgress)
        {
            _states = states;
            _progressIndex = progressIndex;
            _outcome = outcome;
            _advanceToProgress = advanceToProgress;
        }

        public event Action<int>? PageChanged;

        public void PostToUiThread(Action action)
        {
            lock (_gate) _posted.Enqueue(action);
        }

        public void LockNavigation() => NavigationLocked = true;
        public void LockBackNavigation() => BackLockCount++;
        public Func<bool>? CancelInterceptor { get; set; }
        public Func<int, string?>? BeforeLeave { get; set; }
        public int CloseCount;
        public void Close() => CloseCount++;

        /// <summary>Runs first inside <see cref="Run"/>, as if the user acted on the open window.</summary>
        public Action<FakeHost>? OnRun { get; init; }

        public InteractiveHostOutcome Run()
        {
            OnRun?.Invoke(this);
            if (_advanceToProgress)
            {
                // Raise PageChanged for the Progress page twice; the runner's
                // pipelineTask null-check must still start the pipeline once.
                PageChanged?.Invoke(_progressIndex);
                PageChanged?.Invoke(_progressIndex);

                // Drain posted work until the pipeline reports CanFinish (or give up).
                for (int i = 0; i < 600; i++)
                {
                    Drain();
                    if (_states[_progressIndex].Bool(InteractivePageStateKeys.CanFinish)) break;
                    Thread.Sleep(5);
                }
                Drain();
            }
            return _outcome;
        }

        private void Drain()
        {
            while (true)
            {
                Action? action;
                lock (_gate)
                {
                    if (_posted.Count == 0) return;
                    action = _posted.Dequeue();
                }
                action();
            }
        }

        public void Dispose() { }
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
}
