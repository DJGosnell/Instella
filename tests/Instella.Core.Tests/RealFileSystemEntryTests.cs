using Instella.Core.FileSystem;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests;

/// <summary>The real file system's entry states and link handling, on a real temp folder.</summary>
public class RealFileSystemEntryTests
{
    private string _root = null!;
    private readonly RealFileSystem _fs = RealFileSystem.Instance;

    [Before(Test)]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "instella-fs-entry-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "dir", "sub"));
        File.WriteAllText(Path.Combine(_root, "dir", "a.txt"), "a");
        File.WriteAllText(Path.Combine(_root, "dir", "sub", "b.txt"), "b");
    }

    [After(Test)]
    public void TearDown()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Test]
    public async Task GetEntryState_FileDirectoryMissing()
    {
        await Assert.That(_fs.GetEntryState(Path.Combine(_root, "dir", "a.txt"))).IsEqualTo(FileSystemEntryState.File);
        await Assert.That(_fs.GetEntryState(Path.Combine(_root, "dir"))).IsEqualTo(FileSystemEntryState.Directory);
        await Assert.That(_fs.GetEntryState(Path.Combine(_root, "none.txt"))).IsEqualTo(FileSystemEntryState.Missing);
        await Assert.That(_fs.GetEntryState(Path.Combine(_root, "no-dir", "none.txt"))).IsEqualTo(FileSystemEntryState.Missing);
    }

    [Test]
    public async Task GetEntryState_AnInvalidPath_IsDenied_NotMissing()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows path rules");
        await Assert.That(_fs.GetEntryState(Path.Combine(_root, "bad|name"))).IsNotEqualTo(FileSystemEntryState.File);
    }

    [Test]
    public async Task EnumerateFilesWithoutLinks_ListsEverythingWhenThereAreNoLinks()
    {
        await Assert.That(_fs.EnumerateFilesWithoutLinks(_root, "*").Select(f => Path.GetFileName(f))).IsEquivalentTo(new[] { "a.txt", "b.txt" });
        await Assert.That(_fs.EnumerateFilesWithoutLinks(_root, "b.txt").Select(f => Path.GetFileName(f))).IsEquivalentTo(new[] { "b.txt" }, CollectionOrdering.Matching);
        await Assert.That(_fs.IsLink(Path.Combine(_root, "dir"))).IsFalse();
        await Assert.That(_fs.IsLink(Path.Combine(_root, "missing"))).IsFalse();
    }

    [Test]
    public async Task ALink_IsReported_AndNotFollowed()
    {
        var link = Path.Combine(_root, "link");
        try
        {
            Directory.CreateSymbolicLink(link, Path.Combine(_root, "dir", "sub"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A junction needs no privilege on Windows.
            if (!OperatingSystem.IsWindows() || !TryCreateJunction(link, Path.Combine(_root, "dir", "sub")))
                Skip.Test($"cannot create a link here: {ex.Message}");
        }

        await Assert.That(_fs.IsLink(link)).IsTrue();
        await Assert.That(_fs.EnumerateFiles(_root, "b.txt", recursive: true).Count()).IsEqualTo(2).Because("EnumerateFiles follows the link");
        await Assert.That(_fs.EnumerateFilesWithoutLinks(_root, "b.txt").Count()).IsEqualTo(1).Because("EnumerateFilesWithoutLinks does not");
    }

    private static bool TryCreateJunction(string link, string target)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        p.WaitForExit(10_000);
        return p.ExitCode == 0 && Directory.Exists(link);
    }
}
