using System.Text.Json;
using Instella.Core.Installation;
using Instella.Core.Platform;
using Instella.Core.Update;
using Instella.Sdk;
using Instella.Sdk.Internal;

namespace Instella.Sdk.Tests;

/// <summary>Installation info from the installed manifest, updater launch args, post-update flags.</summary>
public class SdkContractTests
{
    private string _root = null!;

    [Before(Test)]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("instella-sdk-").FullName;

    [After(Test)]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public async Task ManifestLoader_WalksUpFromAPayloadSubdirectory()
    {
        WriteManifest(_root, channel: "beta", perUser: false);
        var appDir = Directory.CreateDirectory(Path.Combine(_root, "app", "bin")).FullName;

        var info = ManifestLoader.TryLoad(appDir, out var reason);

        await Assert.That(info).IsNotNull().Because(reason ?? string.Empty);
        await Assert.That(info!.InstallRoot).IsEqualTo(Path.GetFullPath(_root).TrimEnd(Path.DirectorySeparatorChar));
        await Assert.That(info.Channel).IsEqualTo("beta").Because("the channel comes from the manifest, not a default");
        await Assert.That(info.IsPerUser).IsFalse();
        await Assert.That(info.Architecture).IsEqualTo(Architecture.ARM64);
        await Assert.That(info.ExecutableName).IsEqualTo("bin/QuickNotes.exe");
    }

    [Test]
    public async Task ManifestLoader_StopsAfterThreeLevels_AndExplainsWhy()
    {
        WriteManifest(_root, "stable", true);
        var deep = Directory.CreateDirectory(Path.Combine(_root, "a", "b", "c", "d")).FullName;

        await Assert.That(ManifestLoader.TryLoad(deep, out var reason)).IsNull();
        await Assert.That(reason).Contains("not installed by Instella");
    }

    [Test]
    public async Task UpdaterArgs_FromTheSdk_CarryParentPidAndPatchHash_AndNoServer()
    {
        var info = new InstellaInfo
        {
            AppName = "Q", AppId = "com.q", Version = new Version(1, 0), InstallRoot = @"C:\Apps\Q N",
            Channel = "beta", ExecutableName = "Q N.exe",
        };
        var update = new UpdateInfo
        {
            Version = new Version(1, 1), Changelog = "", FullSize = 1,            PatchAvailable = true, PatchSha256 = new string('b', 64), Channel = "beta",
        };

        var args = UpdaterLauncher.BuildArgs(update, new UpdateOptions { AdditionalArgs = ["--open", "x y"] }, info, parentPid: 4242);
        var list = args.ToArgumentList();

        await Assert.That(args.ParentPid).IsEqualTo(4242);
        await Assert.That(args.PatchSha256).IsEqualTo(update.PatchSha256);
        await Assert.That(list).DoesNotContain("--server-url");
        await Assert.That(UpdaterArgs.Parse(list)).IsEqualTo(args);
    }

    private static void WriteManifest(string root, string channel, bool perUser)
    {
        var manifest = new InstalledManifest
        {
            AppName = "QuickNotes", AppId = "com.q", Version = new Version(1, 0), InstallDirectory = root,
            ExecutableName = "bin/QuickNotes.exe", InstalledAt = DateTime.UtcNow, InstalledPerUser = perUser,
            Channel = channel, Architecture = Architecture.ARM64, Platform = TargetPlatform.Windows,
            ServerUrl = "https://updates.example.com", Files = [],
        };
        File.WriteAllBytes(Path.Combine(root, InstellaOwnedPaths.InstalledManifest),
            JsonSerializer.SerializeToUtf8Bytes(manifest, InstalledManifestJsonContext.Default.InstalledManifest));
    }
}
