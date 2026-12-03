using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Instella.CLI.Services;
using Instella.Core.Platform;
using Instella.Core.Trust;
using Instella.Core.Wire;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions.Enums;

namespace Instella.Contract.Tests;

/// <summary>
/// Draft releases: CI uploads with <c>upload --draft</c> (no key); the build is invisible to
/// clients until <c>instella publish</c> signs exactly the stored manifest bytes.
/// </summary>
public class DraftPublishContractTests
{
    private const string PackageId = "com.instella.drafts";
    private static readonly Version V1 = new(1, 0, 0);
    private static readonly Version V2 = new(2, 0, 0);

    private ContractServer _server = null!;
    private string _apiKey = null!;
    private string _work = null!;
    private ECDsa _signingKey = null!;
    private PublisherKey _publicKey = null!;

    [Before(Test)]
    public async Task SetUp()
    {
        _server = new ContractServer();
        _apiKey = await _server.SeedPackageAndKeyAsync(PackageId);
        _work = Directory.CreateTempSubdirectory("instella-draft-contract-").FullName;
        _signingKey = ReleaseKeys.Generate();
        _publicKey = ReleaseKeys.PublicKeyOf(_signingKey);
    }

    [After(Test)]
    public void TearDown()
    {
        _signingKey.Dispose();
        _server.Dispose();
        Directory.Delete(_work, recursive: true);
    }

    [Test]
    public async Task Draft_IsInvisibleUntilPublished_ThenBehavesLikeASignedUpload()
    {
        await Assert.That((await Upload(V1, draft: false)).Success).IsTrue();
        var upload = await Upload(V2, draft: true);
        await Assert.That(upload.Success).IsTrue().Because(upload.Error ?? string.Empty);

        using var http = _server.CreateClient();
        var server = new Uri(_server.BaseUrl);
        await AssertOnlyV1IsVisible(http, server);

        using var api = new ApiClient(_server.CreateClient(), _server.BaseUrl, _apiKey);
        var draft = await api.GetDraftAsync(PackageId, V2, TargetPlatform.Windows, Architecture.X64);
        await Assert.That(draft.IsSuccess).IsTrue().Because(draft.Error ?? string.Empty);
        var bytes = Convert.FromBase64String(draft.Data!.Manifest);

        var release = await new LocalSigningKey(_signingKey).SignAsync(bytes, CancellationToken.None);
        var published = await api.PublishDraftAsync(PackageId, V2, TargetPlatform.Windows, Architecture.X64, release);
        await Assert.That(published.IsSuccess).IsTrue().Because(published.Error ?? string.Empty);

        var signed = await http.GetFromJsonAsync(ApiRoutes.ForRelease(server, PackageId, V2, TargetPlatform.Windows, Architecture.X64),
            WireJsonContext.Default.SignedRelease);
        var manifest = ReleaseVerifier.Verify(signed!, new TrustPolicy([_publicKey], PackageId, "windows", "x64", null, V2));
        await Assert.That(manifest.Installers!.Single().FileName).IsEqualTo("App-WebSetup-2.0.0.exe").Because("the draft carried the installer list");

        var check = await http.GetFromJsonAsync(ApiRoutes.ForCheckUpdate(server, PackageId, V1, TargetPlatform.Windows, Architecture.X64, "stable"),
            WireJsonContext.Default.CheckUpdateResponse);
        await Assert.That(check!.Version).IsEqualTo("2.0.0").Because("published: offered as an update");
        await Assert.That((await api.GetDraftAsync(PackageId, V2, TargetPlatform.Windows, Architecture.X64)).StatusCode).IsEqualTo(HttpStatusCode.NotFound).Because("no longer a draft");
    }

    [Test]
    public async Task Publish_WithASignatureOverOtherBytes_IsRefused()
    {
        await Assert.That((await Upload(V2, draft: true)).Success).IsTrue();
        using var api = new ApiClient(_server.CreateClient(), _server.BaseUrl, _apiKey);

        var other = await new LocalSigningKey(_signingKey).SignAsync("{\"formatVersion\":1}"u8.ToArray(), CancellationToken.None);
        var result = await api.PublishDraftAsync(PackageId, V2, TargetPlatform.Windows, Architecture.X64, other);

        await Assert.That(result.IsSuccess).IsFalse();
        await Assert.That(result.Error).Contains("not this draft's manifest");
        await Assert.That(await _server.QueryAsync(db => db.VersionBuilds.SingleAsync()).ContinueWith(t => t.Result.State)).IsEqualTo(Instella.Server.Data.Entities.BuildState.Draft);
    }

