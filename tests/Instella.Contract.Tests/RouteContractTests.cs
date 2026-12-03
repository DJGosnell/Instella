using Instella.Core.Platform;
using Instella.Core.Wire;

namespace Instella.Contract.Tests;

/// <summary>
/// One test per <see cref="ApiRoutes"/> builder: the URL a client builds must be matched
/// by the server's routing, to the intended action, with the intended parameter values.
/// This catches template drift without running full flows.
/// </summary>
public class RouteContractTests
{
    private static readonly Uri Server = new("https://updates.example.com/base/");
    private static ContractServer _server = null!;

    [Before(Class)]
    public static void SetUp()
    {
        _server = new ContractServer();
        _ = _server.Server; // start the host so the endpoint data source is populated
    }

    [After(Class)]
    public static void TearDown() => _server.Dispose();

    private static readonly Version V1 = new(1, 2, 0);
    private static readonly Version V2 = new(1, 3, 0);
    private static readonly Guid Session = Guid.Parse("7f3c2b1a-0000-4000-8000-000000000001");

    public static IEnumerable<Func<(string Method, Uri Uri, string Action, (string Key, string Value)[] Values)>> Cases()
    {
        yield return Case("GET", ApiRoutes.ForCheckUpdate(Server, "com.x.app", V1, TargetPlatform.Windows, Architecture.ARM32, "beta"),
            "CheckUpdate");
        yield return Case("GET", ApiRoutes.ForRelease(Server, "com.x.app", V2, TargetPlatform.Windows, Architecture.X64),
            "GetRelease", ("packageId", "com.x.app"), ("version", "1.3.0"), ("os", "windows"), ("arch", "x64"));
        yield return Case("GET", ApiRoutes.ForDownloadBuild(Server, "com.x.app", V2, TargetPlatform.Windows, Architecture.X64),
            "DownloadBuild", ("packageId", "com.x.app"), ("version", "1.3.0"), ("os", "windows"), ("arch", "x64"));
        yield return Case("GET", ApiRoutes.ForDownloadFile(Server, "com.x.app", V2, TargetPlatform.Linux, Architecture.ARM64, "sub dir/My App.dll"),
            "DownloadFile", ("os", "linux"), ("arch", "arm64"), ("path", "sub dir/My App.dll"));
        yield return Case("GET", ApiRoutes.ForPatch(Server, "com.x.app", V1, V2, TargetPlatform.MacOS, Architecture.X86),
            "DownloadPatch", ("fromVersion", "1.2.0"), ("toVersion", "1.3.0"), ("os", "macos"), ("arch", "x86"));
        yield return Case("GET", ApiRoutes.ForPatchManifest(Server, "com.x.app", V1, V2, TargetPlatform.Windows, Architecture.X64),
            "GetPatchManifest", ("fromVersion", "1.2.0"), ("toVersion", "1.3.0"));
        yield return Case("GET", ApiRoutes.ForPackages(Server), "GetPackages");
        yield return Case("GET", ApiRoutes.ForPackage(Server, "com.x.app"), "GetPackage", ("packageId", "com.x.app"));
        yield return Case("GET", ApiRoutes.ForPackageVersions(Server, "com.x.app"), "GetVersions", ("packageId", "com.x.app"));
        yield return Case("DELETE", ApiRoutes.ForPackageVersion(Server, "com.x.app", "1.3.0"), "DeleteVersion", ("version", "1.3.0"));
        yield return Case("PUT", ApiRoutes.ForPackageVersion(Server, "com.x.app", "1.3.0"), "UpdateVersion", ("version", "1.3.0"));
        yield return Case("POST", ApiRoutes.ForUploadStart(Server), "StartUpload");
        yield return Case("POST", ApiRoutes.ForUploadFile(Server, Session, "a/b.dll", new string('0', 64)), "UploadFile",
            ("sessionId", Session.ToString("D")));
        yield return Case("POST", ApiRoutes.ForUploadComplete(Server, Session), "CompleteUpload", ("sessionId", Session.ToString("D")));
        yield return Case("DELETE", ApiRoutes.ForUploadCancel(Server, Session), "CancelUpload", ("sessionId", Session.ToString("D")));
        yield return Case("POST", ApiRoutes.ForUploadInstaller(Server, Session, InstallerKinds.Online, "My Setup (x64).exe", new string('0', 64)),
            "UploadInstaller", ("sessionId", Session.ToString("D")));
        yield return Case("GET", ApiRoutes.ForDownloadInstaller(Server, "com.x.app", V2, TargetPlatform.Windows, Architecture.ARM64, InstallerKinds.Offline),
            "DownloadInstaller", ("version", "1.3.0"), ("os", "windows"), ("arch", "arm64"), ("kind", "offline"));
        yield return Case("GET", ApiRoutes.ForLatestInstaller(Server, "com.x.app", TargetPlatform.Linux, Architecture.X64, InstallerKinds.Online, "beta"),
            "DownloadInstaller", ("version", ApiRoutes.LatestVersion), ("os", "linux"), ("kind", "online"));
        yield return Case("GET", ApiRoutes.ForDraft(Server, "com.x.app", V2, TargetPlatform.Windows, Architecture.X64),
            "GetDraft", ("version", "1.3.0"), ("os", "windows"), ("arch", "x64"));
        yield return Case("POST", ApiRoutes.ForPublishDraft(Server, "com.x.app", V2, TargetPlatform.MacOS, Architecture.ARM64),
            "PublishDraft", ("version", "1.3.0"), ("os", "macos"), ("arch", "arm64"));
        yield return Case("GET", ApiRoutes.ForApprovals(Server, "com.x.app"), nameof(Instella.Server.Api.ApprovalsController.List), ("packageId", "com.x.app"));
        yield return Case("GET", ApiRoutes.ForApproval(Server, "com.x.app", V2, TargetPlatform.Windows, Architecture.X64),
            nameof(Instella.Server.Api.ApprovalsController.Get), ("version", "1.3.0"), ("os", "windows"), ("arch", "x64"));
        yield return Case("POST", ApiRoutes.ForApproveRelease(Server, "com.x.app", V2, TargetPlatform.Linux, Architecture.ARM64),
            nameof(Instella.Server.Api.ApprovalsController.Approve), ("version", "1.3.0"), ("os", "linux"), ("arch", "arm64"));
        yield return Case("POST", ApiRoutes.ForRejectRelease(Server, "com.x.app", V2, TargetPlatform.Windows, Architecture.X86),
            nameof(Instella.Server.Api.ApprovalsController.Reject), ("version", "1.3.0"), ("os", "windows"), ("arch", "x86"));
    }

