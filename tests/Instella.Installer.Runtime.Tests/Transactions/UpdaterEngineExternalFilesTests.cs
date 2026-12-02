using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Diff;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Core.Services;
using Instella.Installer.Runtime.Core.Update;
using Instella.Installer.Runtime.Installation.ExternalFiles;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Runtime.Tests.Migrations;
using Instella.Installer.Testing;
using NUnit.Framework;

namespace Instella.Installer.Runtime.Tests.Transactions;

/// <summary>
/// External files (<c>instella-external.json</c>) in an in-app update: the declaration comes from the
/// verified release, files are downloaded before the app closes and swapped in before commit, every
/// rollback puts the previous file back, a crash is finished or reversed by recovery, dropped files go
/// after completion, and the skip rules for update and repair. No test touches the network.
/// </summary>
public partial class UpdaterEngineTests
{
    private const string ExtUrl = "https://downloads.example.test/llm.gguf";
    private const string ModelPath = "ExampleCorp/models/llm.gguf";

    private string Profile => _root + "-profile";

    private KnownFolderResolver Folders => new((folder, _) => folder switch
    {
        KnownFolder.LocalAppData => Path.Combine(Profile, "Local"),
        KnownFolder.RoamingAppData => Path.Combine(Profile, "Roaming"),
        KnownFolder.ProgramData => Path.Combine(Profile, "ProgramData"),
        _ => null,
    });

    private string Model(string path = ModelPath) => Path.Combine(Profile, "Local", path.Replace('/', Path.DirectorySeparatorChar));

    private sealed record Ext(byte[] Bytes, string Path = ModelPath, string Url = ExtUrl, bool Shared = false, string Name = "Example LLM",
        long? Size = null, string? Sha = null);

    private static string Declaration(params Ext[] files) => Declaration(1, files);

    private static string Declaration(int contract, params Ext[] files) => JsonSerializer.Serialize(new
    {
        contractVersion = contract,
        files = files.Select(f => new Dictionary<string, object?>
        {
            ["name"] = f.Name,
            ["url"] = f.Url,
            ["sha256"] = f.Sha ?? Sha(f.Bytes),
            ["size"] = f.Size ?? f.Bytes.Length,
            ["folder"] = "LocalAppData",
            ["path"] = f.Path,
            ["shared"] = f.Shared,
        }).ToArray(),
    });

    private static ManifestExternalFile Record(Ext e) => new(e.Name, "LocalAppData", e.Path, Sha(e.Bytes), e.Bytes.Length, e.Shared);

    /// <summary>Installs v1 with <paramref name="files"/>, the external files on disk and recorded in the manifest.</summary>
    private async Task InstallWithExternal(Dictionary<string, byte[]> files, params Ext[] external)
    {
        Install(files);
        foreach (var e in external)
            _fs.AddFile(Model(e.Path), e.Bytes);
        var manifest = await ReadManifest();
        await new InstallManifestWriter(_fs).WriteAsync(_root,
            manifest with { ExternalFiles = external.Length == 0 ? null : external.Select(Record).ToList() }, CancellationToken.None);
    }

    private static Dictionary<string, byte[]> V2With(string? declaration, Dictionary<string, byte[]>? extra = null)
    {
        var files = new Dictionary<string, byte[]> { ["App.exe"] = B("app-v2") };
        if (declaration is not null) files[ExternalFilesDeclarations.FileName] = B(declaration);
        foreach (var (k, v) in extra ?? []) files[k] = v;
        return files;
    }

    private UpdaterEngine ExtEngine(FakeDownloader server, FakeExternal external, IFileSystem? fs = null, bool repair = false,
        IProgramRunner? programs = null, Core.Processes.ILockingProcessFinder? finder = null) =>
        new(Args(V1, repair ? V1 : V2, usePatch: false, repair), server, new FakePlatformServices(), fs ?? _fs, BsDiffEngine.Instance, NoDelays)
        {
            KnownFolders = Folders,
            ExternalDownloader = external,
            ExternalStallTimeout = TimeSpan.FromMilliseconds(200),
            Programs = programs ?? new FakePrograms(),
            ProcessFinder = finder,
        };

    private byte[]? Live(string path) => _fs.Exists(path) ? _fs.Snapshot()[Path.GetFullPath(path)] : null;

