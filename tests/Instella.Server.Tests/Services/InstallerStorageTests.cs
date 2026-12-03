using System.Security.Cryptography;
using System.Text;
using Instella.Core.Trust;
using Instella.Core.Wire;
using Instella.Server.Models;
using Instella.Server.Services;
using Instella.Server.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Instella.Server.Tests.Services;

/// <summary>
/// Installers are stored like build files (content-addressed, one reference each) and are
/// accepted with a signed release only when the release lists exactly the uploaded ones.
/// </summary>
public sealed class InstallerStorageTests
{
    private ServerTestFixture _fixture = null!;
    private ECDsa _key = null!;

    [Before(Test)]
    public async Task SetUp()
    {
        _fixture = new ServerTestFixture();
        await _fixture.SeedPackageAsync();
        _key = ReleaseKeys.Generate();
    }

    [After(Test)]
    public void TearDown()
    {
        _key.Dispose();
        _fixture.Dispose();
    }

    [Test]
    public async Task SignedRelease_ThatDoesNotListAnUploadedInstaller_IsRejected()
    {
        var session = await StartWithApp();
        await UploadInstaller(session, InstallerKinds.Online, "Setup.exe", "installer");

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            _fixture.UploadService.CompleteSessionAsync(session, null, Sign(installers: null)));
        await Assert.That(ex!.Message).Contains("installer list does not match");
        await Assert.That(await _fixture.Db.VersionBuilds.CountAsync()).IsZero();
    }

    [Test]
    public async Task SignedRelease_ListingAnInstallerThatWasNotUploaded_IsRejected()
    {
        var session = await StartWithApp();

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => _fixture.UploadService.CompleteSessionAsync(session, null,
            Sign([new ReleaseInstaller(InstallerKinds.Offline, "Setup.exe", 9, Sha("installer"))])));
        await Assert.That(ex!.Message).Contains("installer list does not match");
    }

    [Test]
    public async Task SignedRelease_WithMatchingInstallers_CreatesInstallerRowsAndCountsThem()
    {
        var session = await StartWithApp();
        await UploadInstaller(session, InstallerKinds.Online, "Setup.exe", "installer");

        await _fixture.UploadService.CompleteSessionAsync(session, null,
            Sign([new ReleaseInstaller(InstallerKinds.Online, "Setup.exe", 9, Sha("installer"))]));

        var row = await _fixture.Db.BuildInstallers.SingleAsync();
        await Assert.That((row.Kind, row.FileName, row.ContentHash)).IsEqualTo((InstallerKinds.Online, "Setup.exe", Sha("installer")));
        await Assert.That((await _fixture.Db.StoredFiles.SingleAsync(f => f.ContentHash == Sha("installer"))).ReferenceCount).IsEqualTo(1);
    }

    [Test]
    public async Task DeleteVersion_RemovesInstallerRowsAndTheirBlobs()
    {
        var session = await StartWithApp();
        await UploadInstaller(session, InstallerKinds.Offline, "Setup.exe", "offline installer");
        var result = await _fixture.UploadService.CompleteSessionAsync(session, null);
        _fixture.Db.ChangeTracker.Clear();

        await Assert.That(await _fixture.PackageService.DeleteVersionAsync(result.VersionId)).IsTrue();

        await Assert.That(await _fixture.Db.BuildInstallers.CountAsync()).IsZero();
        await Assert.That(await _fixture.Db.StoredFiles.CountAsync()).IsZero().Because("no content is left referenced");
        await Assert.That(_fixture.Storage.Files).IsEmpty();
    }

    [Test]
    public async Task InstallerOfAnOpenSession_IsNotSweptAsAnOrphan()
    {
        var session = await StartWithApp();
        await UploadInstaller(session, InstallerKinds.Online, "Setup.exe", "pending installer");
        // Pending for longer than the grace period, but the session that uploaded it is still open.
        await _fixture.Db.StoredFiles.Where(f => f.ContentHash == Sha("pending installer"))
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.PendingSince, DateTime.UtcNow - 2 * OrphanSweeper.Grace));

        await OrphanSweeper.SweepOnceAsync(_fixture.Db, _fixture.Storage, DateTime.UtcNow, NullLogger.Instance, CancellationToken.None);

        await Assert.That(await _fixture.Db.StoredFiles.AnyAsync(f => f.ContentHash == Sha("pending installer"))).IsTrue();
    }

    [Test]
    [Arguments("installer", "Setup.exe", "Unknown installer kind")]
    [Arguments(InstallerKinds.Online, "../Setup.exe", "Invalid installer file name")]
    [Arguments(InstallerKinds.Online, ".hidden.exe", "Invalid installer file name")]
    public async Task BadKindOrFileName_IsRefused(string kind, string fileName, string message)
    {
        var session = await StartWithApp();
        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => UploadInstaller(session, kind, fileName, "x"));
        await Assert.That(ex!.Message).Contains(message);
    }

    private async Task<Guid> StartWithApp()
    {
        var session = await _fixture.UploadService.StartSessionAsync("com.test.app", "1.0.0", "stable", TargetOS.Windows, Architecture.X64);
        await _fixture.UploadService.UploadFileAsync(session.Id, "app.exe", Sha("app"), new MemoryStream(Encoding.UTF8.GetBytes("app")));
        return session.Id;
    }

    private Task UploadInstaller(Guid session, string kind, string fileName, string content) =>
        _fixture.UploadService.UploadInstallerAsync(session, kind, fileName, Sha(content), new MemoryStream(Encoding.UTF8.GetBytes(content)));

    private SignedRelease Sign(IReadOnlyList<ReleaseInstaller>? installers) => ReleaseSigner.Sign(new ReleaseManifest
    {
        FormatVersion = ReleaseManifest.CurrentFormatVersion,
        AppId = "com.test.app",
        Version = new Version(1, 0, 0),
        Os = "windows",
        Arch = "x64",
        Channel = "stable",
        CreatedAt = DateTimeOffset.UtcNow,
        Files = [new ReleaseFile("app.exe", 3, Sha("app"))],
        Installers = installers,
    }, _key);

    private static string Sha(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
}
