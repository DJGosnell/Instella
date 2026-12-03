using System.Net;
using System.Security.Cryptography;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Core.Trust;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Core;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Runtime.Tests.Installation;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests;

public class TrustBuilderTests
{
    private static string NewPublicKey()
    {
        using var key = ReleaseKeys.Generate();
        return ReleaseKeys.PublicKeyOf(key).PublicKey;
    }

    private static InstallerBuilder App() => InstellaInstaller.Create().WithApp("App", "com.example.app", new Version(1, 0, 0));

    [Test]
    public async Task WithServer_WithoutPublisherKey_FailsTheBuild()
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => App().WithServer("https://updates.example.com").Build());
        await Assert.That(ex!.Message).Contains("WithPublisherKey");
    }

    [Test]
    public async Task WithServer_WithPublisherKey_BuildsAndCarriesKeysIntoTheManifest()
    {
        var pub = NewPublicKey();
        var installer = (InstellaInstallerImpl)App().WithServer("https://updates.example.com").WithPublisherKey(pub).Build();
        var manifest = installer.ConfigForTests.ToManifest();
        await Assert.That(manifest.PublisherKeys!.Single().PublicKey).IsEqualTo(pub);
        await Assert.That(manifest.PublisherKeys!.Single().KeyId).Length().IsEqualTo(16);
    }

    [Test]
    public async Task AllowUnsignedUpdates_IsAnExplicitEscapeHatch()
    {
        var installer = (InstellaInstallerImpl)App().WithServer("https://updates.example.com").AllowUnsignedUpdates().Build();
        await Assert.That(installer.ConfigForTests.ToManifest().AllowUnsignedUpdates).IsTrue();
    }

    [Test]
    public async Task NoServer_NeedsNoKey()
    {
        await Assert.That(() => App().Build()).ThrowsNothing();
    }

    [Test]
    [Arguments("http://updates.example.com", false, false)]
    [Arguments("http://updates.example.com", true, true)]
    [Arguments("http://localhost:5000", false, true)]
    [Arguments("not a url", false, false)]
    public async Task ServerUrl_HttpsRule(string url, bool allowInsecure, bool builds)
    {
        var b = App().WithServer(url).WithPublisherKey(NewPublicKey());
        if (allowInsecure) b.AllowInsecureServer();
        if (builds) await Assert.That(() => b.Build()).ThrowsNothing();
        else Assert.ThrowsExactly<InvalidOperationException>(() => b.Build());
    }

    [Test]
    public void WithPublisherKey_RejectsGarbage()
    {
        Assert.ThrowsExactly<ArgumentException>(() => App().WithPublisherKey("definitely-not-a-key"));
    }

    [Test]
    public void Prerequisite_DownloadWithoutHash_FailsTheBuild()
    {
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            App().WithPrerequisite(p => p.WithName("Runtime").WithDownloadUrl("https://example.com/setup.exe")).Build());
    }

    [Test]
    public async Task Manifest_Validate_EnforcesTheHttpsRule()
    {
        var manifest = new InstellaManifest
        {
            AppName = "App", AppId = "com.example.app", Version = new Version(1, 0, 0), ServerUrl = "http://updates.example.com",
        };
        Assert.ThrowsExactly<InvalidManifestException>(manifest.Validate);
        await Assert.That(() => (manifest with { AllowInsecureServer = true }).Validate()).ThrowsNothing();
    }
}

public class PrerequisiteInstallerTests
{
    private static readonly byte[] InstallerBytes = "MZ fake installer"u8.ToArray();
    private static string InstallerSha => Convert.ToHexStringLower(SHA256.HashData(InstallerBytes));

    private static (PrerequisiteInstaller Installer, List<string> Ran) Create(Prerequisite p, byte[] served, int exitCode = 0)
    {
        var (installer, ran, _) = CreateWithElevation(p, served, exitCode, canElevate: false, allowPrompt: false);
        return (installer, ran);
    }

    private static (PrerequisiteInstaller Installer, List<string> Ran, List<bool> Elevated) CreateWithElevation(
        Prerequisite p, byte[] served, int exitCode, bool canElevate, bool allowPrompt)
    {
        var ran = new List<string>();
        var elevated = new List<bool>();
        var http = new HttpClient(new FixedHandler(served));
        var installer = new PrerequisiteInstaller([p], new StubFileSystem(), http,
            run: (file, args, elevate, ct) => { ran.Add(file); elevated.Add(elevate); return Task.FromResult(exitCode); },
            isInstalled: _ => false,
            canElevate: () => canElevate)
        {
            AllowElevationPrompt = allowPrompt,
        };
        return (installer, ran, elevated);
    }

    private static Prerequisite Prereq(string? sha = null, IReadOnlyList<int>? codes = null) => new()
    {
        Name = "Runtime",
        DownloadUrl = "https://example.com/dl/setup.exe",
        Sha256 = sha ?? InstallerSha,
        SuccessExitCodes = codes ?? [0, 3010],
    };

