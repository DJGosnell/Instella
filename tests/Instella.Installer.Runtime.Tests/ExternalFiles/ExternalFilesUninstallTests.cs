using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Installation.ExternalFiles;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Runtime.Tests.Migrations;
using Instella.Installer.Runtime.UI.Widgets;
using Instella.Installer.Runtime.UI.Windows;
using Instella.Installer.Testing;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.ExternalFiles;

/// <summary>
/// Uninstall of external files (issue #12): one check box per file on the uninstall page (checked unless
/// shared), the silent defaults and the --keep-external-files / --remove-external-files flags, removal
/// after the app's files with the install-time guard, and the warning for a file that stays behind.
/// No real window opens: the page runs on a fake host.
/// </summary>
[NotInParallel(["Console", "Statics"])]
public class ExternalFilesUninstallTests
{
    private const string ModelUrl = "https://downloads.example.test/llm.gguf";
    private const string ModelPath = "ExampleCorp/models/llm.gguf";
    private const string SharedUrl = "https://downloads.example.test/runtime.bin";
    private const string SharedPath = "ExampleCorp/shared/runtime.bin";
    private static readonly byte[] Model = Encoding.UTF8.GetBytes("model bytes");
    private static readonly byte[] Runtime = Encoding.UTF8.GetBytes("shared runtime");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "instella-external-uninstall", Guid.NewGuid().ToString("N"));
    private string InstallPath => Path.Combine(_root, "Apps", "ExampleApp");
    private string FoldersRoot => Path.Combine(_root, "profile");
    private InMemoryFileSystem _fs = null!;
    private FakePlatformServices _platform = null!;
    private readonly List<InstellaTestHarness> _harnesses = [];

    [Before(Test)]
    public void SetUp()
    {
        _fs = new InMemoryFileSystem();
        _platform = new FakePlatformServices(OperatingSystem.IsWindows() ? Instella.Core.Platform.TargetPlatform.Windows
            : OperatingSystem.IsMacOS() ? Instella.Core.Platform.TargetPlatform.MacOS : Instella.Core.Platform.TargetPlatform.Linux);
    }

    [After(Test)]
    public async Task TearDown()
    {
        foreach (var h in _harnesses) await h.DisposeAsync();
        _harnesses.Clear();
    }

    // ---- helpers ---------------------------------------------------------------------------

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Declaration(bool withShared = true)
    {
        var files = new List<Dictionary<string, object?>>
        {
            new() { ["name"] = "Example LLM", ["url"] = ModelUrl, ["sha256"] = Sha(Model), ["size"] = Model.Length,
                ["folder"] = "LocalAppData", ["path"] = ModelPath, ["shared"] = false },
        };
        if (withShared)
            files.Add(new() { ["name"] = "Shared runtime", ["url"] = SharedUrl, ["sha256"] = Sha(Runtime), ["size"] = Runtime.Length,
                ["folder"] = "LocalAppData", ["path"] = SharedPath, ["shared"] = true });
        return JsonSerializer.Serialize(new { contractVersion = 1, files });
    }

    private const string DataLabel = "Also remove the app's settings";

    private static InstellaInstallerImpl Installer(bool dataChoice = false)
    {
        var builder = InstellaInstaller.Create()
            .WithApp("ExampleApp", "com.example.app", new Version(1, 0))
            .WithExecutableName("ExampleApp.exe")
            .WithElevation(ElevationMode.PerUser);
        return (InstellaInstallerImpl)(dataChoice ? builder.WithUninstallDataChoice(DataLabel) : builder).Build();
    }

    private InstellaTestHarness Harness(string? declaration)
    {
        var payload = new Dictionary<string, string> { ["ExampleApp.exe"] = "app" };
        if (declaration is not null) payload[ExternalFilesDeclarations.FileName] = declaration;
        var harness = InstellaTestHarness.Create()
            .WithInstaller(Installer())
            .WithFileSystem(_fs)
            .WithPlatformServices(_platform)
            .WithKnownFoldersAt(FoldersRoot)
            .WithInstallPath(InstallPath)
            .WithPayload(payload)
            .Build();
        harness.AnswerDownload(ModelUrl, DownloadAnswer.Bytes(Model));
        harness.AnswerDownload(SharedUrl, DownloadAnswer.Bytes(Runtime));
        _harnesses.Add(harness);
        return harness;
    }

    /// <summary>Installs silently with both files (or none); returns the harness.</summary>
    private async Task<InstellaTestHarness> InstalledAsync(bool withExternalFiles = true, bool withShared = true)
    {
        var h = Harness(withExternalFiles ? Declaration(withShared) : null);
        await Assert.That(await h.RunFullWithArgsAsync(["--install", "--silent", "--path", InstallPath])).IsZero().Because(Log(h));
        if (withExternalFiles) await Assert.That(_fs.Exists(ModelFile)).IsTrue().Because("the install placed the model");
        return h;
    }

    private string Known(KnownFolder folder) =>
        InstellaTestHarness.Create().WithKnownFoldersAt(FoldersRoot).Build().KnownFolderPath(folder);

    private string ModelFile => Path.Combine(Known(KnownFolder.LocalAppData), ModelPath.Replace('/', Path.DirectorySeparatorChar));
    private string SharedFile => Path.Combine(Known(KnownFolder.LocalAppData), SharedPath.Replace('/', Path.DirectorySeparatorChar));

    private static string Log(InstellaTestHarness h) => string.Join("\n", h.LogSink.Entries.Select(e => $"{e.Level} {e.Message}"));

    private bool Installed => _fs.Exists(Path.Combine(InstallPath, ModeDispatcher.ManifestFileName));

    private Task<int> UninstallSilent(InstellaTestHarness h, params string[] flags) =>
        h.RunFullWithArgsAsync(["--uninstall", "--silent", "--path", InstallPath, .. flags]);

    /// <summary>An interactive uninstall on a fake window host, with the harness's known folders.</summary>
    private Task<int> RunInteractiveAsync(PageHost host, Messages messages, IFileSystem? fs = null, params string[] flags) =>
        RunAsync(["--uninstall", "--path", InstallPath, .. flags], host, messages, fs, Installer(),
            (_, _, _, _, _, _) => throw new InvalidOperationException("no manager window"));

    private Task<int> RunAsync(string[] args, PageHost host, Messages messages, IFileSystem? fs, InstellaInstallerImpl installer,
        ManagerUiLauncher managerUi)
    {
        var probe = InstellaTestHarness.Create().WithKnownFoldersAt(FoldersRoot).Build();
        var folders = new KnownFolderResolver((folder, machine) =>
        {
            try { return probe.KnownFolderPath(folder, machine ? InstallationScope.SystemWide : InstallationScope.PerUser); }
            catch (ArgumentException) { return null; }
        });
        return installer.RunAsync(args, new InstallerServices(_platform, fs ?? _fs,
            Elevation: new FakeElevationService(),
            Messages: messages,
            HostFactory: host.Create,
            ProcessFinder: new FakeProcesses(),
            ScopePrompt: (_, _) => throw new InvalidOperationException("no scope page on uninstall"),
            StubDirectory: () => InstallPath,
            ManagerUi: managerUi,
            KnownFolders: folders,
            Programs: new FakePrograms(),
            Log: new RecordingLogger(_sink),
            ServiceManager: _platform.ServiceManager,
            LogonRights: _platform.LogonRights)
        {
            ServiceDeletionWait = TimeSpan.Zero,
        }, CancellationToken.None);
    }

    private readonly RecordingSink _sink = new();
    private string InteractiveLog => string.Join("\n", _sink.Entries.Select(e => $"{e.Level} {e.Message}"));

    // ---- silent ----------------------------------------------------------------------------

    [Test]
    public async Task Silent_RemovesTheUnsharedFile_KeepsTheSharedOne_AndEmptyFolders()
    {
        var h = await InstalledAsync();
        var modelFolder = Path.GetDirectoryName(ModelFile)!;
        _fs.AddFile(ExternalFilePaths.PartialOf(ModelFile), Encoding.UTF8.GetBytes("leftover"));
        _fs.AddFile(ExternalFilePaths.OldOf(ModelFile), Encoding.UTF8.GetBytes("previous"));

        await Assert.That(await UninstallSilent(h)).IsZero().Because(Log(h));

        using (Assert.Multiple())
        {
            await Assert.That(Installed).IsFalse().Because("the app is gone");
            await Assert.That(_fs.Exists(ModelFile)).IsFalse().Because("unshared: removed");
            await Assert.That(_fs.Exists(ExternalFilePaths.PartialOf(ModelFile))).IsFalse();
            await Assert.That(_fs.Exists(ExternalFilePaths.OldOf(ModelFile))).IsFalse();
            await Assert.That(_fs.DirectoryExists(modelFolder)).IsFalse().Because("its empty folder went");
            await Assert.That(_fs.Exists(SharedFile)).IsTrue().Because("shared: kept");
            await Assert.That(_fs.DirectoryExists(Known(KnownFolder.LocalAppData))).IsTrue().Because("the known folder stays");
        }
    }

    [Test]
    public async Task Silent_RemovesEmptyParents_UpToButExcludingTheKnownFolder()
    {
        var h = await InstalledAsync(withShared: false);

        await Assert.That(await UninstallSilent(h)).IsZero().Because(Log(h));

        var known = Known(KnownFolder.LocalAppData);
        await Assert.That(_fs.DirectoryExists(Path.Combine(known, "ExampleCorp"))).IsFalse();
        await Assert.That(_fs.DirectoryExists(known)).IsTrue();
    }

    [Test]
    public async Task Silent_KeepFlag_KeepsEveryFile()
    {
        var h = await InstalledAsync();

        await Assert.That(await UninstallSilent(h, "--keep-external-files")).IsZero().Because(Log(h));

        await Assert.That(Installed).IsFalse();
        await Assert.That(_fs.Exists(ModelFile)).IsTrue();
        await Assert.That(_fs.Exists(SharedFile)).IsTrue();
    }

    [Test]
    public async Task Silent_RemoveFlag_RemovesEveryFile_SharedToo()
    {
        var h = await InstalledAsync();

        await Assert.That(await UninstallSilent(h, "--remove-external-files")).IsZero().Because(Log(h));

        await Assert.That(_fs.Exists(ModelFile)).IsFalse();
        await Assert.That(_fs.Exists(SharedFile)).IsFalse();
    }

    [Test]
    public async Task BothFlags_Exit40_BeforeAnythingChanges()
    {
        var h = await InstalledAsync();
        var before = _fs.Snapshot().Keys.ToList();

        var exit = await UninstallSilent(h, "--keep-external-files", "--remove-external-files");

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.UsageInvalidArgs);
        await Assert.That(_fs.Snapshot().Keys).IsEquivalentTo(before);
    }

    [Test]
    [Arguments("--keep-external-files", "--install", "--silent")]
    [Arguments("--remove-external-files", "--install", "--silent")]
    [Arguments("--keep-external-files", "--recover")]
    [Arguments("--remove-external-files", "--manage")]
    public async Task AFlag_WithAnyOtherMode_Exits40(string flag, params string[] mode)
    {
        var h = Harness(Declaration());

        await Assert.That(await h.RunFullWithArgsAsync([.. mode, flag, "--path", InstallPath])).IsEqualTo((int)InstellaExitCode.UsageInvalidArgs);
    }

    [Test]
    [Arguments("--keep-external-files")]
    [Arguments("--remove-external-files")]
    public async Task WithoutExternalFiles_AFlagIsIgnored_WithALogLine(string flag)
    {
        var h = await InstalledAsync(withExternalFiles: false);

        await Assert.That(await UninstallSilent(h, flag)).IsZero().Because(Log(h));

        await Assert.That(Installed).IsFalse();
        await Assert.That(Log(h)).Contains($"{flag} ignored");
    }

    [Test]
    public async Task AMissingFile_IsSkipped_AtInfo()
    {
        var h = await InstalledAsync(withShared: false);
        await _fs.DeleteFileAsync(ModelFile, CancellationToken.None);

        await Assert.That(await UninstallSilent(h)).IsZero().Because(Log(h));

        var entry = h.LogSink.Entries.Single(e => e.Message.Contains("is not there", StringComparison.Ordinal));
        await Assert.That(entry.Level).IsEqualTo(InstellaLogLevel.Info);
        await Assert.That(h.LogSink.Entries.Where(e => e.Level >= InstellaLogLevel.Warn && e.Message.Contains("external", StringComparison.Ordinal))).IsEmpty();
    }

    [Test]
    public async Task ARecordTheGuardRefuses_IsAWarning_AndTheExitCodeIsUnchanged()
    {
        var h = await InstalledAsync(withShared: false);
        var writer = new InstallManifestWriter(_fs);
        var manifest = (await writer.ReadAsync(InstallPath, CancellationToken.None))!;
        var record = manifest.ExternalFiles![0];
        await writer.WriteAsync(InstallPath, manifest with { ExternalFiles = [record with { Folder = "Windows" }] }, CancellationToken.None);

        await Assert.That(await UninstallSilent(h)).IsZero().Because(Log(h));

        await Assert.That(Installed).IsFalse();
        await Assert.That(_fs.Exists(ModelFile)).IsTrue().Because("a refused record deletes nothing");
        await Assert.That(h.LogSink.Entries.Any(e => e.Level == InstellaLogLevel.Warn && e.Message.Contains("was not removed", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task ALockedFile_IsAWarning_NotHandedToCleanup_AndTheExitCodeIsUnchanged()
    {
        await InstalledAsync(withShared: false);
        var locked = new LockedFileSystem(_fs, ModelFile);
        var messages = new Messages(confirm: true);
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);

        var exit = await RunInteractiveAsync(host, messages, locked);

        await Assert.That(exit).IsZero().Because(InteractiveLog);
        using (Assert.Multiple())
        {
            await Assert.That(Installed).IsFalse().Because("the app is gone");
            await Assert.That(_fs.Exists(ModelFile)).IsTrue().Because("the locked file stays");
            await Assert.That(_sink.Entries.Any(e => e.Level == InstellaLogLevel.Warn && e.Message.Contains(ModelFile, StringComparison.Ordinal))).IsTrue();
            await Assert.That(messages.Infos.Single()).Contains(ModelFile).And.Contains("in use").Because("the end-of-uninstall notice names it");
            await Assert.That(_fs.Exists(Path.Combine(InstallPath, UninstallTombstone.RelativePath))).IsFalse().Because("nothing for cleanup");
        }
    }

    [Test]
    public async Task ALockedFile_Silent_IsOnlyLogged()
    {
        var h = await InstalledAsync(withShared: false);
        var locked = new LockedFileSystem(_fs, ModelFile);
        var messages = new Messages(confirm: true);

        var exit = await RunInteractiveAsync(new PageHost(_ => throw new InvalidOperationException("silent shows no page")), messages, locked, "--silent");

        await Assert.That(exit).IsZero().Because(InteractiveLog);
        await Assert.That(_fs.Exists(ModelFile)).IsTrue();
        await Assert.That(messages.Infos).IsEmpty();
    }

    // ---- interactive: the uninstall page --------------------------------------------------

    [Test]
    public async Task Interactive_ThePageHasOneBoxPerFile_CheckedUnlessShared()
    {
        await InstalledAsync();
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);

        await Assert.That(await RunInteractiveAsync(host, new Messages(confirm: false))).IsZero().Because(InteractiveLog);

        var page = host.Shown.Single();
        using (Assert.Multiple())
        {
            await Assert.That(page.ContinueLabel).IsEqualTo("&Uninstall");
            await Assert.That(page.Widgets.OfType<Heading>().Single().Text).IsEqualTo("Uninstall ExampleApp");
            await Assert.That(page.Widgets.OfType<Paragraph>().Single().Text).Contains("Are you sure");
        }
        var boxes = page.Widgets.OfType<CheckBox>().ToList();
        await Assert.That(boxes).Count().IsEqualTo(2);
        using (Assert.Multiple())
        {
            await Assert.That(boxes[0].Label).Contains("Example LLM").And.Contains("KB").And.Contains(ModelFile);
            await Assert.That(boxes[0].Default).IsTrue().Because("not shared: checked");
            await Assert.That(boxes[1].Label).Contains("Shared runtime").And.Contains(SharedFile);
            await Assert.That(boxes[1].Default).IsFalse().Because("shared: unchecked");
            await Assert.That(_fs.Exists(ModelFile)).IsFalse().Because("the checked file went");
            await Assert.That(_fs.Exists(SharedFile)).IsTrue().Because("the unchecked file stayed");
        }
    }

    [Test]
    public async Task Interactive_RemovesExactlyTheCheckedFiles()
    {
        await InstalledAsync();
        var host = new PageHost(state =>
        {
            state.Set(UninstallExternalFiles.ChoiceIdPrefix + "0", false);
            state.Set(UninstallExternalFiles.ChoiceIdPrefix + "1", true);
            return InteractiveHostOutcome.Completed;
        });

        await Assert.That(await RunInteractiveAsync(host, new Messages(confirm: false))).IsZero().Because(InteractiveLog);

        await Assert.That(_fs.Exists(ModelFile)).IsTrue();
        await Assert.That(_fs.Exists(SharedFile)).IsFalse();
    }

    [Test]
    [Arguments("--keep-external-files", false, false)]
    [Arguments("--remove-external-files", true, true)]
    public async Task Interactive_AFlagSetsTheDefaults(string flag, bool model, bool shared)
    {
        await InstalledAsync();
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);

        await Assert.That(await RunInteractiveAsync(host, new Messages(confirm: false), fs: null, flag)).IsZero().Because(InteractiveLog);

        await Assert.That(host.Defaults[UninstallExternalFiles.ChoiceIdPrefix + "0"]).IsEqualTo(model);
        await Assert.That(host.Defaults[UninstallExternalFiles.ChoiceIdPrefix + "1"]).IsEqualTo(shared);
    }

    [Test]
    public async Task Interactive_SwapRecoveryRunsBeforeThePage()
    {
        await InstalledAsync(withShared: false);
        // An update to 2.0 stopped mid-swap: its bytes are in place, the 1.0 file is the .instella-old copy.
        await _fs.MoveFileAsync(ModelFile, ExternalFilePaths.OldOf(ModelFile), overwrite: false, CancellationToken.None);
        _fs.AddFile(ModelFile, Encoding.UTF8.GetBytes("half-swapped 2.0 bytes"));
        await ExternalFilesJournal.WriteAsync(_fs, ExternalFilesJournal.Create(InstallPath, new Version(2, 0),
            [new ExternalSwap("Example LLM", ModelFile, HadOld: true, [])], []), CancellationToken.None);
        byte[]? onThePage = null;
        var host = new PageHost(_ =>
        {
            onThePage = _fs.Snapshot()[Path.GetFullPath(ModelFile)];
            return InteractiveHostOutcome.Cancelled;
        });

        await Assert.That(await RunInteractiveAsync(host, new Messages(confirm: false))).IsEqualTo((int)InstellaExitCode.UserCancelled);

        await Assert.That(onThePage).IsEquivalentTo(Model, CollectionOrdering.Matching).Because("the page lists the file that is in place after recovery");
        await Assert.That(_fs.Exists(ExternalFilesJournal.PathOf(InstallPath))).IsFalse();
    }

    [Test]
    public async Task Interactive_Cancel_Exits1_WithNothingChanged()
    {
        await InstalledAsync();
        var before = _fs.Snapshot().Keys.ToList();
        var host = new PageHost(_ => InteractiveHostOutcome.Cancelled);

        var exit = await RunInteractiveAsync(host, new Messages(confirm: true));

        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.UserCancelled);
        await Assert.That(_fs.Snapshot().Keys).IsEquivalentTo(before);
    }

    [Test]
    public async Task Interactive_WithoutExternalFiles_KeepsTheYesNoBox()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("the Yes/No box is Windows-only");
        await InstalledAsync(withExternalFiles: false);
        var host = new PageHost(_ => throw new InvalidOperationException("no page without external files"));
        var messages = new Messages(confirm: true);

        await Assert.That(await RunInteractiveAsync(host, messages)).IsZero().Because(InteractiveLog);

        await Assert.That(host.Shown).IsEmpty();
        await Assert.That(messages.Confirmed).IsEquivalentTo(new[] { "Are you sure you want to uninstall ExampleApp?" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Interactive_AnEmptyList_KeepsTheYesNoBox()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("the Yes/No box is Windows-only");
        await InstalledAsync(withExternalFiles: false);
        var writer = new InstallManifestWriter(_fs);
        var manifest = (await writer.ReadAsync(InstallPath, CancellationToken.None))!;
        await writer.WriteAsync(InstallPath, manifest with { ExternalFiles = [] }, CancellationToken.None);
        var host = new PageHost(_ => throw new InvalidOperationException("no page for an empty list"));
        var messages = new Messages(confirm: true);

        await Assert.That(await RunInteractiveAsync(host, messages)).IsZero().Because(InteractiveLog);

        await Assert.That(messages.Confirmed).Count().IsEqualTo(1);
    }

    [Test]
    public async Task Manage_Uninstall_ShowsTheSamePage_WithTheDataChoiceAndExternalFileRows()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("the manage window is Windows-only");
        await InstalledAsync();
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);
        var opened = 0;

        var exit = await RunAsync(["--manage", "--path", InstallPath], host, new Messages(confirm: false), fs: null,
            Installer(dataChoice: true), (_, _, _, _, _, _) => { opened++; return ManagerAction.Uninstall; });

        await Assert.That(exit).IsZero().Because(InteractiveLog);
        await Assert.That(opened).IsEqualTo(1);
        var boxes = host.Shown.Single().Widgets.OfType<CheckBox>().ToList();
        using (Assert.Multiple())
        {
            await Assert.That(boxes.Select(b => b.Id)).IsEquivalentTo(new string?[]
            {
                UninstallPage.RemoveAppDataId, UninstallExternalFiles.ChoiceIdPrefix + "0", UninstallExternalFiles.ChoiceIdPrefix + "1",
            }, CollectionOrdering.Matching);
            await Assert.That(boxes[0].Label).IsEqualTo(DataLabel);
            await Assert.That(boxes[0].Default).IsFalse();
            await Assert.That(boxes[1].Label).Contains(ModelFile).Because("resolved with the injected known folders");
            await Assert.That(boxes[1].Default).IsTrue();
            await Assert.That(boxes[2].Default).IsFalse();
            await Assert.That(Installed).IsFalse();
            await Assert.That(_fs.Exists(ModelFile)).IsFalse();
            await Assert.That(_fs.Exists(SharedFile)).IsTrue();
        }
    }

    // ---- machine-wide relaunch, reserved flags, help --------------------------------------

    [Test]
    public async Task MachineWide_TheRelaunchCarriesTheFlagOnce_AndTheParentShowsNothing()
    {
        var h = await InstalledAsync();
        var writer = new InstallManifestWriter(_fs);
        var manifest = (await writer.ReadAsync(InstallPath, CancellationToken.None))!;
        await writer.WriteAsync(InstallPath, manifest with { InstalledPerUser = false }, CancellationToken.None);

        await Assert.That(await h.RunFullWithArgsAsync(["--uninstall", "--remove-external-files", "--path", InstallPath])).IsZero();

        await Assert.That(h.ShownMessages).IsEmpty();
        await Assert.That(h.Elevation.RelaunchRequests.Single().Count(a => a == "--remove-external-files")).IsEqualTo(1);
        await Assert.That(_fs.Exists(ModelFile)).IsTrue().Because("the parent removed nothing");
    }

    [Test]
    [Arguments("--keep-external-files")]
    [Arguments("--remove-external-files")]
    public async Task TheFlags_AreReserved_AndInHelp(string flag)
    {
        await Assert.That(ReservedCliFlags.All).Contains(flag);
        var builder = InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).AddCliFlag(flag, false);
        await Assert.That(() => builder.Build()).ThrowsExactly<InvalidOperationException>().WithMessageContaining("reserved");
    }

    [Test]
    public async Task Help_ListsBothFlags()
    {
        // TUnit captures each test's console output, so the help text is read from the test context.
        await Assert.That(await Installer().RunAsync(["--help"])).IsZero();
        await Assert.That(TestContext.Current!.GetStandardOutput()).Contains("--keep-external-files").And.Contains("--remove-external-files");
    }

    [Test]
    public async Task TheDispatcher_ParsesTheFlags()
    {
        await Assert.That(ModeDispatcher.Resolve(["--uninstall", "--keep-external-files"], false).KeepExternalFiles).IsTrue();
        await Assert.That(ModeDispatcher.Resolve(["--uninstall", "--remove-external-files"], false).RemoveExternalFiles).IsTrue();
        var both = ModeDispatcher.Resolve(["--uninstall", "--keep-external-files", "--remove-external-files"], false);
        await Assert.That(both.Kind).IsEqualTo(DispatchKind.Invalid);
        await Assert.That(both.Problem).Contains("cannot be used together");
    }

    // ---- fakes -----------------------------------------------------------------------------

    /// <summary>A window that answers with <c>answer</c>; records the pages and their seeded defaults.</summary>
    private sealed class PageHost(Func<PageState, InteractiveHostOutcome> answer) : IInteractiveHost
    {
        private PageState? _state;
        public List<PageSpec> Shown { get; } = [];
        public Dictionary<string, object?> Defaults { get; } = [];

        public IInteractiveHost Create(string title, IReadOnlyList<PageSpec> pages, IReadOnlyList<PageState> states)
        {
            Shown.AddRange(pages);
            _state = states[0];
            foreach (var (k, v) in _state.Snapshot()) Defaults[k] = v;
            return this;
        }

        public event Action<int>? PageChanged { add { } remove { } }
        public void PostToUiThread(Action action) => action();
        public void LockNavigation() { }
        public void LockBackNavigation() { }
        public InteractiveHostOutcome Run() => answer(_state!);
        public Func<bool>? CancelInterceptor { set { } }
        public Func<int, string?>? BeforeLeave { set { } }
        public void Close() { }
        public void Dispose() { }
    }

    private sealed class Messages(bool confirm) : IUserMessages
    {
        public List<string> Confirmed { get; } = [];
        public List<string> Infos { get; } = [];
        public void Error(string title, string text) { }
        public void Info(string title, string text) => Infos.Add(text);
        public bool Confirm(string title, string text) { Confirmed.Add(text); return confirm; }
    }

    /// <summary>Refuses to delete <c>lockedPath</c>, as Windows does while another program has it open.</summary>
    private sealed class LockedFileSystem(InMemoryFileSystem inner, string lockedPath) : IFileSystem
    {
        private IFileSystem Inner => inner;

        public Task<FileSystemResult> DeleteFileAsync(string path, CancellationToken ct) =>
            string.Equals(Path.GetFullPath(path), Path.GetFullPath(lockedPath), StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(FileSystemResult.FromException(new IOException("the file is in use by another program")))
                : Inner.DeleteFileAsync(path, ct);

        public Task<FileSystemResult> CopyFileAsync(string source, string dest, bool overwrite, CancellationToken ct) => Inner.CopyFileAsync(source, dest, overwrite, ct);
        public Task<FileSystemResult> MoveFileAsync(string source, string dest, bool overwrite, CancellationToken ct) => Inner.MoveFileAsync(source, dest, overwrite, ct);
        public Task<FileSystemResult> CreateDirectoryAsync(string path, CancellationToken ct) => Inner.CreateDirectoryAsync(path, ct);
        public Task<FileSystemResult> DeleteDirectoryAsync(string path, bool recursive, CancellationToken ct) => Inner.DeleteDirectoryAsync(path, recursive, ct);
        public Task<FileSystemResult<byte[]>> ReadAllBytesAsync(string path, CancellationToken ct) => Inner.ReadAllBytesAsync(path, ct);
        public Task<FileSystemResult> WriteAllBytesAsync(string path, byte[] data, CancellationToken ct) => Inner.WriteAllBytesAsync(path, data, ct);
        public Task<FileSystemResult<Stream>> OpenReadAsync(string path, CancellationToken ct) => Inner.OpenReadAsync(path, ct);
        public Task<FileSystemResult<Stream>> OpenWriteAsync(string path, CancellationToken ct) => Inner.OpenWriteAsync(path, ct);
        public Task<FileSystemResult> SetUnixFileModeAsync(string path, UnixFileMode mode, CancellationToken ct) => Inner.SetUnixFileModeAsync(path, mode, ct);
        public bool Exists(string path) => Inner.Exists(path);
        public bool DirectoryExists(string path) => Inner.DirectoryExists(path);
        public Task<string> ComputeSha256Async(string path, CancellationToken ct) => Inner.ComputeSha256Async(path, ct);
        public IEnumerable<string> EnumerateFiles(string path, string searchPattern = "*", bool recursive = false) => Inner.EnumerateFiles(path, searchPattern, recursive);
        public long GetFileSize(string path) => Inner.GetFileSize(path);
        public FileSystemEntryState GetEntryState(string path) => Inner.GetEntryState(path);
        public bool IsLink(string path) => Inner.IsLink(path);
        public IEnumerable<string> EnumerateFilesWithoutLinks(string path, string searchPattern) => Inner.EnumerateFilesWithoutLinks(path, searchPattern);
    }
}