    private static Func<(string Method, Uri Uri, string Action, (string Key, string Value)[] Values)> Case(
        string method, Uri uri, string action, params (string Key, string Value)[] values) =>
        () => (method, uri, action, values);

    [Test]
    [MethodDataSource(nameof(Cases))]
    [DisplayName("$method $action")]
    public async Task ClientUrl_IsMatchedByServerRoute(string method, Uri uri, string action, (string Key, string Value)[] values)
    {
        // Strip the client's base path: the server is hosted at the root, and the
        // builder must have kept the base path intact ahead of the prefix.
        await Assert.That(uri.AbsolutePath).StartsWith("/base/" + ApiRoutes.Prefix + "/");
        var local = new Uri("http://localhost" + uri.AbsolutePath["/base".Length..] + uri.Query);

        var match = _server.MatchRoute(method, local);

        await Assert.That(match).IsNotNull().Because($"no server route matches {method} {local}");
        await Assert.That(match!.Value.Action).IsEqualTo(action);
        foreach (var (key, value) in values)
            await Assert.That(match.Value.Values[key]?.ToString()).IsEqualTo(value).Because(key);
    }

    [Test]
    public async Task CheckUpdate_QueryCarriesCanonicalPlatformNames()
    {
        var uri = ApiRoutes.ForCheckUpdate(Server, "com.x.app", V1, TargetPlatform.MacOS, Architecture.ARM32, "stable");
        await Assert.That(uri.Query).Contains("os=macos").And.Contains("arch=arm32").And.Contains("currentVersion=1.2.0");
    }

    [Test]
    [Arguments("arm", Architecture.ARM32)]
    [Arguments("ARM32", Architecture.ARM32)]
    [Arguments("aarch64", Architecture.ARM64)]
    [Arguments("amd64", Architecture.X64)]
    [Arguments("x86", Architecture.X86)]
    public async Task PlatformStrings_AcceptAliases(string name, Architecture expected)
    {
        await Assert.That(PlatformStrings.TryParseArch(name, out var arch)).IsTrue();
        await Assert.That(arch).IsEqualTo(expected);
    }

    [Test]
    public async Task PlatformStrings_RoundTripEveryValue()
    {
        foreach (var a in Enum.GetValues<Architecture>())
        {
            await Assert.That(PlatformStrings.TryParseArch(PlatformStrings.Arch(a), out var back)).IsTrue();
            await Assert.That(back).IsEqualTo(a);
        }
        foreach (var p in Enum.GetValues<TargetPlatform>())
        {
            await Assert.That(PlatformStrings.TryParseOs(PlatformStrings.Os(p), out var back)).IsTrue();
            await Assert.That(back).IsEqualTo(p);
        }
    }
}
