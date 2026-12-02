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
using NUnit.Framework;

namespace Instella.Installer.Runtime.Tests.ExternalFiles;

/// <summary>
/// Uninstall of external files (issue #12): one check box per file on the uninstall page (checked unless
/// shared), the silent defaults and the --keep-external-files / --remove-external-files flags, removal
/// after the app's files with the install-time guard, and the warning for a file that stays behind.
/// No real window opens: the page runs on a fake host.
/// </summary>
[TestFixture]
[NonParallelizable]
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

    [SetUp]
    public void SetUp()
    {
        _fs = new InMemoryFileSystem();
        _platform = new FakePlatformServices(OperatingSystem.IsWindows() ? Instella.Core.Platform.TargetPlatform.Windows
            : OperatingSystem.IsMacOS() ? Instella.Core.Platform.TargetPlatform.MacOS : Instella.Core.Platform.TargetPlatform.Linux);
    }

    [TearDown]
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
        Assert.That(await h.RunFullWithArgsAsync(["--install", "--silent", "--path", InstallPath]), Is.Zero, Log(h));
        if (withExternalFiles) Assert.That(_fs.Exists(ModelFile), Is.True, "the install placed the model");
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
            (_, _, _, _, _, _) => throw new AssertionException("no manager window"));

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
            ScopePrompt: (_, _) => throw new AssertionException("no scope page on uninstall"),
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

        Assert.That(await UninstallSilent(h), Is.Zero, Log(h));

        Assert.Multiple(() =>
        {
            Assert.That(Installed, Is.False, "the app is gone");
            Assert.That(_fs.Exists(ModelFile), Is.False, "unshared: removed");
            Assert.That(_fs.Exists(ExternalFilePaths.PartialOf(ModelFile)), Is.False);
            Assert.That(_fs.Exists(ExternalFilePaths.OldOf(ModelFile)), Is.False);
            Assert.That(_fs.DirectoryExists(modelFolder), Is.False, "its empty folder went");
            Assert.That(_fs.Exists(SharedFile), Is.True, "shared: kept");
            Assert.That(_fs.DirectoryExists(Known(KnownFolder.LocalAppData)), Is.True, "the known folder stays");
        });
    }

    [Test]
    public async Task Silent_RemovesEmptyParents_UpToButExcludingTheKnownFolder()
    {
        var h = await InstalledAsync(withShared: false);

        Assert.That(await UninstallSilent(h), Is.Zero, Log(h));

        var known = Known(KnownFolder.LocalAppData);
        Assert.That(_fs.DirectoryExists(Path.Combine(known, "ExampleCorp")), Is.False);
        Assert.That(_fs.DirectoryExists(known), Is.True);
    }

    [Test]
    public async Task Silent_KeepFlag_KeepsEveryFile()
    {
        var h = await InstalledAsync();

        Assert.That(await UninstallSilent(h, "--keep-external-files"), Is.Zero, Log(h));

        Assert.That(Installed, Is.False);
        Assert.That(_fs.Exists(ModelFile), Is.True);
        Assert.That(_fs.Exists(SharedFile), Is.True);
    }

    [Test]
    public async Task Silent_RemoveFlag_RemovesEveryFile_SharedToo()
    {
        var h = await InstalledAsync();

        Assert.That(await UninstallSilent(h, "--remove-external-files"), Is.Zero, Log(h));

        Assert.That(_fs.Exists(ModelFile), Is.False);
        Assert.That(_fs.Exists(SharedFile), Is.False);
    }

    [Test]
    public async Task BothFlags_Exit40_BeforeAnythingChanges()
    {
        var h = await InstalledAsync();
        var before = _fs.Snapshot().Keys.ToList();

        var exit = await UninstallSilent(h, "--keep-external-files", "--remove-external-files");

        Assert.That(exit, Is.EqualTo((int)InstellaExitCode.UsageInvalidArgs));
        Assert.That(_fs.Snapshot().Keys, Is.EquivalentTo(before));
    }

    [TestCase("--keep-external-files", "--install", "--silent")]
    [TestCase("--remove-external-files", "--install", "--silent")]
    [TestCase("--keep-external-files", "--recover")]
    [TestCase("--remove-external-files", "--manage")]
    public async Task AFlag_WithAnyOtherMode_Exits40(string flag, params string[] mode)
    {
        var h = Harness(Declaration());

        Assert.That(await h.RunFullWithArgsAsync([.. mode, flag, "--path", InstallPath]), Is.EqualTo((int)InstellaExitCode.UsageInvalidArgs));
    }

    [TestCase("--keep-external-files")]
    [TestCase("--remove-external-files")]
    public async Task WithoutExternalFiles_AFlagIsIgnored_WithALogLine(string flag)
    {
        var h = await InstalledAsync(withExternalFiles: false);

        Assert.That(await UninstallSilent(h, flag), Is.Zero, Log(h));

        Assert.That(Installed, Is.False);
        Assert.That(Log(h), Does.Contain($"{flag} ignored"));
    }

    [Test]
    public async Task AMissingFile_IsSkipped_AtInfo()
    {
        var h = await InstalledAsync(withShared: false);
        await _fs.DeleteFileAsync(ModelFile, CancellationToken.None);

        Assert.That(await UninstallSilent(h), Is.Zero, Log(h));

        var entry = h.LogSink.Entries.Single(e => e.Message.Contains("is not there", StringComparison.Ordinal));
        Assert.That(entry.Level, Is.EqualTo(InstellaLogLevel.Info));
        Assert.That(h.LogSink.Entries.Where(e => e.Level >= InstellaLogLevel.Warn && e.Message.Contains("external", StringComparison.Ordinal)), Is.Empty);
    }

    [Test]
    public async Task ARecordTheGuardRefuses_IsAWarning_AndTheExitCodeIsUnchanged()
    {
        var h = await InstalledAsync(withShared: false);
        var writer = new InstallManifestWriter(_fs);
        var manifest = (await writer.ReadAsync(InstallPath, CancellationToken.None))!;
        var record = manifest.ExternalFiles![0];
        await writer.WriteAsync(InstallPath, manifest with { ExternalFiles = [record with { Folder = "Windows" }] }, CancellationToken.None);

        Assert.That(await UninstallSilent(h), Is.Zero, Log(h));

        Assert.That(Installed, Is.False);
        Assert.That(_fs.Exists(ModelFile), Is.True, "a refused record deletes nothing");
        Assert.That(h.LogSink.Entries.Any(e => e.Level == InstellaLogLevel.Warn && e.Message.Contains("was not removed", StringComparison.Ordinal)), Is.True);
    }

    [Test]
    public async Task ALockedFile_IsAWarning_NotHandedToCleanup_AndTheExitCodeIsUnchanged()
    {
        await InstalledAsync(withShared: false);
        var locked = new LockedFileSystem(_fs, ModelFile);
        var messages = new Messages(confirm: true);
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);

        var exit = await RunInteractiveAsync(host, messages, locked);

        Assert.That(exit, Is.Zero, InteractiveLog);
        Assert.Multiple(() =>
        {
            Assert.That(Installed, Is.False, "the app is gone");
            Assert.That(_fs.Exists(ModelFile), Is.True, "the locked file stays");
            Assert.That(_sink.Entries.Any(e => e.Level == InstellaLogLevel.Warn && e.Message.Contains(ModelFile, StringComparison.Ordinal)), Is.True);
            Assert.That(messages.Infos.Single(), Does.Contain(ModelFile).And.Contain("in use"), "the end-of-uninstall notice names it");
            Assert.That(_fs.Exists(Path.Combine(InstallPath, UninstallTombstone.RelativePath)), Is.False, "nothing for cleanup");
        });
    }

    [Test]
    public async Task ALockedFile_Silent_IsOnlyLogged()
    {
        var h = await InstalledAsync(withShared: false);
        var locked = new LockedFileSystem(_fs, ModelFile);
        var messages = new Messages(confirm: true);

        var exit = await RunInteractiveAsync(new PageHost(_ => throw new AssertionException("silent shows no page")), messages, locked, "--silent");

        Assert.That(exit, Is.Zero, InteractiveLog);
        Assert.That(_fs.Exists(ModelFile), Is.True);
        Assert.That(messages.Infos, Is.Empty);
    }

    // ---- interactive: the uninstall page --------------------------------------------------

    [Test]
    public async Task Interactive_ThePageHasOneBoxPerFile_CheckedUnlessShared()
    {
        await InstalledAsync();
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);

        Assert.That(await RunInteractiveAsync(host, new Messages(confirm: false)), Is.Zero, InteractiveLog);

        var page = host.Shown.Single();
        Assert.Multiple(() =>
        {
            Assert.That(page.ContinueLabel, Is.EqualTo("&Uninstall"));
            Assert.That(page.Widgets.OfType<Heading>().Single().Text, Is.EqualTo("Uninstall ExampleApp"));
            Assert.That(page.Widgets.OfType<Paragraph>().Single().Text, Does.Contain("Are you sure"));
        });
        var boxes = page.Widgets.OfType<CheckBox>().ToList();
        Assert.That(boxes, Has.Count.EqualTo(2));
        Assert.Multiple(() =>
        {
            Assert.That(boxes[0].Label, Does.Contain("Example LLM").And.Contain("KB").And.Contain(ModelFile));
            Assert.That(boxes[0].Default, Is.True, "not shared: checked");
            Assert.That(boxes[1].Label, Does.Contain("Shared runtime").And.Contain(SharedFile));
            Assert.That(boxes[1].Default, Is.False, "shared: unchecked");
            Assert.That(_fs.Exists(ModelFile), Is.False, "the checked file went");
            Assert.That(_fs.Exists(SharedFile), Is.True, "the unchecked file stayed");
        });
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

        Assert.That(await RunInteractiveAsync(host, new Messages(confirm: false)), Is.Zero, InteractiveLog);

        Assert.That(_fs.Exists(ModelFile), Is.True);
        Assert.That(_fs.Exists(SharedFile), Is.False);
    }

    [TestCase("--keep-external-files", false, false)]
    [TestCase("--remove-external-files", true, true)]
    public async Task Interactive_AFlagSetsTheDefaults(string flag, bool model, bool shared)
    {
        await InstalledAsync();
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);

        Assert.That(await RunInteractiveAsync(host, new Messages(confirm: false), fs: null, flag), Is.Zero, InteractiveLog);

        Assert.That(host.Defaults[UninstallExternalFiles.ChoiceIdPrefix + "0"], Is.EqualTo(model));
        Assert.That(host.Defaults[UninstallExternalFiles.ChoiceIdPrefix + "1"], Is.EqualTo(shared));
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

        Assert.That(await RunInteractiveAsync(host, new Messages(confirm: false)), Is.EqualTo((int)InstellaExitCode.UserCancelled));

        Assert.That(onThePage, Is.EqualTo(Model), "the page lists the file that is in place after recovery");
        Assert.That(_fs.Exists(ExternalFilesJournal.PathOf(InstallPath)), Is.False);
    }

    [Test]
    public async Task Interactive_Cancel_Exits1_WithNothingChanged()
    {
        await InstalledAsync();
        var before = _fs.Snapshot().Keys.ToList();
        var host = new PageHost(_ => InteractiveHostOutcome.Cancelled);

        var exit = await RunInteractiveAsync(host, new Messages(confirm: true));

        Assert.That(exit, Is.EqualTo((int)InstellaExitCode.UserCancelled));
        Assert.That(_fs.Snapshot().Keys, Is.EquivalentTo(before));
    }

    [Test]
    public async Task Interactive_WithoutExternalFiles_KeepsTheYesNoBox()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("the Yes/No box is Windows-only");
        await InstalledAsync(withExternalFiles: false);
        var host = new PageHost(_ => throw new AssertionException("no page without external files"));
        var messages = new Messages(confirm: true);

        Assert.That(await RunInteractiveAsync(host, messages), Is.Zero, InteractiveLog);

        Assert.That(host.Shown, Is.Empty);
        Assert.That(messages.Confirmed, Is.EqualTo(new[] { "Are you sure you want to uninstall ExampleApp?" }));
    }

    [Test]
    public async Task Interactive_AnEmptyList_KeepsTheYesNoBox()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("the Yes/No box is Windows-only");
        await InstalledAsync(withExternalFiles: false);
        var writer = new InstallManifestWriter(_fs);
        var manifest = (await writer.ReadAsync(InstallPath, CancellationToken.None))!;
        await writer.WriteAsync(InstallPath, manifest with { ExternalFiles = [] }, CancellationToken.None);
        var host = new PageHost(_ => throw new AssertionException("no page for an empty list"));
        var messages = new Messages(confirm: true);

        Assert.That(await RunInteractiveAsync(host, messages), Is.Zero, InteractiveLog);

        Assert.That(messages.Confirmed, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Manage_Uninstall_ShowsTheSamePage_WithTheDataChoiceAndExternalFileRows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Ignore("the manage window is Windows-only");
        await InstalledAsync();
        var host = new PageHost(_ => InteractiveHostOutcome.Completed);
        var opened = 0;

        var exit = await RunAsync(["--manage", "--path", InstallPath], host, new Messages(confirm: false), fs: null,
            Installer(dataChoice: true), (_, _, _, _, _, _) => { opened++; return ManagerAction.Uninstall; });

        Assert.That(exit, Is.Zero, InteractiveLog);
        Assert.That(opened, Is.EqualTo(1));
        var boxes = host.Shown.Single().Widgets.OfType<CheckBox>().ToList();
        Assert.Multiple(() =>
        {
            Assert.That(boxes.Select(b => b.Id), Is.EqualTo(new[]
            {
                UninstallPage.RemoveAppDataId, UninstallExternalFiles.ChoiceIdPrefix + "0", UninstallExternalFiles.ChoiceIdPrefix + "1",
            }));
            Assert.That(boxes[0].Label, Is.EqualTo(DataLabel));
            Assert.That(boxes[0].Default, Is.False);
            Assert.That(boxes[1].Label, Does.Contain(ModelFile), "resolved with the injected known folders");
            Assert.That(boxes[1].Default, Is.True);
            Assert.That(boxes[2].Default, Is.False);
            Assert.That(Installed, Is.False);
            Assert.That(_fs.Exists(ModelFile), Is.False);
            Assert.That(_fs.Exists(SharedFile), Is.True);
        });
    }

    // ---- machine-wide relaunch, reserved flags, help --------------------------------------

    [Test]
    public async Task MachineWide_TheRelaunchCarriesTheFlagOnce_AndTheParentShowsNothing()
    {
        var h = await InstalledAsync();
        var writer = new InstallManifestWriter(_fs);
        var manifest = (await writer.ReadAsync(InstallPath, CancellationToken.None))!;
        await writer.WriteAsync(InstallPath, manifest with { InstalledPerUser = false }, CancellationToken.None);

        Assert.That(await h.RunFullWithArgsAsync(["--uninstall", "--remove-external-files", "--path", InstallPath]), Is.Zero);

        Assert.That(h.ShownMessages, Is.Empty);
        Assert.That(h.Elevation.RelaunchRequests.Single().Count(a => a == "--remove-external-files"), Is.EqualTo(1));
        Assert.That(_fs.Exists(ModelFile), Is.True, "the parent removed nothing");
    }

    [TestCase("--keep-external-files")]
    [TestCase("--remove-external-files")]
    public void TheFlags_AreReserved_AndInHelp(string flag)
    {
        Assert.That(ReservedCliFlags.All, Does.Contain(flag));
        var builder = InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).AddCliFlag(flag, false);
        Assert.That(() => builder.Build(), Throws.InvalidOperationException.With.Message.Contains("reserved"));
    }

    [Test]
    public async Task Help_ListsBothFlags()
    {
        var original = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            Assert.That(await Installer().RunAsync(["--help"]), Is.Zero);
        }
        finally
        {
            Console.SetOut(original);
        }
        Assert.That(writer.ToString(), Does.Contain("--keep-external-files").And.Contain("--remove-external-files"));
    }

    [Test]
    public void TheDispatcher_ParsesTheFlags()
    {
        Assert.That(ModeDispatcher.Resolve(["--uninstall", "--keep-external-files"], false).KeepExternalFiles, Is.True);
        Assert.That(ModeDispatcher.Resolve(["--uninstall", "--remove-external-files"], false).RemoveExternalFiles, Is.True);
        var both = ModeDispatcher.Resolve(["--uninstall", "--keep-external-files", "--remove-external-files"], false);
        Assert.That(both.Kind, Is.EqualTo(DispatchKind.Invalid));
        Assert.That(both.Problem, Does.Contain("cannot be used together"));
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
