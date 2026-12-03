using Instella.Core.FileSystem;
using Instella.Core.Platform;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Testing.Tests;

/// <summary>The fakes report denied access the way the real file system and registry do.</summary>
public class AccessDeniedFakesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "instella-denied-fakes");
    private static readonly string Locked = Path.Combine(Root, "Locked");
    private static readonly string File1 = Path.Combine(Locked, "a.txt");
    private static readonly string Nested = Path.Combine(Locked, "sub", "b.txt");
    private static readonly string Outside = Path.Combine(Root, "Open", "c.txt");

    private static InMemoryFileSystem Seeded()
    {
        var fs = new InMemoryFileSystem();
        fs.AddFile(File1, [1]);
        fs.AddFile(Nested, [2]);
        fs.AddFile(Outside, [3]);
        return fs;
    }

    private static async Task AssertDenied(FileSystemResult result)
    {
        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Error!.Type).IsEqualTo(FileSystemErrorType.AccessDenied);
        await Assert.That(result.Error.Message).Contains("denied");
    }

    [Test]
    public async Task DenyWrites_FailsEveryChange_AndKeepsReads()
    {
        var fs = Seeded();
        fs.DenyWrites(Locked);
        var ct = CancellationToken.None;

        await AssertDenied(await fs.DeleteFileAsync(File1, ct));
        await AssertDenied(await fs.DeleteFileAsync(Nested, ct));
        await AssertDenied(await fs.MoveFileAsync(File1, Outside + ".moved", overwrite: false, ct));
        await AssertDenied(await fs.MoveFileAsync(Outside, Path.Combine(Locked, "in.txt"), overwrite: false, ct));
        await AssertDenied(await fs.CopyFileAsync(Outside, Path.Combine(Locked, "copy.txt"), overwrite: false, ct));
        await AssertDenied(await fs.WriteAllBytesAsync(File1, [9], ct));
        await AssertDenied(await fs.CreateDirectoryAsync(Path.Combine(Locked, "new"), ct));
        await AssertDenied(await fs.DeleteDirectoryAsync(Locked, recursive: true, ct));
        await AssertDenied(await fs.DeleteDirectoryAsync(Root, recursive: true, ct));
        await Assert.That((await fs.OpenWriteAsync(File1, ct)).Success).IsFalse();

        await Assert.That(fs.Exists(File1)).IsTrue().Because("reads still work");
        await Assert.That((await fs.ReadAllBytesAsync(File1, ct)).Value).IsEquivalentTo(new byte[] { 1 }, CollectionOrdering.Matching);
        await Assert.That(fs.EnumerateFiles(Locked, "*", recursive: true).Count()).IsEqualTo(2);
        await Assert.That((await fs.CopyFileAsync(File1, Outside + ".copy", overwrite: false, ct)).Success).IsTrue().Because("copying out is a read");
        await Assert.That((await fs.DeleteFileAsync(Outside, ct)).Success).IsTrue().Because("elsewhere is unaffected");
        await Assert.That(fs.Exists(File1) && fs.Exists(Nested)).IsTrue();
    }

    [Test]
    public async Task DenyReads_HidesTheFolder_LikeTheRealFileSystem()
    {
        var fs = Seeded();
        fs.DenyReads(Locked);
        var ct = CancellationToken.None;

        await Assert.That(fs.Exists(File1)).IsFalse().Because("File.Exists returns false without read access");
        await Assert.That(fs.DirectoryExists(Locked)).IsFalse();
        await Assert.That(fs.GetFileSize(File1)).IsEqualTo(-1);
        await Assert.That((await fs.ReadAllBytesAsync(File1, ct)).Error!.Type).IsEqualTo(FileSystemErrorType.AccessDenied);
        await Assert.That((await fs.OpenReadAsync(File1, ct)).Error!.Type).IsEqualTo(FileSystemErrorType.AccessDenied);
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => fs.EnumerateFiles(Locked));
        // A recursive listing reaches it.
        Assert.ThrowsExactly<UnauthorizedAccessException>(() => fs.EnumerateFiles(Root, "*", recursive: true));
        await Assert.That(fs.EnumerateFiles(Root, "*", recursive: false)).IsEmpty().Because("a flat listing of the parent does not");
        await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(() => fs.ComputeSha256Async(File1, ct));
        await AssertDenied(await fs.DeleteFileAsync(File1, ct));
        await AssertDenied(await fs.CopyFileAsync(File1, Outside + ".copy", overwrite: false, ct));
    }

    [Test]
    public async Task AllowAll_RemovesTheDenials()
    {
        var fs = Seeded();
        fs.DenyReads(Locked);
        fs.DenyWrites(Root);
        fs.AllowAll();
        await Assert.That(fs.Exists(File1)).IsTrue();
        await Assert.That((await fs.DeleteFileAsync(File1, CancellationToken.None)).Success).IsTrue();
    }

    [Test]
    public async Task SeedingStillWorks_UnderADeniedFolder()
    {
        var fs = new InMemoryFileSystem();
        fs.DenyWrites(Locked);
        fs.AddFile(File1, [1]);
        await Assert.That(fs.Exists(File1)).IsTrue();
    }

    [Test]
    public async Task GetEntryState_TellsDeniedFromMissing()
    {
        var fs = Seeded();
        await Assert.That(fs.GetEntryState(File1)).IsEqualTo(FileSystemEntryState.File);
        await Assert.That(fs.GetEntryState(Locked)).IsEqualTo(FileSystemEntryState.Directory);
        await Assert.That(fs.GetEntryState(Path.Combine(Root, "nothing"))).IsEqualTo(FileSystemEntryState.Missing);
        fs.DenyReads(Locked);
        await Assert.That(fs.GetEntryState(File1)).IsEqualTo(FileSystemEntryState.Denied);
        await Assert.That(fs.GetEntryState(Locked)).IsEqualTo(FileSystemEntryState.Denied);
        await Assert.That(fs.Exists(File1)).IsFalse().Because("Exists still answers false, as File.Exists does");
    }

    [Test]
    public async Task DeniedFilesInAReadableFolder_AreStillListed()
    {
        var fs = Seeded();
        fs.DenyReads(File1);
        await Assert.That(fs.EnumerateFiles(Root, "*", recursive: true)).Contains(File1);
    }

    [Test]
    public async Task Links_AreReported_AndNotFollowedByTheLinkFreeListing()
    {
        var fs = Seeded();
        var link = Path.Combine(Locked, "sub");
        fs.AddLink(link);
        await Assert.That(fs.IsLink(link)).IsTrue();
        await Assert.That(fs.IsLink(Locked)).IsFalse();
        await Assert.That(fs.EnumerateFiles(Locked, "*", recursive: true)).Contains(Nested).Because("EnumerateFiles follows it");
        await Assert.That(fs.EnumerateFilesWithoutLinks(Locked, "*")).IsEquivalentTo(new[] { File1 }, CollectionOrdering.Matching).Because("EnumerateFilesWithoutLinks does not");
        await Assert.That(fs.EnumerateFilesWithoutLinks(Root, "b.txt")).IsEmpty();
    }

    [Test]
    public async Task TryReadRegistryValue_ReportsDenied_ReadRegistryValue_LooksAbsent()
    {
        var platform = new FakePlatformServices();
        platform.Registry.Set(RegistryHive.CurrentUser, @"Software\Locked", "V", InstellaRegistryValueKind.String, "x");
        var ok = await platform.TryReadRegistryValueAsync(RegistryHive.CurrentUser, @"Software\Locked", "V", true, CancellationToken.None);
        await Assert.That((ok.Failed, ok.Value!.Value)).IsEqualTo((false, (object)"x"));
        var missing = await platform.TryReadRegistryValueAsync(RegistryHive.CurrentUser, @"Software\Locked", "Nope", true, CancellationToken.None);
        await Assert.That((missing.Failed, missing.Value)).IsEqualTo((false, (RegistryValueData?)null));

        platform.DenyRegistryReads(RegistryHive.CurrentUser, @"Software\Locked");
        var denied = await platform.TryReadRegistryValueAsync(RegistryHive.CurrentUser, @"Software\Locked", "V", true, CancellationToken.None);
        await Assert.That(denied.Failed).IsTrue();
        await Assert.That(denied.Error).Contains("denied");
    }

    [Test]
    public async Task DenyRegistryWrites_FailsWritesAndDeletes_AndKeepsReads()
    {
        var platform = new FakePlatformServices();
        platform.Registry.Set(RegistryHive.CurrentUser, @"Software\Locked\Sub", "V", InstellaRegistryValueKind.String, "x");
        platform.DenyRegistryWrites(RegistryHive.CurrentUser, @"Software\Locked");
        var ct = CancellationToken.None;

        var write = await platform.WriteRegistryValueAsync(RegistryHive.CurrentUser, @"Software\Locked\Sub", "V", InstellaRegistryValueKind.String, "y", true, ct);
        await Assert.That(write.Success).IsFalse();
        await Assert.That(write.Error).Contains("denied");
        await Assert.That((await platform.DeleteRegistryValueAsync(RegistryHive.CurrentUser, @"Software\Locked\Sub", "V", true, ct)).Success).IsFalse();
        await Assert.That((await platform.DeleteRegistryKeyAsync(RegistryHive.CurrentUser, @"Software\Locked", true, ct)).Success).IsFalse();
        await Assert.That((await platform.ReadRegistryValueAsync(RegistryHive.CurrentUser, @"Software\Locked\Sub", "V", true, ct))!.Value).IsEqualTo("x");
        await Assert.That((await platform.WriteRegistryValueAsync(RegistryHive.LocalMachine, @"Software\Locked", "V", InstellaRegistryValueKind.String, "y", false, ct)).Success).IsTrue().Because("another hive is unaffected");
        await Assert.That((await platform.WriteRegistryValueAsync(RegistryHive.CurrentUser, @"Software\LockedOther", "V", InstellaRegistryValueKind.String, "y", true, ct)).Success).IsTrue().Because("a sibling sharing the prefix is unaffected");
    }

    [Test]
    public async Task DenyRegistryReads_MakesValuesLookAbsent()
    {
        var platform = new FakePlatformServices();
        platform.Registry.Set(RegistryHive.CurrentUser, @"Software\Locked", "V", InstellaRegistryValueKind.String, "x");
        platform.DenyRegistryReads(RegistryHive.CurrentUser, @"Software\Locked");
        await Assert.That(await platform.ReadRegistryValueAsync(RegistryHive.CurrentUser, @"Software\Locked", "V", true, CancellationToken.None)).IsNull();
        await Assert.That((await platform.DeleteRegistryValueAsync(RegistryHive.CurrentUser, @"Software\Locked", "V", true, CancellationToken.None)).Success).IsFalse();
    }
}