    [Test]
    public async Task MatchingHash_RunsTheInstaller()
    {
        var (installer, ran) = Create(Prereq(), InstallerBytes);
        var result = await installer.InstallAsync(Prereq(), null, CancellationToken.None);
        await Assert.That(ran).Count().IsEqualTo(1);
        await Assert.That(Path.GetFileName(ran[0])).IsEqualTo("setup.exe");
        await Assert.That(result.RebootRequired).IsFalse();
    }

    [Test]
    public async Task WrongHash_IsNeverExecuted()
    {
        var tampered = InstallerBytes.Append((byte)0).ToArray();
        var (installer, ran) = Create(Prereq(), tampered);
        await Assert.ThrowsExactlyAsync<PrerequisiteIntegrityException>(() => installer.InstallAsync(Prereq(), null, CancellationToken.None));
        await Assert.That(ran).IsEmpty();
    }

    [Test]
    public async Task DownloadWithoutHash_IsRefused()
    {
        var p = new Prerequisite { Name = "Runtime", DownloadUrl = "https://example.com/setup.exe" };
        var (installer, ran) = Create(p, InstallerBytes);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => installer.InstallAsync(p, null, CancellationToken.None));
        await Assert.That(ran).IsEmpty();
    }

    [Test]
    public async Task Exit3010_MeansSuccessWithReboot()
    {
        var (installer, _) = Create(Prereq(), InstallerBytes, exitCode: 3010);
        var result = await installer.InstallAsync(Prereq(), null, CancellationToken.None);
        await Assert.That(result.RebootRequired).IsTrue();
    }

    [Test]
    public async Task UnlistedExitCode_Fails()
    {
        var (installer, _) = Create(Prereq(), InstallerBytes, exitCode: 1603);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => installer.InstallAsync(Prereq(), null, CancellationToken.None));
    }

    [Test]
    public async Task RequiresElevation_Unelevated_RunsThroughAUacPrompt()
    {
        var (installer, _, elevated) = CreateWithElevation(Prereq(), InstallerBytes, 0, canElevate: true, allowPrompt: true);
        await installer.InstallAsync(Prereq(), null, CancellationToken.None);
        await Assert.That(elevated).IsEquivalentTo(new[] { true }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task RequiresElevation_Unelevated_Silent_IsRefusedWithoutRunning()
    {
        var (installer, ran, _) = CreateWithElevation(Prereq(), InstallerBytes, 0, canElevate: true, allowPrompt: false);
        var ex = await Assert.ThrowsExactlyAsync<PrerequisiteElevationException>(() => installer.InstallAsync(Prereq(), null, CancellationToken.None));
        await Assert.That(ex!.Message).Contains("administrator rights");
        await Assert.That(ran).IsEmpty();
    }

    [Test]
    public async Task AlreadyElevated_OrNotRequired_RunsDirectly()
    {
        var (elevatedProcess, _, e1) = CreateWithElevation(Prereq(), InstallerBytes, 0, canElevate: false, allowPrompt: false);
        await elevatedProcess.InstallAsync(Prereq(), null, CancellationToken.None);
        var notRequired = new Prerequisite
        {
            Name = "Runtime", DownloadUrl = "https://example.com/dl/setup.exe", Sha256 = InstallerSha, RequiresElevation = false,
        };
        var (userLevel, _, e2) = CreateWithElevation(notRequired, InstallerBytes, 0, canElevate: true, allowPrompt: false);
        await userLevel.InstallAsync(notRequired, null, CancellationToken.None);
        await Assert.That(e1.Concat(e2)).IsEquivalentTo(new[] { false, false }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task FailedPrerequisiteStep_ExitsInstallPrereqFailed()
    {
        var prereqFailed = new ExecutionResult(false, "prerequisite 'Runtime' failed",
            [new StepExecutionRecord("prerequisites", InstallStage.Prereqs, StepOutcome.Failed, "boom")], ["cleanup warning"]);
        var otherFailed = new ExecutionResult(false, "x",
            [new StepExecutionRecord("prerequisites", InstallStage.Prereqs, StepOutcome.Succeeded),
             new StepExecutionRecord("extract-payload", InstallStage.Extract, StepOutcome.Failed, "x")], []);
        var withWarnings = otherFailed with { Warnings = ["left a file"] };

        await Assert.That(InstallFailureExit.For(prereqFailed)).IsEqualTo(InstellaExitCode.InstallPrereqFailed);
        await Assert.That(InstallFailureExit.For(otherFailed)).IsEqualTo(InstellaExitCode.InstallGeneralFailure);
        await Assert.That(InstallFailureExit.For(withWarnings)).IsEqualTo(InstellaExitCode.InstallRollbackCompletedWithWarnings);
    }

    [Test]
    public async Task CustomSuccessCodes_AreHonoured()
    {
        var p = Prereq(codes: [0, 1641]);
        var (installer, _) = Create(p, InstallerBytes, exitCode: 1641);
        await Assert.That((await installer.InstallAsync(p, null, CancellationToken.None)).RebootRequired).IsFalse();
    }

    private sealed class FixedHandler(byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
    }
}
