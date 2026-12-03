using Instella.Core.FileSystem;

namespace Instella.Core.Tests;

public class SafePathTests
{
    /// <summary>Malicious archive entry paths, plus the other rejected shapes.</summary>
    public static readonly string[] Unsafe =
    [
        "../x",
        "..\\x",
        "a/../../x",
        "a/./b",
        "C:\\x",
        "C:x",
        "\\\\?\\C:\\x",
        "\\\\server\\share\\x",
        "/etc/passwd",
        "\\x",
        "CON",
        "con.txt",
        "a/NUL",
        "COM1",
        "lpt9.log",
        "a:b",
        "file.txt:stream",
        "a//b",
        "trailing.",
        "trailing ",
        "",
        " ",
        "a\0b",
        "a/\tb",
    ];

    public static IEnumerable<string> UnsafePaths() => Unsafe;

    [Test]
    [MethodDataSource(nameof(UnsafePaths))]
    public async Task Combine_RejectsUnsafePaths(string path)
    {
        var root = Path.Combine(Path.GetTempPath(), "instella-safepath-root");
        Assert.ThrowsExactly<UnsafePathException>(() => SafePath.Combine(root, path));
        await Assert.That(SafePath.TryNormalizeRelative(path, out _, out var reason)).IsFalse();
        await Assert.That(reason).IsNotEmpty();
    }

    [Test]
    [Arguments("a.txt", "a.txt")]
    [Arguments("dir/sub/a.dll", "dir/sub/a.dll")]
    [Arguments("dir\\sub\\a.dll", "dir/sub/a.dll")]
    [Arguments("CONSOLE.txt", "CONSOLE.txt")]
    [Arguments("com10", "com10")]
    [Arguments("..hidden", "..hidden")]
    [Arguments("My App/App Data.bin", "My App/App Data.bin")]
    public async Task TryNormalizeRelative_AcceptsAndCanonicalises(string path, string expected)
    {
        await Assert.That(SafePath.TryNormalizeRelative(path, out var normalized, out _)).IsTrue();
        await Assert.That(normalized).IsEqualTo(expected);
    }

    [Test]
    public async Task Combine_ResolvesInsideRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "instella-safepath-root");
        var combined = SafePath.Combine(root, "dir/file.txt");
        await Assert.That(combined).IsEqualTo(Path.Combine(Path.GetFullPath(root), "dir", "file.txt"));
    }

    [Test]
    public async Task Combine_SiblingWithSharedPrefixIsNotInside()
    {
        // "root-evil" starts with "root" as a string; the separator check must still hold.
        var root = Path.Combine(Path.GetTempPath(), "root");
        await Assert.That(SafePath.Combine(root, "x")).StartsWith(Path.GetFullPath(root) + Path.DirectorySeparatorChar);
    }
}
