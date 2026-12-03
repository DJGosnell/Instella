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
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.ExternalFiles;

/// <summary>
/// The <c>external-files</c> install step through the real installer on the harness fakes: first install,
/// verification failures, refused locations, upgrade/repair skip rules, the swap and its rollback, crash
/// recovery at both crash points, and dropped entries.
/// </summary>
[NotInParallel("Statics")]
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

    private async Task AssertNoSiblings(string final)
    {
        await Assert.That(_fs.Exists(ExternalFilePaths.PartialOf(final))).IsFalse().Because("no partial file remains");
        await Assert.That(_fs.Exists(ExternalFilePaths.OldOf(final))).IsFalse().Because("no previous copy remains");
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

        await Assert.That(await Install(h)).IsZero().Because(Log(h));

        await Assert.That(Live(Target())).IsEquivalentTo(model, CollectionOrdering.Matching);
        await AssertNoSiblings(Target());
        await Assert.That(JournalExists()).IsFalse().Because("the journal goes with the install");
        await Assert.That(h.Downloads.Select(u => u.AbsoluteUri)).IsEquivalentTo(new[] { Url }, CollectionOrdering.Matching);
        var manifest = await Manifest();
        await Assert.That(manifest!.ManifestVersion).IsEqualTo(4);
        await Assert.That(manifest.ExternalFiles).IsEquivalentTo(new[]
        {
            new ManifestExternalFile("Example LLM", "LocalAppData", ModelPath, Sha(model), model.Length, false),
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task WithoutADeclaration_NothingIsDownloaded_AndNothingRecorded()
    {
        var h = Harness("1.0", declaration: null);
        await Assert.That(await Install(h)).IsZero().Because(Log(h));
        await Assert.That(h.Downloads).IsEmpty();
        await Assert.That((await Manifest())!.ExternalFiles).IsNull();
    }

    [Test]
    public async Task ARefusedDeclaration_FailsTheInstall_Exit10()
    {
        var h = Harness("1.0", """{"contractVersion":2,"files":[]}""");
        await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        await Assert.That(Log(h)).Contains("Install the latest installer of the app");
        await Assert.That(await Manifest()).IsNull();
    }

    [Test]
    [Arguments("hash")]
    [Arguments("larger")]
    [Arguments("shorter")]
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

        await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);

        var log = Log(h);
        await Assert.That(log).Contains($"external file 'Example LLM' (LocalAppData/{ModelPath})");
        await Assert.That(log).Contains(kind switch
        {
            "hash" => "its SHA-256 is",
            "larger" => "larger than the declared size",
            _ => "ended after 5 of the declared 8 bytes",
        });
        await Assert.That(_fs.Exists(Target())).IsFalse().Because("nothing under the final name");
        await AssertNoSiblings(Target());
        await Assert.That(_fs.Exists(Path.Combine(InstallPath, "ExampleApp.exe"))).IsFalse().Because("the install is rolled back");
        await Assert.That(await Manifest()).IsNull();
        await Assert.That(_fs.DirectoryExists(Path.GetDirectoryName(Target())!)).IsFalse().Because("the folders it created are removed");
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
            await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
            await Assert.That(Log(h)).Contains(expected).And.Contains(ModelPath);
            await Assert.That(_fs.Exists(Target())).IsFalse();
            await AssertNoSiblings(Target());
        }
    }

    [Test]
    public async Task AStalledDownload_SaysSo()
    {
        var h = Harness("1.0", Declaration(new Ext(ModelPath, Bytes("m"))));
        h.AnswerDownload(Url, DownloadAnswer.Stall());
        h.DownloadStallTimeout = TimeSpan.FromMilliseconds(100);
        await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        await Assert.That(Log(h)).Contains("no data arrived for 0.1 seconds");
    }

    // ---- refused locations -----------------------------------------------------------------

    [Test]
    [Arguments("LocalAppData")]
    [Arguments("RoamingAppData")]
    public async Task AMachineWideInstall_RefusesAPerUserFolder(string folder)
    {
        var h = Harness("1.0", Declaration(new Ext(ModelPath, Bytes("m"), Folder: folder)), elevation: ElevationMode.SystemWide, elevated: true);
        await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure).Because(Log(h));
        await Assert.That(Log(h)).Contains(KnownFolderResolver.UnavailableReason(Enum.Parse<KnownFolder>(folder), InstallationScope.SystemWide)!);
        await Assert.That(h.Downloads).IsEmpty().Because("refused before anything is downloaded");
    }

    [Test]
    public async Task AMachineWideInstall_PlacesAProgramDataFile()
    {
        var model = Bytes("m");
        var h = Harness("1.0", Declaration(new Ext(ModelPath, model, Folder: "ProgramData")), elevation: ElevationMode.SystemWide, elevated: true);
        h.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        await Assert.That(await Install(h)).IsZero().Because(Log(h));
        await Assert.That(Live(Path.Combine(Known(KnownFolder.ProgramData, InstallationScope.SystemWide), "ExampleCorp", "models", "llm.gguf"))).IsEquivalentTo(model, CollectionOrdering.Matching);
    }

    [Test]
    public async Task APathInsideTheInstallFolder_IsRefused()
    {
        // The install folder under %LOCALAPPDATA%, and the file inside it.
        var installPath = Path.Combine(Known(KnownFolder.LocalAppData), "ExampleApp");
        var h = Harness("1.0", Declaration(new Ext("ExampleApp/models/llm.gguf", Bytes("m"))));
        var exit = await h.RunFullWithArgsAsync(["--install", "--silent", "--path", installPath]);
        await Assert.That(exit).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        await Assert.That(Log(h)).Contains("is the folder being installed, or inside it");
    }

    [Test]
    public async Task AFolderOfAnotherInstellaInstallation_IsRefused()
    {
        _fs.AddFile(Path.Combine(Known(KnownFolder.LocalAppData), "Other", InstellaOwnedPaths.InstalledManifest), Bytes("{}"));
        var h = Harness("1.0", Declaration(new Ext("Other/models/llm.gguf", Bytes("m"))));
        await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        await Assert.That(Log(h)).Contains("Instella installation");
    }

    [Test]
    public async Task AFolderThroughALink_IsRefused()
    {
        _fs.AddLink(Path.Combine(Known(KnownFolder.LocalAppData), "ExampleCorp"));
        var h = Harness("1.0", Declaration(new Ext(ModelPath, Bytes("m"))));
        await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        await Assert.That(Log(h)).Contains("symbolic link or junction");
    }

    [Test]
    public async Task AKnownFolderRootsSharedSubfolder_IsRefused()
    {
        var h = Harness("1.0", Declaration(new Ext("Microsoft/llm.gguf", Bytes("m"))));
        await Assert.That(await Install(h)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);
        await Assert.That(h.Downloads).IsEmpty();
    }

    // ---- upgrade and repair ----------------------------------------------------------------

    [Test]
    public async Task AnUpgrade_WithTheSameHash_DownloadsNothing()
    {
        var model = Bytes("model v1");
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, model)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        await Assert.That(await Install(v1)).IsZero().Because(Log(v1));

        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, model)));
        await Assert.That(await Install(v2)).IsZero().Because(Log(v2));
        await Assert.That(v2.Downloads).IsEmpty();
        await Assert.That(Live(Target())).IsEquivalentTo(model, CollectionOrdering.Matching);
        await Assert.That((await Manifest())!.ExternalFiles!.Single().Sha256).IsEqualTo(Sha(model));
    }

    [Test]
    public async Task ARepair_ReHashes_AndDownloadsOnlyOnAMismatch()
    {
        var model = Bytes("model v1");
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, model)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        await Assert.That(await Install(v1)).IsZero().Because(Log(v1));

        var intact = Harness("1.0", Declaration(new Ext(ModelPath, model)));
        await Assert.That(await Install(intact)).IsZero().Because(Log(intact));
        await Assert.That(intact.Downloads).IsEmpty().Because("an intact file is not downloaded again");

        _fs.AddFile(Target(), Bytes("model XX"));   // same size, other bytes
        var damaged = Harness("1.0", Declaration(new Ext(ModelPath, model)));
        damaged.AnswerDownload(Url, DownloadAnswer.Bytes(model));
        await Assert.That(await Install(damaged)).IsZero().Because(Log(damaged));
        await Assert.That(damaged.Downloads).Count().IsEqualTo(1);
        await Assert.That(Live(Target())).IsEquivalentTo(model, CollectionOrdering.Matching);
        await AssertNoSiblings(Target());
    }

    [Test]
    public async Task AnUpgrade_ThatChangesTheHash_SwapsTheFileIn()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2 bigger"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        await Assert.That(await Install(v1)).IsZero();

        byte[]? oldDuringRun = null;
        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), b => b.AddStep("observe", s => s.InStage(InstallStage.Register)
            .Execute((_, _, _) =>
            {
                oldDuringRun = Live(ExternalFilePaths.OldOf(Target()));
                return Task.FromResult(StepResult.Ok);
            }).NoRollbackNeeded("t")));
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        await Assert.That(await Install(v2)).IsZero().Because(Log(v2));

        await Assert.That(oldDuringRun).IsEquivalentTo(old, CollectionOrdering.Matching).Because("the previous file is kept aside until the install is final");
        await Assert.That(Live(Target())).IsEquivalentTo(@new, CollectionOrdering.Matching);
        await AssertNoSiblings(Target());
        await Assert.That((await Manifest())!.ExternalFiles!.Single().Sha256).IsEqualTo(Sha(@new));
    }

    [Test]
    public async Task AFailingFinalizeStep_LeavesTheOldFile_ByteForByte()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        await Assert.That(await Install(v1)).IsZero();

        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), b => b.AddStep("fail", s => s.InStage(InstallStage.Finalize)
            .Execute((_, _, _) => Task.FromResult(StepResult.Fail("boom"))).NoRollbackNeeded("t")));
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        await Assert.That(await Install(v2)).IsEqualTo((int)InstellaExitCode.InstallGeneralFailure);

        await Assert.That(Live(Target())).IsEquivalentTo(old, CollectionOrdering.Matching);
        await AssertNoSiblings(Target());
        await Assert.That(JournalExists()).IsFalse();
        await Assert.That((await Manifest())!.Version).IsEqualTo(new Version(1, 0, 0));
    }

    [Test]
    public async Task AFailingAppUpgradeProgram_LeavesTheOldFile_ByteForByte()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        await Assert.That(await Install(v1)).IsZero();

        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), upgradeProgram: true);
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        v2.WhenProgramRuns(_ => ProgramOutcome.Exit(1));
        await Assert.That(await Install(v2)).IsEqualTo((int)InstellaExitCode.InstallAppUpgradeFailed);

        await Assert.That(Live(Target())).IsEquivalentTo(old, CollectionOrdering.Matching);
        await AssertNoSiblings(Target());
        await Assert.That((await Manifest())!.ExternalFiles!.Single().Sha256).IsEqualTo(Sha(old));
    }

    // ---- crash recovery --------------------------------------------------------------------

    [Test]
    public async Task ACrashAfterTheSwap_BeforeCommit_IsRecoveredToTheOldFile()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        await Assert.That(await Install(v1)).IsZero();

        InMemoryFileSystem? crash = null;
        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), b => b.AddStep("crash", s => s.InStage(InstallStage.Register)
            .Execute((_, _, _) =>
            {
                crash = Image();
                return Task.FromResult(StepResult.Ok);
            }).NoRollbackNeeded("t")));
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        await Assert.That(await Install(v2)).IsZero();
        await Assert.That(crash!.Exists(ExternalFilePaths.OldOf(Target()))).IsTrue().Because("the image is after the swap");

        await RecoverAsync(crash);

        await Assert.That(crash.Snapshot()[Path.GetFullPath(Target())]).IsEquivalentTo(old, CollectionOrdering.Matching);
        await Assert.That(crash.Exists(ExternalFilePaths.OldOf(Target()))).IsFalse();
        await Assert.That(crash.Exists(ExternalFilesJournal.PathOf(InstallPath))).IsFalse();
    }

    [Test]
    public async Task ACrashAfterCommit_BeforeCleanup_KeepsTheNewFile()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        await Assert.That(await Install(v1)).IsZero();

        InMemoryFileSystem? crash = null;
        var v2 = Harness("2.0", Declaration(new Ext(ModelPath, @new)), b => b.AddStep("crash", s => s.InStage(InstallStage.Finalize)
            .Execute((_, _, _) =>
            {
                crash = Image();
                return Task.FromResult(StepResult.Ok);
            }).NoRollbackNeeded("t")));
        v2.AnswerDownload(Url, DownloadAnswer.Bytes(@new));
        await Assert.That(await Install(v2)).IsZero();
        await Assert.That(crash!.Exists(ExternalFilePaths.OldOf(Target()))).IsTrue().Because("the image is before the clean-up");

        await RecoverAsync(crash);

        await Assert.That(crash.Snapshot()[Path.GetFullPath(Target())]).IsEquivalentTo(@new, CollectionOrdering.Matching);
        await Assert.That(crash.Exists(ExternalFilePaths.OldOf(Target()))).IsFalse();
        await Assert.That(crash.Exists(ExternalFilesJournal.PathOf(InstallPath))).IsFalse();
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
        await Assert.That(await Install(h)).IsZero();

        await RecoverAsync(crash!);

        await Assert.That(crash!.Exists(Target())).IsFalse();
        await Assert.That(crash.DirectoryExists(Path.Combine(Known(KnownFolder.LocalAppData), "ExampleCorp"))).IsFalse().Because("the folders it created go");
    }

    [Test]
    public async Task TheNextInstallerRun_RecoversALeftJournal()
    {
        var (old, @new) = (Bytes("model v1"), Bytes("model v2"));
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        await Assert.That(await Install(v1)).IsZero();

        // A crashed v2 run: the new file swapped in, the journal written, the manifest still v1.
        _fs.AddFile(ExternalFilePaths.OldOf(Target()), old);
        _fs.AddFile(Target(), @new);
        await ExternalFilesJournal.WriteAsync(_fs, ExternalFilesJournal.Create(InstallPath, new Version(2, 0),
            [new ExternalSwap("llm.gguf", Target(), HadOld: true, [])], []), CancellationToken.None);

        // Another repair of v1 runs recovery first.
        var repair = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        await Assert.That(await Install(repair)).IsZero().Because(Log(repair));
        await Assert.That(Live(Target())).IsEquivalentTo(old, CollectionOrdering.Matching);
        await AssertNoSiblings(Target());
        await Assert.That(repair.Downloads).IsEmpty();
    }

    [Test]
    public async Task RecoverMode_RecoversALeftJournal()
    {
        var old = Bytes("model v1");
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(old));
        await Assert.That(await Install(v1)).IsZero();
        _fs.AddFile(ExternalFilePaths.OldOf(Target()), old);
        _fs.AddFile(Target(), Bytes("model v2"));
        await ExternalFilesJournal.WriteAsync(_fs, ExternalFilesJournal.Create(InstallPath, new Version(2, 0),
            [new ExternalSwap("llm.gguf", Target(), HadOld: true, [])], []), CancellationToken.None);

        var h = Harness("1.0", Declaration(new Ext(ModelPath, old)));
        await h.RunFullWithArgsAsync(["--recover", "--path", InstallPath, "--silent"]);
        await Assert.That(Live(Target())).IsEquivalentTo(old, CollectionOrdering.Matching).Because(Log(h));
        await Assert.That(JournalExists()).IsFalse();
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
        await Assert.That(await Install(v1)).IsZero().Because(Log(v1));
        _fs.AddFile(Target("ExampleCorp/keep.txt"), Bytes("not ours"));

        var v2 = Harness("2.0", Declaration());
        await Assert.That(await Install(v2)).IsZero().Because(Log(v2));

        await Assert.That(_fs.Exists(Target("ExampleCorp/models/deep/a.bin"))).IsFalse();
        await Assert.That(_fs.DirectoryExists(Path.Combine(Known(KnownFolder.LocalAppData), "ExampleCorp", "models"))).IsFalse().Because("empty parents go");
        await Assert.That(_fs.Exists(Target("ExampleCorp/keep.txt"))).IsTrue().Because("a folder with other files stays");
        await Assert.That(Live(Target("Shared/b.bin"))).IsEquivalentTo(b, CollectionOrdering.Matching).Because("a shared file is kept");
        await Assert.That(_fs.DirectoryExists(Known(KnownFolder.LocalAppData))).IsTrue().Because("never the known folder");
        await Assert.That((await Manifest())!.ExternalFiles).IsNull();
    }

    [Test]
    public async Task AFailedUpgrade_DeletesNoDroppedEntry()
    {
        var a = Bytes("model a");
        var v1 = Harness("1.0", Declaration(new Ext(ModelPath, a)));
        v1.AnswerDownload(Url, DownloadAnswer.Bytes(a));
        await Assert.That(await Install(v1)).IsZero();

        var v2 = Harness("2.0", declaration: null, b => b.AddStep("fail", s => s.InStage(InstallStage.Finalize)
            .Execute((_, _, _) => Task.FromResult(StepResult.Fail("boom"))).NoRollbackNeeded("t")));
        await Assert.That(await Install(v2)).IsNotZero();
        await Assert.That(Live(Target())).IsEquivalentTo(a, CollectionOrdering.Matching);
        await Assert.That((await Manifest())!.ExternalFiles).Count().IsEqualTo(1);
    }

    // ---- preview and wizard ----------------------------------------------------------------

    [Test]
    public async Task TheStep_RunsRightAfterExtractPayload_AndPreviewListsIt()
    {
        var names = OfflineInstallRunner.BuildDefaultSteps().Select(s => s.Name).ToList();
        await Assert.That(names.IndexOf(ExternalFilesStep.StepName)).IsEqualTo(names.IndexOf("extract-payload") + 1);

        var config = ((InstellaInstallerImpl)InstellaInstaller.Create().WithApp("A", "com.a", new Version(1, 0))
            .WithExecutableName("A.exe").Build()).ConfigForTests;
        var preview = global::Instella.Installer.Runtime.Runners.PreviewStepLists.Build(config, InstallerMode.FirstInstall).Select(s => s.Name);
        await Assert.That(preview).Contains(ExternalFilesStep.StepName);
    }

    [Test]
    public async Task TheWizard_ShowsDownloadingTheFile_WithByteProgress()
    {
        var entry = new ExternalFileEntry
        {
            Name = "Example LLM", Url = new Uri(Url), Sha256 = new string('0', 64), Size = 4L * 1024 * 1024 * 1024,
            Folder = "LocalAppData", Path = ModelPath,
        };
        var status = ExternalFilesStep.Status(entry, 1024L * 1024 * 1024);
        await Assert.That(status).IsEqualTo("Downloading Example LLM… (1.0 GB of 4.0 GB)");
        var shown = global::Instella.Installer.Runtime.Runners.InteractiveInstallRunner.HostProgressSink.Format(
            new OverallProgress(0.3, InstallStage.Extract, ExternalFilesStep.StepName, status),
            StepDisplayNames.Map(OfflineInstallRunner.BuildDefaultSteps()));
        await Assert.That(shown).IsEqualTo(status);
        await Assert.That(StepDisplayNames.Map(OfflineInstallRunner.BuildDefaultSteps())[ExternalFilesStep.StepName]).IsEqualTo("Downloading files");
    }
}
