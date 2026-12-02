using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Installation.ExternalFiles;
using Instella.Installer.Testing;
using NUnit.Framework;

namespace Instella.Installer.Runtime.Tests.ExternalFiles;

/// <summary>
/// <see cref="ExternalFilesRecovery"/> on hand-made journals: each state a crash can leave, committed or
/// not, and a journal it cannot read.
/// </summary>
[TestFixture]
public class ExternalFilesRecoveryTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\Apps\App" : "/apps/app";
    private static readonly string Final = OperatingSystem.IsWindows() ? @"C:\Users\u\AppData\Local\Corp\m\llm.gguf" : "/home/u/.local/Corp/m/llm.gguf";
    private static readonly string Known = OperatingSystem.IsWindows() ? @"C:\Users\u\AppData\Local" : "/home/u/.local";
    private InMemoryFileSystem _fs = null!;
    private RecordingSink _sink = null!;

    [SetUp]
    public void SetUp()
    {
        _fs = new InMemoryFileSystem();
        _sink = new RecordingSink();
    }

    private static byte[] B(string s) => Encoding.UTF8.GetBytes(s);
    private string? Text(string path) => _fs.Exists(path) ? Encoding.UTF8.GetString(_fs.Snapshot()[Path.GetFullPath(path)]) : null;

    private async Task<DateTime> Journal(bool hadOld, params ExternalDrop[] drops)
    {
        var journal = ExternalFilesJournal.Create(Root, new Version(2, 0), [new ExternalSwap("llm", Final, hadOld, [])], drops);
        await ExternalFilesJournal.WriteAsync(_fs, journal, CancellationToken.None);
        return journal.CreatedAt;
    }

    private Task Manifest(string version, DateTime installedAt) =>
        new InstallManifestWriter(_fs).WriteAsync(Root, new InstalledManifest
        {
            AppName = "App", AppId = "com.app", Version = Version.Parse(version), InstallDirectory = Root,
            ExecutableName = "App.exe", InstalledAt = installedAt, Files = [],
        }, CancellationToken.None);

    private Task<bool> Recover() => ExternalFilesRecovery.RecoverAsync(_fs, Root, new RecordingLogger(_sink), CancellationToken.None);

    [Test]
    public async Task NoJournal_DoesNothing()
    {
        Assert.That(await Recover(), Is.False);
    }

    [Test]
    public async Task Uncommitted_AfterTheSwap_PutsTheOldFileBack()
    {
        var created = await Journal(hadOld: true);
        await Manifest("1.0", created.AddMinutes(-5));
        _fs.AddFile(Final, B("new"));
        _fs.AddFile(ExternalFilePaths.OldOf(Final), B("old"));

        Assert.That(await Recover(), Is.True);

        Assert.That(Text(Final), Is.EqualTo("old"));
        Assert.That(_fs.Exists(ExternalFilePaths.OldOf(Final)), Is.False);
        Assert.That(_fs.Exists(ExternalFilesJournal.PathOf(Root)), Is.False);
    }

    [Test]
    public async Task Uncommitted_BetweenTheTwoRenames_PutsTheOldFileBack()
    {
        var created = await Journal(hadOld: true);
        await Manifest("1.0", created.AddMinutes(-5));
        _fs.AddFile(ExternalFilePaths.OldOf(Final), B("old"));
        _fs.AddFile(ExternalFilePaths.PartialOf(Final), B("new"));

        await Recover();

        Assert.That(Text(Final), Is.EqualTo("old"));
        Assert.That(_fs.Exists(ExternalFilePaths.PartialOf(Final)), Is.False);
    }

    [Test]
    public async Task Uncommitted_DuringTheDownload_LeavesTheFileAndDeletesThePartial()
    {
        var created = await Journal(hadOld: true);
        await Manifest("1.0", created.AddMinutes(-5));
        _fs.AddFile(Final, B("old"));
        _fs.AddFile(ExternalFilePaths.PartialOf(Final), B("ne"));

        await Recover();

        Assert.That(Text(Final), Is.EqualTo("old"));
        Assert.That(_fs.Exists(ExternalFilePaths.PartialOf(Final)), Is.False);
    }

    [Test]
    public async Task Uncommitted_WithNoPreviousFile_DeletesTheNewOne()
    {
        await Journal(hadOld: false);
        _fs.AddFile(Final, B("new"));

        await Recover();

        Assert.That(_fs.Exists(Final), Is.False, "no installed manifest: never committed");
    }

    [Test]
    public async Task ARepairOfTheSameVersion_IsCommittedOnlyByAManifestWrittenAfterTheJournal()
    {
        var created = await Journal(hadOld: true);
        await Manifest("2.0", created.AddSeconds(-1));
        _fs.AddFile(Final, B("new"));
        _fs.AddFile(ExternalFilePaths.OldOf(Final), B("old"));

        await Recover();

        Assert.That(Text(Final), Is.EqualTo("old"), "the manifest predates the run: not committed");
    }

    [Test]
    public async Task Committed_KeepsTheNewFile_DeletesTheOldOne_AndTheDroppedFiles()
    {
        var dropped = Path.Combine(Known, "Corp", "gone", "x.bin");
        var created = await Journal(hadOld: true, new ExternalDrop(dropped, Known));
        await Manifest("2.0", created.AddSeconds(1));
        _fs.AddFile(Final, B("new"));
        _fs.AddFile(ExternalFilePaths.OldOf(Final), B("old"));
        _fs.AddFile(dropped, B("x"));

        Assert.That(await Recover(), Is.True);

        Assert.That(Text(Final), Is.EqualTo("new"));
        Assert.That(_fs.Exists(ExternalFilePaths.OldOf(Final)), Is.False);
        Assert.That(_fs.Exists(dropped), Is.False);
        Assert.That(_fs.DirectoryExists(Path.Combine(Known, "Corp", "gone")), Is.False);
        Assert.That(_fs.DirectoryExists(Known), Is.True);
    }

    [Test]
    public async Task AnUnreadableJournal_IsLeftInPlace_WithAWarning()
    {
        _fs.AddFile(ExternalFilesJournal.PathOf(Root), B("not json"));

        Assert.That(await Recover(), Is.False);

        Assert.That(_fs.Exists(ExternalFilesJournal.PathOf(Root)), Is.True);
        Assert.That(_sink.Entries, Has.Some.Matches<Instella.Core.Logging.InstellaLogEntry>(e => e.Message.Contains("could not recover external files")));
    }

    [Test]
    public async Task ServiceRecovery_RunsIt()
    {
        await Journal(hadOld: false);
        _fs.AddFile(Final, B("new"));

        await Runtime.Core.Services.ServiceRecovery.RecoverAsync(_fs, Root, declared: null, manager: null,
            new RecordingLogger(_sink), CancellationToken.None);

        Assert.That(_fs.Exists(Final), Is.False);
    }
}
