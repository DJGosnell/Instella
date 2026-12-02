using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Core.Services;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Installation.BuiltIn;
using Instella.Installer.Runtime.Installation.ExternalFiles;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Testing;
using NUnit.Framework;

namespace Instella.Installer.Runtime.Tests.ExternalFiles;

/// <summary>
/// The <c>external-files</c> install step through the real installer on the harness fakes: first install,
/// verification failures, refused locations, upgrade/repair skip rules, the swap and its rollback, crash
/// recovery at both crash points, and dropped entries.
/// </summary>
[TestFixture]
public class ExternalFilesInstallTests
{
    private const string Url = "https://downloads.example.test/llm.gguf";
    private const string ModelPath = "ExampleCorp/models/llm.gguf";
    private static readonly string Upgrade = OperatingSystem.IsWindows() ? "ExampleApp.Upgrade.exe" : "ExampleApp.Upgrade";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "instella-external", Guid.NewGuid().ToString("N"));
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

    private sealed record Ext(string Path, byte[] Bytes, string Url = Url, bool Shared = false, string Folder = "LocalAppData",
        string? Name = null, long? Size = null, string? Sha = null);

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string Declaration(params Ext[] files) => JsonSerializer.Serialize(new
    {
        contractVersion = 1,
        files = files.Select(f => new Dictionary<string, object?>
        {
            ["name"] = f.Name,
            ["url"] = f.Url,
            ["sha256"] = f.Sha ?? Sha(f.Bytes),
            ["size"] = f.Size ?? f.Bytes.Length,
            ["folder"] = f.Folder,
            ["path"] = f.Path,
            ["shared"] = f.Shared,
        }).ToArray(),
    });

    private InstellaTestHarness Harness(string version, string? declaration, Func<InstallerBuilder, InstallerBuilder>? configure = null,
        ElevationMode elevation = ElevationMode.PerUser, bool elevated = false, bool upgradeProgram = false)
    {
        var builder = InstellaInstaller.Create()
            .WithApp("ExampleApp", "com.example.app", Version.Parse(version))
            .WithExecutableName("ExampleApp.exe")
            .WithElevation(elevation);
        var payload = new Dictionary<string, string> { ["ExampleApp.exe"] = $"app {version}" };
        if (declaration is not null) payload[ExternalFilesDeclarations.FileName] = declaration;
        if (upgradeProgram)
        {
            payload[Upgrade] = "upgrade program";
            payload["instella-upgrade.json"] = """{"contractVersion":1,"program":"ExampleApp.Upgrade"}""";
        }
        var harness = InstellaTestHarness.Create()
            .WithInstaller((configure?.Invoke(builder) ?? builder).Build())
            .WithFileSystem(_fs)
            .WithPlatformServices(_platform)
            .WithKnownFoldersAt(FoldersRoot)
            .WithElevationService(new FakeElevationService(isElevated: elevated))
            .WithPayload(payload)
            .Build();
        _harnesses.Add(harness);
        return harness;
    }

    private Task<int> Install(InstellaTestHarness h) => h.RunFullWithArgsAsync(["--install", "--silent", "--path", InstallPath]);

    private string Known(KnownFolder folder, InstallationScope scope = InstallationScope.PerUser)
    {
        var probe = InstellaTestHarness.Create().WithKnownFoldersAt(FoldersRoot).Build();
        return probe.KnownFolderPath(folder, scope);
    }

    private string Target(string path = ModelPath, KnownFolder folder = KnownFolder.LocalAppData) =>
        Path.Combine(Known(folder), path.Replace('/', Path.DirectorySeparatorChar));

    private byte[]? Live(string path) => _fs.Exists(path) ? _fs.Snapshot()[Path.GetFullPath(path)] : null;

    private Task<InstalledManifest?> Manifest() => new InstallManifestWriter(_fs).ReadAsync(InstallPath, CancellationToken.None);

    private static string Log(InstellaTestHarness h) => string.Join("\n", h.LogSink.Entries.Select(e => $"{e.Level} {e.Message}"));

    private void AssertNoSiblings(string final)
    {
        Assert.That(_fs.Exists(ExternalFilePaths.PartialOf(final)), Is.False, "no partial file remains");
        Assert.That(_fs.Exists(ExternalFilePaths.OldOf(final)), Is.False, "no previous copy remains");
    }

    private bool JournalExists() => _fs.Exists(ExternalFilesJournal.PathOf(InstallPath));

    /// <summary>A copy of the file system as it is now: what a crash would leave on disk.</summary>
    private InMemoryFileSystem Image()
    {
        var image = new InMemoryFileSystem();
        foreach (var (path, bytes) in _fs.Snapshot()) image.AddFile(path, bytes);
        return image;
    }

    private Task RecoverAsync(InMemoryFileSystem fs) =>
        ServiceRecovery.RecoverAsync(fs, InstallPath, declared: null, manager: null, new RecordingLogger(new RecordingSink()), CancellationToken.None);

    // ---- first install ---------------------------------------------------------------------

    [Test]
    public async Task AFirstInstall_PlacesTheFile_AndRecordsIt_ManifestVersionStays4()
    {
        var model = Bytes("model v1");
        var h = Harness("1.0", Declaration(new Ext(ModelPath, model, Name: "Example LLM")));
        h.AnswerDownload(Url, DownloadAnswer.Bytes(model));

        Assert.That(await Install(h), Is.Zero, Log(h));

        Assert.That(Live(Target()), Is.EqualTo(model));
        AssertNoSiblings(Target());
        Assert.That(JournalExists(), Is.False, "the journal goes with the install");
        Assert.That(h.Downloads.Select(u => u.AbsoluteUri), Is.EqualTo(new[] { Url }));
        var manifest = await Manifest();
        Assert.That(manifest!.ManifestVersion, Is.EqualTo(4));
        Assert.That(manifest.ExternalFiles, Is.EqualTo(new[]
        {
            new ManifestExternalFile("Example LLM", "LocalAppData", ModelPath, Sha(model), model.Length, false),
        }));
    }

    [Test]
    public async Task WithoutADeclaration_NothingIsDownloaded_AndNothingRecorded()
    {
        var h = Harness("1.0", declaration: null);
        Assert.That(await Install(h), Is.Zero, Log(h));
        Assert.That(h.Downloads, Is.Empty);
        Assert.That((await Manifest())!.ExternalFiles, Is.Null);
    }

    [Test]
    public async Task ARefusedDeclaration_FailsTheInstall_Exit10()
    {
        var h = Harness("1.0", """{"contractVersion":2,"files":[]}""");
        Assert.That(await Install(h), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
        Assert.That(Log(h), Does.Contain("Install the latest installer of the app"));
        Assert.That(await Manifest(), Is.Null);
    }

    [TestCase("hash")]
    [TestCase("larger")]
    [TestCase("shorter")]
    public async Task ADownloadThatDoesNotMatch_FailsWithExit10_AndRollsBack(string kind)
    {
        var model = Bytes("model v1");
        var served = kind switch
        {
            "hash" => Bytes("model v2"),
            "larger" => Bytes("model v1 and more"),
            _ => Bytes("model"),
        };
        var h = Harness("1.0", Declaration(new Ext(ModelPath, model, Name: "Example LLM")));
        h.AnswerDownload(Url, DownloadAnswer.Bytes(served));

        Assert.That(await Install(h), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));

        var log = Log(h);
        Assert.That(log, Does.Contain($"external file 'Example LLM' (LocalAppData/{ModelPath})"));
        Assert.That(log, Does.Contain(kind switch
        {
            "hash" => "its SHA-256 is",
            "larger" => "larger than the declared size",
            _ => "ended after 5 of the declared 8 bytes",
        }));
        Assert.That(_fs.Exists(Target()), Is.False, "nothing under the final name");
        AssertNoSiblings(Target());
        Assert.That(_fs.Exists(Path.Combine(InstallPath, "ExampleApp.exe")), Is.False, "the install is rolled back");
        Assert.That(await Manifest(), Is.Null);
        Assert.That(_fs.DirectoryExists(Path.GetDirectoryName(Target())!), Is.False, "the folders it created are removed");
    }

    [Test]
    public async Task AFailedOrStalledOrUnansweredDownload_FailsTheInstall()
    {
        var model = Bytes("model v1");
        foreach (var (answer, expected) in new (DownloadAnswer?, string)[]
                 { (DownloadAnswer.Fail("connection reset"), "connection reset"), (DownloadAnswer.Stall(), "no data arrived"), (null, "no answer for") })
        {
            var h = Harness("1.0", Declaration(new Ext(ModelPath, model)));
            if (answer is not null) h.AnswerDownload(Url, answer);
            Assert.That(await Install(h), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
            Assert.That(Log(h), Does.Contain(expected).And.Contain(ModelPath));
            Assert.That(_fs.Exists(Target()), Is.False);
            AssertNoSiblings(Target());
        }
    }

    [Test]
    public async Task AStalledDownload_SaysSo()
    {
        var h = Harness("1.0", Declaration(new Ext(ModelPath, Bytes("m"))));
        h.AnswerDownload(Url, DownloadAnswer.Stall());
        h.DownloadStallTimeout = TimeSpan.FromMilliseconds(100);
        Assert.That(await Install(h), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
        Assert.That(Log(h), Does.Contain("no data arrived for 0.1 seconds"));
    }

    // ---- refused locations -----------------------------------------------------------------

    [TestCase("LocalAppData")]
    [TestCase("RoamingAppData")]
    public async Task AMachineWideInstall_RefusesAPerUserFolder(string folder)
    {
        var h = Harness("1.0", Declaration(new Ext(ModelPath, Bytes("m"), Folder: folder)), elevation: ElevationMode.SystemWide, elevated: true);
        Assert.That(await Install(h), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure), Log(h));
        Assert.That(Log(h), Does.Contain(KnownFolderResolver.UnavailableReason(Enum.Parse<KnownFolder>(folder), InstallationScope.SystemWide)));
        Assert.That(h.Downloads, Is.Empty, "refused before anything is downloaded");
    }

    [Test]
    public async Task AMachineWideInstall_PlacesAProgramDataFile()
    {
        var model = Bytes("m");
        var h = Harness("1.0", Declaration(new Ext(ModelPath, model, Folder: "ProgramData")), elevation: ElevationMode.SystemWide, elevated: true);
        h.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        Assert.That(await Install(h), Is.Zero, Log(h));
        Assert.That(Live(Path.Combine(Known(KnownFolder.ProgramData, InstallationScope.SystemWide), "ExampleCorp", "models", "llm.gguf")), Is.EqualTo(model));
    }

    [Test]
    public async Task APathInsideTheInstallFolder_IsRefused()
    {
        // The install folder under %LOCALAPPDATA%, and the file inside it.
        var installPath = Path.Combine(Known(KnownFolder.LocalAppData), "ExampleApp");
        var h = Harness("1.0", Declaration(new Ext("ExampleApp/models/llm.gguf", Bytes("m"))));
        var exit = await h.RunFullWithArgsAsync(["--install", "--silent", "--path", installPath]);
        Assert.That(exit, Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
        Assert.That(Log(h), Does.Contain("is the folder being installed, or inside it"));
    }

    [Test]
    public async Task AFolderOfAnotherInstellaInstallation_IsRefused()
    {
        _fs.AddFile(Path.Combine(Known(KnownFolder.LocalAppData), "Other", InstellaOwnedPaths.InstalledManifest), Bytes("{}"));
        var h = Harness("1.0", Declaration(new Ext("Other/models/llm.gguf", Bytes("m"))));
        Assert.That(await Install(h), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
        Assert.That(Log(h), Does.Contain("Instella installation"));
    }

    [Test]
    public async Task AFolderThroughALink_IsRefused()
    {
        _fs.AddLink(Path.Combine(Known(KnownFolder.LocalAppData), "ExampleCorp"));
        var h = Harness("1.0", Declaration(new Ext(ModelPath, Bytes("m"))));
        Assert.That(await Install(h), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
        Assert.That(Log(h), Does.Contain("symbolic link or junction"));
    }

    [Test]
    public async Task AKnownFolderRootsSharedSubfolder_IsRefused()
    {
        var h = Harness("1.0", Declaration(new Ext("Microsoft/llm.gguf", Bytes("m"))));
        Assert.That(await Install(h), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
        Assert.That(h.Downloads, Is.Empty);
    }

    // ---- upgrade and repair ----------------------------------------------------------------

    [Test]
    public async Task AnUpgrade_WithTheSameHash_DownloadsNothing()
    {
        var model = Bytes("model v1");
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, model)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        Assert.That(await Install(v1), Is.Zero, Log(v1));

        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, model)));
        Assert.That(await Install(v2), Is.Zero, Log(v2));
        Assert.That(v2.Downloads, Is.Empty);
        Assert.That(Live(Target()), Is.EqualTo(model));
        Assert.That((await Manifest())!.ExternalFiles!.Single().Sha256, Is.EqualTo(Sha(model)));
    }

    [Test]
    public async Task ARepair_ReHashes_AndDownloadsOnlyOnAMismatch()
    {
        var model = Bytes("model v1");
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, model)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        Assert.That(await Install(v1), Is.Zero, Log(v1));

        var intact = Harness("1.0", Declaration(new Ext(ModelPath, model)));
        Assert.That(await Install(intact), Is.Zero, Log(intact));
        Assert.That(intact.Downloads, Is.Empty, "an intact file is not downloaded again");

        _fs.AddFile(Target(), Bytes("model XX"));   // same size, other bytes
        var damaged = Harness("1.0", Declaration(new Ext(ModelPath, model)));
        damaged.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        Assert.That(await Install(damaged), Is.Zero, Log(damaged));
        Assert.That(damaged.Downloads, Has.Count.EqualTo(1));
        Assert.That(Live(Target()), Is.EqualTo(model));
        AssertNoSiblings(Target());
    }

    [Test]
    public async Task AnUpgrade_ThatChangesTheHash_SwapsTheFileIn()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2 bigger"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        Assert.That(await Install(v1), Is.Zero);

        byte[]? oldDuringRun = null;
        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), b => b.AddStep("observe", s => s.InStage(InstallStage.Register)
            .Execute((_, _, _) =>
            {
                oldDuringRun = Live(ExternalFilePaths.OldOf(Target()));
                return Task.FromResult(StepResult.Ok);
            }).NoRollbackNeeded("t")));
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        Assert.That(await Install(v2), Is.Zero, Log(v2));

        Assert.That(oldDuringRun, Is.EqualTo(old), "the previous file is kept aside until the install is final");
        Assert.That(Live(Target()), Is.EqualTo(@new));
        AssertNoSiblings(Target());
        Assert.That((await Manifest())!.ExternalFiles!.Single().Sha256, Is.EqualTo(Sha(@new)));
    }

    [Test]
    public async Task AFailingFinalizeStep_LeavesTheOldFile_ByteForByte()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        Assert.That(await Install(v1), Is.Zero);

        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), b => b.AddStep("fail", s => s.InStage(InstallStage.Finalize)
            .Execute((_, _, _) => Task.FromResult(StepResult.Fail("boom"))).NoRollbackNeeded("t")));
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        Assert.That(await Install(v2), Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));

        Assert.That(Live(Target()), Is.EqualTo(old));
        AssertNoSiblings(Target());
        Assert.That(JournalExists(), Is.False);
        Assert.That((await Manifest())!.Version, Is.EqualTo(new Version(1, 0, 0)));
    }

    [Test]
    public async Task AFailingAppUpgradeProgram_LeavesTheOldFile_ByteForByte()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        Assert.That(await Install(v1), Is.Zero);

        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), upgradeProgram: true);
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        v2.WhenProgramRuns(_ => ProgramOutcome.Exit(1));
        Assert.That(await Install(v2), Is.EqualTo((int)InstellaExitCode.InstallAppUpgradeFailed));

        Assert.That(Live(Target()), Is.EqualTo(old));
        AssertNoSiblings(Target());
        Assert.That((await Manifest())!.ExternalFiles!.Single().Sha256, Is.EqualTo(Sha(old)));
    }

    // ---- crash recovery --------------------------------------------------------------------

    [Test]
    public async Task ACrashAfterTheSwap_BeforeCommit_IsRecoveredToTheOldFile()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        Assert.That(await Install(v1), Is.Zero);

        InMemoryFileSystem? crash = null;
        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), b => b.AddStep("crash", s => s.InStage(InstallStage.Register)
            .Execute((_, _, _) =>
            {
                crash = Image();
                return Task.FromResult(StepResult.Ok);
            }).NoRollbackNeeded("t")));
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        Assert.That(await Install(v2), Is.Zero);
        Assert.That(crash!.Exists(ExternalFilePaths.OldOf(Target())), Is.True, "the image is after the swap");

        await RecoverAsync(crash);

        Assert.That(crash.Snapshot()[Path.GetFullPath(Target())], Is.EqualTo(old));
        Assert.That(crash.Exists(ExternalFilePaths.OldOf(Target())), Is.False);
        Assert.That(crash.Exists(ExternalFilesJournal.PathOf(InstallPath)), Is.False);
    }

    [Test]
    public async Task ACrashAfterCommit_BeforeCleanup_KeepsTheNewFile()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        Assert.That(await Install(v1), Is.Zero);

        InMemoryFileSystem? crash = null;
        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), b => b.AddStep("crash", s => s.InStage(InstallStage.Finalize)
            .Execute((_, _, _) =>
            {
                crash = Image();
                return Task.FromResult(StepResult.Ok);
            }).NoRollbackNeeded("t")));
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        Assert.That(await Install(v2), Is.Zero);
        Assert.That(crash!.Exists(ExternalFilePaths.OldOf(Target())), Is.True, "the image is before the clean-up");

        await RecoverAsync(crash);

        Assert.That(crash.Snapshot()[Path.GetFullPath(Target())], Is.EqualTo(@new));
        Assert.That(crash.Exists(ExternalFilePaths.OldOf(Target())), Is.False);
        Assert.That(crash.Exists(ExternalFilesJournal.PathOf(InstallPath)), Is.False);
    }

    [Test]
    public async Task ACrashDuringAFirstInstall_IsRecoveredToNoFile()
    {
        var model = Bytes("model v1");
        InMemoryFileSystem? crash = null;
        var h = Harness("1.0", Declaration(new Ext(ModelPath, model)), b => b.AddStep("crash", s => s.InStage(InstallStage.Register)
            .Execute((_, _, _) =>
            {
                crash = Image();
                return Task.FromResult(StepResult.Ok);
            }).NoRollbackNeeded("t")));
        h.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        Assert.That(await Install(h), Is.Zero);

        await RecoverAsync(crash!);

        Assert.That(crash!.Exists(Target()), Is.False);
        Assert.That(crash.DirectoryExists(Path.Combine(Known(KnownFolder.LocalAppData), "ExampleCorp")), Is.False, "the folders it created go");
    }

    [Test]
    public async Task TheNextInstallerRun_RecoversALeftJournal()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        Assert.That(await Install(v1), Is.Zero);

        // A crashed v2 run: the new file swapped in, the journal written, the manifest still v1.
        _fs.AddFile(ExternalFilePaths.OldOf(Target()), old);
        _fs.AddFile(Target(), @new);
        await ExternalFilesJournal.WriteAsync(_fs, ExternalFilesJournal.Create(InstallPath, new Version(2, 0),
            [new ExternalSwap("llm.gguf", Target(), HadOld: true, [])], []), CancellationToken.None);

        // Another repair of v1 runs recovery first.
        var repair = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        Assert.That(await Install(repair), Is.Zero, Log(repair));
        Assert.That(Live(Target()), Is.EqualTo(old));
        AssertNoSiblings(Target());
        Assert.That(repair.Downloads, Is.Empty);
    }

    [Test]
    public async Task RecoverMode_RecoversALeftJournal()
    {
        var old = Bytes("model v1");
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        Assert.That(await Install(v1), Is.Zero);
        _fs.AddFile(ExternalFilePaths.OldOf(Target()), old);
        _fs.AddFile(Target(), Bytes("model v2"));
        await ExternalFilesJournal.WriteAsync(_fs, ExternalFilesJournal.Create(InstallPath, new Version(2, 0),
            [new ExternalSwap("llm.gguf", Target(), HadOld: true, [])], []), CancellationToken.None);

        var h = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        await h.RunFullWithArgsAsync(["--recover", "--path", InstallPath, "--silent"]);
        Assert.That(Live(Target()), Is.EqualTo(old), Log(h));
        Assert.That(JournalExists(), Is.False);
    }

    // ---- dropped entries -------------------------------------------------------------------

    [Test]
    public async Task AnUpgrade_DeletesADroppedEntry_AndItsEmptyFolders_ButKeepsASharedOne()
    {
        var (a, b) = (Bytes("model a"), Bytes("model b"));
        const string urlB = "https://downloads.example.test/b.bin";
        var v1 = Harness("1.0", Declaration(new Ext("ExampleCorp/models/deep/a.bin", a), new Ext("Shared/b.bin", b, Url: urlB, Shared: true)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(a));
        v1.AnswerDownload(urlB, DownloadAnswer.Bytes(b));
        Assert.That(await Install(v1), Is.Zero, Log(v1));
        _fs.AddFile(Target("ExampleCorp/keep.txt"), Bytes("not ours"));

        var v2 = Harness("2.0", Declaration());
        Assert.That(await Install(v2), Is.Zero, Log(v2));

        Assert.That(_fs.Exists(Target("ExampleCorp/models/deep/a.bin")), Is.False);
        Assert.That(_fs.DirectoryExists(Path.Combine(Known(KnownFolder.LocalAppData), "ExampleCorp", "models")), Is.False, "empty parents go");
        Assert.That(_fs.Exists(Target("ExampleCorp/keep.txt")), Is.True, "a folder with other files stays");
        Assert.That(Live(Target("Shared/b.bin")), Is.EqualTo(b), "a shared file is kept");
        Assert.That(_fs.DirectoryExists(Known(KnownFolder.LocalAppData)), Is.True, "never the known folder");
        Assert.That((await Manifest())!.ExternalFiles, Is.Null);
    }

    [Test]
    public async Task AFailedUpgrade_DeletesNoDroppedEntry()
    {
        var a = Bytes("model a");
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, a)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(a));
        Assert.That(await Install(v1), Is.Zero);

        var v2 = Harness("2.0", declaration: null, b => b.AddStep("fail", s => s.InStage(InstallStage.Finalize)
            .Execute((_, _, _) => Task.FromResult(StepResult.Fail("boom"))).NoRollbackNeeded("t")));
        Assert.That(await Install(v2), Is.Not.Zero);
        Assert.That(Live(Target()), Is.EqualTo(a));
        Assert.That((await Manifest())!.ExternalFiles, Has.Count.EqualTo(1));
    }

    // ---- preview and wizard ----------------------------------------------------------------

    [Test]
    public void TheStep_RunsRightAfterExtractPayload_AndPreviewListsIt()
    {
        var names = OfflineInstallRunner.BuildDefaultSteps().Select(s => s.Name).ToList();
        Assert.That(names.IndexOf(ExternalFilesStep.StepName), Is.EqualTo(names.IndexOf("extract-payload") + 1));

        var config = ((InstellaInstallerImpl)InstellaInstaller.Create().WithApp("A", "com.a", new Version(1, 0))
            .WithExecutableName("A.exe").Build()).ConfigForTests;
        var preview = global::Instella.Installer.Runtime.Runners.PreviewStepLists.Build(config, InstallerMode.FirstInstall).Select(s => s.Name);
        Assert.That(preview, Does.Contain(ExternalFilesStep.StepName));
    }

    [Test]
    public void TheWizard_ShowsDownloadingTheFile_WithByteProgress()
    {
        var entry = new ExternalFileEntry
        {
            Name = "Example LLM", Url = new Uri(Url), Sha256 = new string('0', 64), Size = 4L * 1024 * 1024 * 1024,
            Folder = "LocalAppData", Path = ModelPath,
        };
        var status = ExternalFilesStep.Status(entry, 1024L * 1024 * 1024);
        Assert.That(status, Is.EqualTo("Downloading Example LLM… (1.0 GB of 4.0 GB)"));
        var shown = global::Instella.Installer.Runtime.Runners.InteractiveInstallRunner.HostProgressSink.Format(
            new OverallProgress(0.3, InstallStage.Extract, ExternalFilesStep.StepName, status),
            StepDisplayNames.Map(OfflineInstallRunner.BuildDefaultSteps()));
        Assert.That(shown, Is.EqualTo(status));
        Assert.That(StepDisplayNames.Map(OfflineInstallRunner.BuildDefaultSteps())[ExternalFilesStep.StepName], Is.EqualTo("Downloading files"));
    }
}
