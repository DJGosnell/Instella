using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Core.Transactions;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Testing;

namespace Instella.Installer.Runtime.Tests.Transactions;

/// <summary>
/// One Instella process per install folder. Without the lock, opening Uninstall while the
/// updater commits would run recovery, which rolls the live commit back halfway through its renames.
/// </summary>
[NotInParallel]
public class InstallRootLockTests
{
    private string _root = null!;

    [Before(Test)]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "instella-lock-tests", Guid.NewGuid().ToString("N"));
        InstallRootLock.ForceSeparateOwner = true;
    }

    [After(Test)]
    public void TearDown() => InstallRootLock.ForceSeparateOwner = false;

    [Test]
    public async Task SecondOwner_TimesOutWhileHeld_AndSucceedsAfterRelease()
    {
        var first = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromSeconds(1), CancellationToken.None);
        await Assert.That(first).IsNotNull();

        var second = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromMilliseconds(100), CancellationToken.None);
        await Assert.That(second).IsNull().Because("busy while the first owner holds it");

        await first!.DisposeAsync();
        var third = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromSeconds(5), CancellationToken.None);
        await Assert.That(third).IsNotNull();
        await third!.DisposeAsync();
    }

    [Test]
    public async Task ReleaseFromAnotherThread_AfterAwaits_Works()
    {
        // A Mutex is owned by a thread; a hold that spans awaits must still release cleanly.
        var held = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromSeconds(1), CancellationToken.None);
        await Task.Yield();
        await Task.Yield();
        await Task.Yield();
        await Task.Run(async () => await held!.DisposeAsync());

        var again = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromSeconds(5), CancellationToken.None);
        await Assert.That(again).IsNotNull();
        await again!.DisposeAsync();
    }

    [Test]
    public async Task ReentrantAcquire_InOneOwner_Succeeds()
    {
        InstallRootLock.ForceSeparateOwner = false;
        var outer = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromSeconds(1), CancellationToken.None);
        var inner = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromMilliseconds(100), CancellationToken.None);
        await Assert.That(inner).IsNotNull().Because("Manage and the updater it drives share one hold");

        await inner!.DisposeAsync();
        InstallRootLock.ForceSeparateOwner = true;
        var other = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromMilliseconds(100), CancellationToken.None);
        await Assert.That(other).IsNull().Because("the outer hold is still there");

        await outer!.DisposeAsync();
    }

    [Test]
    public async Task TheName_IsTheSameForEverySpellingOfTheFolder()
    {
        await Assert.That(InstallRootLock.MutexName(_root + Path.DirectorySeparatorChar)).IsEqualTo(InstallRootLock.MutexName(_root));
        if (OperatingSystem.IsWindows())
            await Assert.That(InstallRootLock.MutexName(_root.ToUpperInvariant())).IsEqualTo(InstallRootLock.MutexName(_root));
        var name = InstallRootLock.MutexName(_root);
        await Assert.That(name).StartsWith(@"Global\Instella-");
        await Assert.That(name.Length).IsEqualTo(@"Global\Instella-".Length + 32);
    }

    [Test]
    public async Task Uninstall_WhileAnUpdateHoldsTheFolder_Exits52()
    {
        var fs = new InMemoryFileSystem();
        await new InstallManifestWriter(fs).WriteAsync(_root, new InstalledManifest
        {
            AppName = "App", AppId = "com.app", Version = new Version(1, 0), InstallDirectory = _root,
            ExecutableName = "App.exe", InstalledAt = DateTime.UtcNow, InstalledPerUser = true, Files = [],
        }, CancellationToken.None);
        var config = ((InstellaInstallerImpl)InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).Build()).ConfigForTests;
        var sink = new RecordingSink();
        await using var update = await InstallRootLock.TryAcquireAsync(_root, TimeSpan.FromSeconds(1), CancellationToken.None);

        var exit = await new UninstallModeRunner(config, new RecordingLogger(sink), new FakePlatformServices(), fs)
        {
            LockTimeout = TimeSpan.FromMilliseconds(100),
        }.RunAsync(new DispatchResult(DispatchKind.Mode, InstallerMode.Uninstall, _root, IsSilent: true), CancellationToken.None);

        await Assert.That(exit).IsEqualTo(InstellaExitCode.InstallationBusy);
        await Assert.That(fs.Exists(Path.Combine(_root, InstellaOwnedPaths.InstalledManifest))).IsTrue().Because("nothing was touched");
        await Assert.That(sink.Entries).Contains(e => e.Message.Contains("Another setup, update or uninstall of App is running", StringComparison.Ordinal));
    }
}
