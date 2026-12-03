using System.Diagnostics;
using System.Text.Json;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Sdk.Internal;
using TUnit.Assertions.Enums;

namespace Instella.Sdk.Tests;

/// <summary>
/// The post-update marker: the restarted app learns it was updated from the marker the
/// updater leaves, once per user, not from command-line flags (which cannot survive the
/// non-elevated relaunch through Explorer).
/// </summary>
[NotInParallel("Statics")]
public class PostUpdateTests
{
    private const string AppId = "com.example.quicknotes";
    private string _root = null!;
    private string _seen = null!;
    private Func<string> _savedSeen = null!;
    private static readonly DateTimeOffset Now = new(2026, 10, 2, 14, 3, 11, TimeSpan.Zero);

    [Before(Test)]
    public void SetUp()
    {
        _root = Directory.CreateTempSubdirectory("instella-postupdate-").FullName;
        _seen = Directory.CreateTempSubdirectory("instella-seen-").FullName;
        _savedSeen = PostUpdateReader.SeenStoreRoot;
        PostUpdateReader.SeenStoreRoot = () => _seen;
    }

    [After(Test)]
    public void TearDown()
    {
        PostUpdateReader.SeenStoreRoot = _savedSeen;
        foreach (var dir in new[] { _root, _seen })
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task NoMarker_IsNotAPostUpdateStart() =>
        await Assert.That(PostUpdateReader.Read(_root, AppId, Now)).IsNull();

    [Test]
    public async Task FreshMarker_IsReportedOnce_ThenNotAgain()
    {
        await Write(Marker(completedAt: Now.AddMinutes(-1), arguments: ["--open-last"]));

        var first = PostUpdateReader.Read(_root, AppId, Now);
        await Assert.That(first).IsNotNull();
        await Assert.That(first!.FromVersion).IsEqualTo(new Version(1, 2, 0));
        await Assert.That(first.ToVersion).IsEqualTo(new Version(1, 3, 0));
        await Assert.That(first.Channel).IsEqualTo("stable");
        await Assert.That(first.Arguments).IsEquivalentTo(new[] { "--open-last" }, CollectionOrdering.Matching);

        await Assert.That(PostUpdateReader.Read(_root, AppId, Now)).IsNull().Because("the next start (a new reader) has seen it");
    }

    [Test]
    public async Task AnotherUser_SeesItOnceToo()
    {
        await Write(Marker(completedAt: Now.AddHours(-3)));
        await Assert.That(PostUpdateReader.Read(_root, AppId, Now)).IsNotNull();

        var secondUser = Directory.CreateTempSubdirectory("instella-seen2-").FullName;
        PostUpdateReader.SeenStoreRoot = () => secondUser;
        try
        {
            await Assert.That(PostUpdateReader.Read(_root, AppId, Now)).IsNotNull();
            await Assert.That(PostUpdateReader.Read(_root, AppId, Now)).IsNull();
        }
        finally
        {
            Directory.Delete(secondUser, recursive: true);
        }
    }

    [Test]
    public async Task MarkerOlderThan30Days_IsIgnored()
    {
        await Write(Marker(completedAt: Now.AddDays(-31)));
        await Assert.That(PostUpdateReader.Read(_root, AppId, Now)).IsNull();
    }

    [Test]
    public async Task MarkerOfAnotherApp_IsIgnored()
    {
        // App ids contain dots: "com.example.quicknotes.beta" must not pass for "com.example.quicknotes".
        await Write(Marker(appId: AppId + ".beta"));
        await Assert.That(PostUpdateReader.Read(_root, AppId, Now)).IsNull();
    }

    [Test]
    public async Task CorruptMarkerNextToAGoodOne_TheGoodOneWins()
    {
        await Write(Marker(completedAt: Now.AddMinutes(-5)));
        var folder = Path.Combine(_root, ".instella", "post-update");
        File.WriteAllText(Path.Combine(folder, $"{AppId}.{new string('f', 32)}.json"), "{ not json");
        File.WriteAllText(Path.Combine(folder, $"{AppId}.{new string('e', 32)}.json"), """{"markerVersion": 2}""");

        await Assert.That(PostUpdateReader.Read(_root, AppId, Now)?.ToVersion).IsEqualTo(new Version(1, 3, 0));
    }

    [Test]
    public async Task ReadOnlySeenStore_StillReports()
    {
        await Write(Marker());
        var appFolder = Directory.CreateDirectory(Path.Combine(_seen, PostUpdateReader.SafeName(AppId))).FullName;
        // A directory where the record file should be: the write fails, the report still happens.
        Directory.CreateDirectory(Path.Combine(appFolder, "last-post-update"));

        await Assert.That(PostUpdateReader.Read(_root, AppId, Now)).IsNotNull();
    }

    [Test]
    public async Task Writer_KeepsOnlyTheNewestMarkerOfThisApp()
    {
        await Write(Marker(completedAt: Now.AddDays(-1)));
        var other = Marker(appId: "com.other");
        await Write(other);
        var newest = Marker(completedAt: Now);
        await Write(newest);

        var names = Directory.EnumerateFiles(Path.Combine(_root, ".instella", "post-update")).Select(Path.GetFileName).ToArray();
        await Assert.That(names).IsEquivalentTo(new string?[]
        {
            PostUpdateMarkers.FileName(AppId, newest.UpdateId), PostUpdateMarkers.FileName("com.other", other.UpdateId),
        });
    }

    [Test]
    public async Task RunRecovery_ReturnsTheStubsExitCode()
    {
        // Any small program stands in for the stub: the SDK waits for it and returns its code.
        var program = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "where.exe")
            : "/bin/false";
        Skip.Unless(File.Exists(program), $"{program} not found");
        File.Copy(program, Path.Combine(_root, InstellaOwnedPaths.StubFileName));
        using var direct = Process.Start(new ProcessStartInfo(program)
        {
            ArgumentList = { "--recover", "--path", _root, "--silent" }, UseShellExecute = false,
            RedirectStandardError = true, RedirectStandardOutput = true,
        })!;
        await direct.WaitForExitAsync();

        var exit = await UpdaterLauncher.RunRecoveryAsync(_root, CancellationToken.None);

        await Assert.That(exit).IsEqualTo(direct.ExitCode);
        await Assert.That(exit).IsNotEqualTo(0);
    }

    private PostUpdateMarker Marker(string appId = AppId, DateTimeOffset? completedAt = null, string[]? arguments = null) => new()
    {
        UpdateId = Guid.NewGuid().ToString("N"),
        AppId = appId,
        FromVersion = new Version(1, 2, 0),
        ToVersion = new Version(1, 3, 0),
        Channel = "stable",
        CompletedAt = completedAt ?? Now.AddMinutes(-1),
        Arguments = arguments ?? [],
    };

    private Task Write(PostUpdateMarker marker) =>
        PostUpdateMarkers.WriteAsync(RealFileSystem.Instance, _root, marker, CancellationToken.None);
}