    [Test]
    public async Task RegisteredPublisherKey_AllowsTheDraft_ButOnlyThatKeyCanPublishIt()
    {
        await _server.QueryAsync(async db =>
        {
            var pkg = await db.Packages.SingleAsync(p => p.PackageId == PackageId);
            db.PackagePublisherKeys.Add(new() { PackageId = pkg.Id, KeyId = _publicKey.KeyId, PublicKey = _publicKey.PublicKey });
            return await db.SaveChangesAsync();
        });
        await Assert.That((await Upload(V2, draft: true)).Success).IsTrue().Because("a draft needs no signature yet");

        using var api = new ApiClient(_server.CreateClient(), _server.BaseUrl, _apiKey);
        var bytes = Convert.FromBase64String((await api.GetDraftAsync(PackageId, V2, TargetPlatform.Windows, Architecture.X64)).Data!.Manifest);
        using var foreign = ReleaseKeys.Generate();

        var byForeign = await api.PublishDraftAsync(PackageId, V2, TargetPlatform.Windows, Architecture.X64,
            await new LocalSigningKey(foreign).SignAsync(bytes, CancellationToken.None));
        await Assert.That(byForeign.IsSuccess).IsFalse();
        await Assert.That(byForeign.Error).Contains("Release rejected");

        var byOwner = await api.PublishDraftAsync(PackageId, V2, TargetPlatform.Windows, Architecture.X64,
            await new LocalSigningKey(_signingKey).SignAsync(bytes, CancellationToken.None));
        await Assert.That(byOwner.IsSuccess).IsTrue().Because(byOwner.Error ?? string.Empty);
    }

    private async Task AssertOnlyV1IsVisible(HttpClient http, Uri server)
    {
        var versions = await http.GetFromJsonAsync(ApiRoutes.ForPackageVersions(server, PackageId), WireJsonContext.Default.VersionSummaryArray);
        await Assert.That(versions!.Select(v => v.VersionString)).IsEquivalentTo(new[] { "1.0.0" }, CollectionOrdering.Matching).Because("a draft-only version is not listed");

        var check = await http.GetFromJsonAsync(ApiRoutes.ForCheckUpdate(server, PackageId, V1, TargetPlatform.Windows, Architecture.X64, "stable"),
            WireJsonContext.Default.CheckUpdateResponse);
        await Assert.That(check!.UpdateAvailable).IsFalse().Because("a draft is never offered as an update");

        foreach (var uri in new[]
                 {
                     ApiRoutes.ForRelease(server, PackageId, V2, TargetPlatform.Windows, Architecture.X64),
                     ApiRoutes.ForDownloadBuild(server, PackageId, V2, TargetPlatform.Windows, Architecture.X64),
                     ApiRoutes.ForDownloadInstaller(server, PackageId, V2, TargetPlatform.Windows, Architecture.X64, InstallerKinds.Online),
                 })
        {
            using var response = await http.GetAsync(uri);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound).Because(uri.AbsolutePath);
        }

        using var latest = await http.GetAsync(ApiRoutes.ForLatestInstaller(server, PackageId, TargetPlatform.Windows, Architecture.X64, InstallerKinds.Online));
        await Assert.That(await latest.Content.ReadAsStringAsync()).IsEqualTo("installer 1.0.0").Because("latest skips the draft");
    }

    private async Task<UploadResult> Upload(Version version, bool draft)
    {
        var dir = Path.Combine(_work, "build-" + version);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "App.exe"), "app " + version);
        var installerDir = Path.Combine(_work, "installer-" + version);
        Directory.CreateDirectory(installerDir);
        var installer = Path.Combine(installerDir, $"App-WebSetup-{version}.exe");
        File.WriteAllText(installer, "installer " + version);

        using var client = new UploadClient(_server.CreateClient(), _server.BaseUrl, _apiKey);
        return await client.UploadVersionAsync(new UploadRequest
        {
            PackageId = PackageId, Version = version, SourceDirectory = dir, Channel = "stable",
            Platform = TargetPlatform.Windows, Architecture = Architecture.X64,
            SigningKey = draft ? null : _signingKey, Draft = draft,
            Installers = [new InstallerUpload(InstallerKinds.Online, installer)],
        });
    }
}