    private void AssertNoSiblings(string final)
    {
        Assert.That(_fs.Exists(ExternalFilePaths.PartialOf(final)), Is.False, "no partial file remains");
        Assert.That(_fs.Exists(ExternalFilePaths.OldOf(final)), Is.False, "no previous copy remains");
        Assert.That(_fs.Exists(ExternalFilesJournal.PathOf(_root)), Is.False, "the journal is gone");
    }

    // ---- the update ----------------------------------------------------------------------

    [Test]
    public async Task External_ChangedFile_IsReplaced_AndRecorded()
    {
        var x = new Ext(B("model X"));
        var y = new Ext(B("model Y, longer"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1"), [ExternalFilesDeclarations.FileName] = B(Declaration(x)) }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y))));
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(y.Bytes) };
        var log = new List<string>();
        var progress = new List<UpdaterProgress>();
        var engine = ExtEngine(server, external);
        engine.LogMessage += (_, m) => log.Add(m);
        engine.ProgressChanged += (_, p) => progress.Add(p);

        var result = await engine.RunAsync(CancellationToken.None);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(Live(Model()), Is.EqualTo(y.Bytes));
        AssertNoSiblings(Model());
        var manifest = await ReadManifest();
        Assert.That(manifest.ExternalFiles, Is.EqualTo(new[] { Record(y) }));
        Assert.That(external.Requests, Is.EqualTo(new[] { ExtUrl }));
        Assert.That(server.Downloaded.Count(p => p == ExternalFilesDeclarations.FileName), Is.EqualTo(1),
            "the declaration is fetched once and staged from memory");
        Assert.That(progress.Any(p => p.State == UpdaterState.Downloading
            && p.StatusText!.StartsWith("Downloading Example LLM…", StringComparison.Ordinal)), Is.True);
        Assert.That(log, Has.Some.Contains("'Example LLM' (LocalAppData/ExampleCorp/models/llm.gguf): downloaded (15 bytes)"));
    }

    [Test]
    public async Task External_DeclarationNotMatchingTheRelease_FailsBeforeAnyDownload()
    {
        var x = new Ext(B("model X"));
        var y = new Ext(B("model Y"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y))))
        {
            Override = { [ExternalFilesDeclarations.FileName] = B(Declaration(new Ext(B("evil")))) },
        };
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(y.Bytes) };

        var result = await ExtEngine(server, external).RunAsync(CancellationToken.None);

        Assert.That(result.ExitCode, Is.EqualTo(InstellaExitCode.UpdateGeneralFailure));
        Assert.That(external.Requests, Is.Empty);
        Assert.That(Live(Model()), Is.EqualTo(x.Bytes));
        Assert.That(Text("App.exe"), Is.EqualTo("app-v1"));
    }

    [Test]
    public async Task External_TheLiveDeclarationIsNeverUsed()
    {
        // The installed folder's copy declares another URL; only the release's counts.
        var y = new Ext(B("model Y"));
        Install(new() { ["App.exe"] = B("app-v1"), [ExternalFilesDeclarations.FileName] = B(Declaration(new Ext(B("zz"), Url: "https://elsewhere.test/m"))) });
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y))));
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(y.Bytes) };

        var result = await ExtEngine(server, external).RunAsync(CancellationToken.None);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(external.Requests, Is.EqualTo(new[] { ExtUrl }));
        Assert.That(Live(Model()), Is.EqualTo(y.Bytes));
    }

    [Test]
    public async Task External_UnsignedInstall_TakesTheDeclarationFromTheFullBuild()
    {
        var y = new Ext(B("model Y"));
        Install(new() { ["App.exe"] = B("app-v1") }, trusted: false, allowUnsigned: true);
        var server = new FakeDownloader(null) { FullBuild = Zip(V2With(Declaration(y))) };
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(y.Bytes) };

        var result = await ExtEngine(server, external).RunAsync(CancellationToken.None);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(Live(Model()), Is.EqualTo(y.Bytes));
        Assert.That((await ReadManifest()).ExternalFiles, Is.EqualTo(new[] { Record(y) }));
    }

    [Test]
    public async Task External_DownloadedBeforeTheAppCloses_SwappedAfter_BeforeCommit()
    {
        var x = new Ext(B("model X"));
        var y = new Ext(B("model Y"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y))));
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(y.Bytes) };
        var finder = new SpyFinder(() => (external.Requests.Count, Live(Model())));
        var engine = ExtEngine(server, external, finder: finder);
        (byte[]? Model, Version Version)? atCommit = null;
        engine.StateChanged += (_, s) =>
        {
            if (s == UpdaterState.Finalizing)
                atCommit = (Live(Model()), ReadManifest().GetAwaiter().GetResult().Version);
        };

        var result = await engine.RunAsync(CancellationToken.None);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(finder.Seen, Is.Not.Empty, "the app was closed");
        Assert.That(finder.Seen[0].Requests, Is.EqualTo(1), "downloaded before the app is closed");
        Assert.That(finder.Seen[0].Model, Is.EqualTo(x.Bytes), "not swapped while the app may run");
        Assert.That(atCommit?.Model, Is.EqualTo(y.Bytes), "swapped before the commit");
        Assert.That(atCommit?.Version, Is.EqualTo(V1));
    }

    [Test]
    public async Task External_NewerContract_Fails20_NothingDownloadedOrChanged()
    {
        var x = new Ext(B("model X"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(2, new Ext(B("model Y")))))) ;
        var external = new FakeExternal();

        var result = await ExtEngine(server, external).RunAsync(CancellationToken.None);

        Assert.That(result.ExitCode, Is.EqualTo(InstellaExitCode.UpdateGeneralFailure));
        Assert.That(result.Error, Does.Contain("Install the latest installer of the app"));
        Assert.That(external.Requests, Is.Empty);
        Assert.That(Text("App.exe"), Is.EqualTo("app-v1"));
        Assert.That(Live(Model()), Is.EqualTo(x.Bytes));
        Assert.That((await ReadManifest()).Version, Is.EqualTo(V1));
    }

    private static IEnumerable<TestCaseData> TransferFailures()
    {
        yield return new TestCaseData((Func<Stream>)(() => throw new HttpRequestException("connection refused")), InstellaExitCode.UpdateServerUnreachable)
            .SetName("External_ConnectionRefused_Exit21");
        yield return new TestCaseData((Func<Stream>)(() => throw new ExternalDownloadException("the server answered 503 Service Unavailable")),
            InstellaExitCode.UpdateServerUnreachable).SetName("External_ServerError_Exit21");
        yield return new TestCaseData((Func<Stream>)(() => new BrokenStream(B("mod"))), InstellaExitCode.UpdateServerUnreachable)
            .SetName("External_ConnectionLostMidway_Exit21");
        yield return new TestCaseData((Func<Stream>)(() => new MemoryStream(B("model Y and more"))), InstellaExitCode.UpdateGeneralFailure)
            .SetName("External_SizeMismatch_Exit20");
        yield return new TestCaseData((Func<Stream>)(() => new MemoryStream(B("model Z"))), InstellaExitCode.UpdateGeneralFailure)
            .SetName("External_HashMismatch_Exit20");
    }

    [TestCaseSource(nameof(TransferFailures))]
    public async Task External_DownloadFailure_LeavesEverythingAsItWas(Func<Stream> answer, InstellaExitCode expected)
    {
        var x = new Ext(B("model X"));
        var y = new Ext(B("model Y"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y))));
        var external = new FakeExternal { [ExtUrl] = answer };
        var log = new List<string>();
        var engine = ExtEngine(server, external);
        engine.LogMessage += (_, m) => log.Add(m);

        var result = await engine.RunAsync(CancellationToken.None);

        Assert.That(result.ExitCode, Is.EqualTo(expected), result.Error);
        Assert.That(Text("App.exe"), Is.EqualTo("app-v1"));
        Assert.That((await ReadManifest()).Version, Is.EqualTo(V1));
        Assert.That((await ReadManifest()).ExternalFiles, Is.EqualTo(new[] { Record(x) }));
        Assert.That(Live(Model()), Is.EqualTo(x.Bytes));
        AssertNoSiblings(Model());
        Assert.That(log, Has.Some.Contains("(LocalAppData/ExampleCorp/models/llm.gguf): failed:"));
    }

    [Test]
    public async Task External_NewFile_DownloadFailure_RemovesTheFoldersItCreated()
    {
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") });
        var server = new FakeDownloader(Release(V2, V2With(Declaration(new Ext(B("model Y"))))));
        var external = new FakeExternal { [ExtUrl] = () => throw new HttpRequestException("down") };

        var result = await ExtEngine(server, external).RunAsync(CancellationToken.None);

        Assert.That(result.ExitCode, Is.EqualTo(InstellaExitCode.UpdateServerUnreachable));
        Assert.That(_fs.DirectoryExists(Path.Combine(Profile, "Local", "ExampleCorp")), Is.False);
        AssertNoSiblings(Model());
    }

    [Test]
    public async Task External_CommitFailure_PutsTheOldFileBack_Exit22()
    {
        var x = new Ext(B("model X"));
        var y = new Ext(B("model Y"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1"), ["b.dll"] = B("b1") }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y), new() { ["b.dll"] = B("b2") })));
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(y.Bytes) };

        var result = await ExtEngine(server, external, fs: new FailMoveIntoFileSystem(_fs, Path.Combine(_root, "b.dll")))
            .RunAsync(CancellationToken.None);

        Assert.That(result.ExitCode, Is.EqualTo(InstellaExitCode.UpdateRolledBack), result.Error);
        Assert.That(Live(Model()), Is.EqualTo(x.Bytes));
        AssertNoSiblings(Model());
        Assert.That((await ReadManifest()).ExternalFiles, Is.EqualTo(new[] { Record(x) }));
    }

    [Test]
    public async Task External_UpgradeProgramFailure_PutsTheOldFileBack_Exit25()
    {
        var x = new Ext(B("model X"));
        var y = new Ext(B("model Y"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1"), ["App.Upgrade.exe"] = B("upgrade-v1") }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y), new()
        {
            ["App.Upgrade.exe"] = B("upgrade-v2"),
            ["instella-upgrade.json"] = B(UpgradeDeclaration),
        })));
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(y.Bytes) };
        byte[]? seenByProgram = null;
        var programs = new FakePrograms { Behaviour = (_, _) => { seenByProgram = Live(Model()); return 1; } };

        var result = await ExtEngine(server, external, programs: programs).RunAsync(CancellationToken.None);

        Assert.That(result.ExitCode, Is.EqualTo(InstellaExitCode.UpdateAppUpgradeFailed), result.Error);
        Assert.That(seenByProgram, Is.EqualTo(y.Bytes), "the upgrade program runs with the new model in place");
        Assert.That(Live(Model()), Is.EqualTo(x.Bytes));
        AssertNoSiblings(Model());
    }

    [Test]
    public async Task External_Cancelled_WhileDownloading_DeletesThePartialFile()
    {
        var x = new Ext(B("model X"));
        var y = new Ext(B("model Y"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y))));
        var external = new FakeExternal();
        var engine = ExtEngine(server, external);
        external[ExtUrl] = () => new CancellingStream(y.Bytes, engine.Cancel);

        var result = await engine.RunAsync(CancellationToken.None);

        Assert.That(result.WasCancelled, Is.True, result.Error);
        Assert.That(Live(Model()), Is.EqualTo(x.Bytes));
        AssertNoSiblings(Model());
    }

    // ---- crash between the swap and completion -------------------------------------------

    [TestCase(false)]
    [TestCase(true)]
    public async Task External_CrashAfterTheSwap_IsRecovered(bool committed)
    {
        // Before the commit (Finalizing) or after CompleteAsync, before the clean-up (Completed).
        var crashAt = committed ? UpdaterState.Completed : UpdaterState.Finalizing;
        var x = new Ext(B("model X"));
        var y = new Ext(B("model Y"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, x);
        var server = new FakeDownloader(Release(V2, V2With(Declaration(y))));
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(y.Bytes) };
        var engine = ExtEngine(server, external);
        InMemoryFileSystem? image = null;
        engine.StateChanged += (_, s) =>
        {
            if (s != crashAt) return;
            image = new InMemoryFileSystem();
            foreach (var (path, bytes) in _fs.Snapshot()) image.AddFile(path, bytes);
        };
        Assert.That((await engine.RunAsync(CancellationToken.None)).Success, Is.True);
        Assert.That(image, Is.Not.Null);
        Assert.That(image!.Exists(ExternalFilesJournal.PathOf(_root)), Is.True, "the crash left the journal");

        await ServiceRecovery.RecoverAsync(image, _root, declared: null, manager: null,
            new RecordingLogger(new RecordingSink()), CancellationToken.None);

        var model = image.Snapshot()[Path.GetFullPath(Model())];
        Assert.That(model, Is.EqualTo(committed ? y.Bytes : x.Bytes));
        Assert.That(image.Exists(ExternalFilePaths.OldOf(Model())), Is.False);
        Assert.That(image.Exists(ExternalFilesJournal.PathOf(_root)), Is.False);
    }

    // ---- dropped entries -----------------------------------------------------------------

    [Test]
    public async Task External_DroppedEntries_UnsharedDeleted_SharedKept_RecordCleared()
    {
        var gone = new Ext(B("gone"), Path: "ExampleCorp/old/gone.bin");
        var shared = new Ext(B("shared"), Path: "Shared/lib/shared.bin", Shared: true);
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, gone, shared);
        var server = new FakeDownloader(Release(V2, V2With(declaration: null)));
        var external = new FakeExternal();

        var result = await ExtEngine(server, external).RunAsync(CancellationToken.None);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(_fs.Exists(Model(gone.Path)), Is.False);
        Assert.That(_fs.DirectoryExists(Path.Combine(Profile, "Local", "ExampleCorp")), Is.False, "its empty folders go too");
        Assert.That(Live(Model(shared.Path)), Is.EqualTo(shared.Bytes));
        Assert.That((await ReadManifest()).ExternalFiles, Is.Null);
        Assert.That(external.Requests, Is.Empty);
    }

    [Test]
    public async Task External_DroppedEntry_ThatCannotBeDeleted_IsAWarning()
    {
        var gone = new Ext(B("gone"), Path: "ExampleCorp/old/gone.bin");
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, gone);
        var server = new FakeDownloader(Release(V2, V2With(declaration: null)));
        var log = new List<string>();
        var engine = ExtEngine(server, new FakeExternal(), fs: new FailDeleteFileSystem(_fs, Model(gone.Path)));
        engine.LogMessage += (_, m) => log.Add(m);

        var result = await engine.RunAsync(CancellationToken.None);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(Live(Model(gone.Path)), Is.EqualTo(gone.Bytes));
        Assert.That((await ReadManifest()).ExternalFiles, Is.Null, "it leaves the record either way");
        Assert.That(log, Has.Some.StartsWith("Warning: could not delete external file"));
    }

    // ---- skip rules ----------------------------------------------------------------------

    [Test]
    public async Task External_Update_TrustsRecordAndSize_DownloadsNothing()
    {
        var x = new Ext(B("model X"));
        await InstallWithExternal(new() { ["App.exe"] = B("app-v1") }, x);
        _fs.AddFile(Model(), B("model ?"));   // same size, different bytes: not hashed on an update
        var server = new FakeDownloader(Release(V2, V2With(Declaration(x))));
        var external = new FakeExternal();
        var log = new List<string>();
        var engine = ExtEngine(server, external);
        engine.LogMessage += (_, m) => log.Add(m);

        var result = await engine.RunAsync(CancellationToken.None);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(external.Requests, Is.Empty);
        Assert.That(log, Has.Some.Contains("(LocalAppData/ExampleCorp/models/llm.gguf): skipped"));
        Assert.That((await ReadManifest()).ExternalFiles, Is.EqualTo(new[] { Record(x) }));
    }

    [TestCase("intact", 0)]
    [TestCase("corrupt", 1)]
    [TestCase("deleted", 1)]
    public async Task External_Repair_RehashesAndDownloadsOnlyOnMismatch(string state, int downloads)
    {
        var x = new Ext(B("model X"));
        var files = new Dictionary<string, byte[]> { ["App.exe"] = B("app-v1"), [ExternalFilesDeclarations.FileName] = B(Declaration(x)) };
        await InstallWithExternal(files, x);
        if (state == "corrupt") _fs.AddFile(Model(), B("model ?"));
        if (state == "deleted") await _fs.DeleteFileAsync(Model(), CancellationToken.None);
        var server = new FakeDownloader(Release(V1, files));
        var external = new FakeExternal { [ExtUrl] = () => new MemoryStream(x.Bytes) };

        var result = await ExtEngine(server, external, repair: true).RunAsync(CancellationToken.None);

        Assert.That(result.Success, Is.True, result.Error);
        Assert.That(external.Requests, Has.Count.EqualTo(downloads));
        Assert.That(Live(Model()), Is.EqualTo(x.Bytes));
        AssertNoSiblings(Model());
    }

    // ---- fakes ---------------------------------------------------------------------------

    /// <summary>The external-file download seam, answered from memory.</summary>
    private sealed class FakeExternal : IExternalFileDownloader
    {
        private readonly Dictionary<string, Func<Stream>> _answers = new(StringComparer.Ordinal);

        public List<string> Requests { get; } = [];

        public Func<Stream> this[string url] { set => _answers[url] = value; }

        public Task<Stream> OpenAsync(Uri url, CancellationToken ct)
        {
            Requests.Add(url.ToString());
            if (!_answers.TryGetValue(url.ToString(), out var answer))
                throw new ExternalDownloadException($"no answer for {url}");
            return Task.FromResult(answer());
        }
    }

    /// <summary>Gives some bytes, then fails as a dropped connection does.</summary>
    private sealed class BrokenStream(byte[] first) : MemoryStream(first)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length ? base.ReadAsync(buffer, cancellationToken) : throw new IOException("connection reset");
    }

    /// <summary>Gives some bytes, then cancels the update (the user pressed Cancel) and waits for the cancellation.</summary>
    private sealed class CancellingStream(byte[] bytes, Action cancel) : MemoryStream(bytes)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0) return await base.ReadAsync(buffer[..1], cancellationToken);
            cancel();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    /// <summary>Records what was true when the updater looked for programs to close.</summary>
    private sealed class SpyFinder(Func<(int Requests, byte[]? Model)> probe) : Core.Processes.ILockingProcessFinder
    {
        public List<(int Requests, byte[]? Model)> Seen { get; } = [];

        public IReadOnlyList<Core.Processes.LockingProcess> Find(IReadOnlyList<string> files)
        {
            Seen.Add(probe());
            return [];
        }
    }

    /// <summary>Fails every delete of <paramref name="path"/>.</summary>
    private sealed class FailDeleteFileSystem(InMemoryFileSystem inner, string path) : IFileSystem
    {
        public Task<FileSystemResult> DeleteFileAsync(string p, CancellationToken ct) =>
            string.Equals(Path.GetFullPath(p), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)
                ? Task.FromResult(FileSystemResult.Fail(new FileSystemError(FileSystemErrorType.Unknown, "in use")))
                : inner.DeleteFileAsync(p, ct);

        public Task<FileSystemResult> MoveFileAsync(string source, string dest, bool overwrite, CancellationToken ct) => inner.MoveFileAsync(source, dest, overwrite, ct);
        public Task<FileSystemResult> CopyFileAsync(string source, string dest, bool overwrite, CancellationToken ct) => inner.CopyFileAsync(source, dest, overwrite, ct);
        public Task<FileSystemResult> CreateDirectoryAsync(string p, CancellationToken ct) => inner.CreateDirectoryAsync(p, ct);
        public Task<FileSystemResult> DeleteDirectoryAsync(string p, bool recursive, CancellationToken ct) => inner.DeleteDirectoryAsync(p, recursive, ct);
        public Task<FileSystemResult<byte[]>> ReadAllBytesAsync(string p, CancellationToken ct) => inner.ReadAllBytesAsync(p, ct);
        public Task<FileSystemResult> WriteAllBytesAsync(string p, byte[] data, CancellationToken ct) => inner.WriteAllBytesAsync(p, data, ct);
        public Task<FileSystemResult<Stream>> OpenReadAsync(string p, CancellationToken ct) => inner.OpenReadAsync(p, ct);
        public Task<FileSystemResult<Stream>> OpenWriteAsync(string p, CancellationToken ct) => inner.OpenWriteAsync(p, ct);
        public bool Exists(string p) => inner.Exists(p);
        public bool DirectoryExists(string p) => inner.DirectoryExists(p);
        public Task<string> ComputeSha256Async(string p, CancellationToken ct) => inner.ComputeSha256Async(p, ct);
        public IEnumerable<string> EnumerateFiles(string p, string searchPattern = "*", bool recursive = false) => inner.EnumerateFiles(p, searchPattern, recursive);
        public long GetFileSize(string p) => inner.GetFileSize(p);
    }
}
