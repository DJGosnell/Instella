using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Platform.Windows;
using Instella.Core.Trust;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Runners;
using TUnit.Core.Enums;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Runners;

/// <summary>The handoff to another version's installer, outside the server round trip (see the contract tests).</summary>
public class InstallerHandoffTests
{
    private const string Key = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEk1bD9U9E2vGf7yQ9bVtSb1bq0mDk3jd1Vb6P4Jk1Yv0w5Zb1Y1y3Kp0vM1h0q4bqF1pXcLZr3Q2Q3y0nJk9y4A==";

    [Test]
    public async Task NewerVersionPrompt_WithoutServerOrPublisherKey_FailsTheBuild()
    {
        var noServer = Assert.ThrowsExactly<InvalidOperationException>(() =>
            InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).WithNewerVersionPrompt().Build());
        await Assert.That(noServer!.Message).Contains("WithNewerVersionPrompt() needs WithServer");

        var unsigned = Assert.ThrowsExactly<InvalidOperationException>(() =>
            InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0))
                .WithServer("https://updates.example.com").AllowUnsignedUpdates().WithNewerVersionPrompt().Build());
        await Assert.That(unsigned!.Message).Contains("WithPublisherKey");
    }

    [Test]
    public async Task VersionSelection_WithoutServerOrPublisherKey_FailsTheBuild()
    {
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() =>
            InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).WithVersionSelection().Build());
        await Assert.That(ex!.Message).Contains("WithVersionSelection() needs WithServer");
    }

    [Test]
    public async Task HandoffAndSelectionFlags_AreReserved_SoTheStrictParserAcceptsThem()
    {
        string[] args = [InstallerHandoff.NoNewerCheckFlag, VersionSelection.ListFlag, VersionSelection.ChooseFlag,
            VersionSelection.AppVersionFlag, "1.2.0"];
        foreach (var flag in args.Where(a => a.StartsWith("--", StringComparison.Ordinal)))
            await Assert.That(ReservedCliFlags.All).Contains(flag);
        await Assert.That(() => CliArgParser.Parse(args, [], strict: true)).ThrowsNothing();
    }

    [Test]
    public async Task ServiceUpdateFlag_IsReserved()
    {
        await Assert.That(ReservedCliFlags.All).Contains("--service-update");
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).AddCliFlag<bool>("service-update").Build());
    }

    [Test]
    public async Task HandedOverInstaller_GetsTheArgumentsWithoutTheSelectionFlags()
    {
        string[] args = ["--silent", "--app-version", "1.2.0", "--channel", "beta", "--path", @"C:\x",
            "--list-versions", "--choose-version", "--app-version=latest", "--channel=beta", "--accept-license"];
        await Assert.That(VersionSelection.WithoutSelectionFlags(args)).IsEquivalentTo(new[] { "--silent", "--path", @"C:\x", "--accept-license" }, CollectionOrdering.Matching);
    }

    [Test, RunOn(OS.Windows), SupportedOSPlatform("windows")]
    public async Task Run_ForwardsTheArguments_AddsNoNewerCheck_AndReturnsTheExitCode()
    {
        // The script exits 7 only when it got the forwarded arguments followed by exactly one
        // --no-newer-check; getting 7 back also proves it was waited for.
        var dir = Directory.CreateTempSubdirectory("instella-handoff-").FullName;
        var script = Path.Combine(dir, "setup.cmd");
        File.WriteAllText(script,
            "@if \"%~1\"==\"--path\" if \"%~2\"==\"C:\\x\" if \"%~3\"==\"--no-newer-check\" if \"%~4\"==\"\" exit /b 7\r\n" +
            "@exit /b 3\r\n");

        var exit = await InstallerHandoff.RunAsync(script, ["--path", @"C:\x", "--no-newer-check"], CancellationToken.None);
        Directory.Delete(dir, recursive: true);

        await Assert.That(exit).IsEqualTo(7);
    }

    // ---- the verified file can't be swapped before it runs ----

    [Test]
    public async Task Download_HoldsTheFile_SoNoWriterCanOpenIt_UntilDisposed()
    {
        var bytes = "online installer 2"u8.ToArray();
        await using var file = await Download(bytes, new FakeReader());

        await Assert.That(() => new FileStream(file.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite).Dispose())
            .ThrowsExactly<IOException>().Because("a writer is refused while the verified file is held");
        await Assert.That(File.ReadAllBytes(file.Path)).IsEquivalentTo(bytes, CollectionOrdering.Matching).Because("readers (and the loader) are not");

        await file.DisposeAsync();
        await using (new FileStream(file.Path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) { }
    }

    // ---- the handed-over installer must have the same Authenticode signer ----

    [Test]
    public async Task Signer_SelfUnsigned_SkipsTheCheck()
    {
        var reader = new FakeReader { ["self"] = new(false, null, -1), ["other"] = new(false, null, -1) };
        await using var file = await Download("x"u8.ToArray(), reader);
        await Assert.That(File.Exists(file.Path)).IsTrue();
    }

    [Test]
    public async Task Signer_SameSubject_IsAccepted()
    {
        var reader = new FakeReader { ["self"] = new(true, "CN=Acme", 0), ["other"] = new(true, "CN=Acme", 0) };
        await using var file = await Download("x"u8.ToArray(), reader);
        await Assert.That(File.Exists(file.Path)).IsTrue();
    }

    [Test]
    [Arguments(false, null)]
    [Arguments(true, "CN=Mallory")]
    public async Task Signer_UnsignedOrAnotherSubject_IsRefused_AndTheFileDeleted(bool otherValid, string? otherSubject)
    {
        var reader = new FakeReader { ["self"] = new(true, "CN=Acme", 0), ["other"] = new(otherValid, otherSubject, otherValid ? 0 : -2146762496) };
        string? path = null;
        reader.OnRead = p => { if (!p.EndsWith("self", StringComparison.Ordinal)) path = p; };

        var ex = await Assert.ThrowsExactlyAsync<InstallerSignerMismatchException>(() => Download("x"u8.ToArray(), reader));

        await Assert.That(ex!.Message).IsEqualTo("the downloaded installer is not signed by CN=Acme");
        await Assert.That(path).IsNotNull();
        await Assert.That(File.Exists(path!)).IsFalse().Because("the refused installer is deleted");
    }

    private static readonly string RealKey = ReleaseKeys.PublicKeyOf(ReleaseKeys.Generate()).PublicKey;

    private static async Task<VerifiedInstallerFile> Download(byte[] bytes, FakeReader reader)
    {
        var config = ((InstellaInstallerImpl)InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0))
            .WithServer("https://updates.example.com").WithPublisherKey(RealKey).WithNewerVersionPrompt().Build()).ConfigForTests;
        var verified = new VerifiedInstaller(new Version(2, 0),
            new ReleaseInstaller("online", "App-WebSetup-2.0.0.exe", bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes))));
        using var http = new HttpClient(new BytesHandler(bytes));
        return await InstallerHandoff.DownloadAsync(config, http, verified, CancellationToken.None, reader, selfPath: "self");
    }

    /// <summary>Answers "self" and "other" (any other path) from a table.</summary>
    private sealed class FakeReader : IAuthenticodeReader
    {
        private readonly Dictionary<string, AuthenticodeInfo> _table = new() { ["self"] = new(false, null, -1), ["other"] = new(false, null, -1) };
        public Action<string>? OnRead { get; set; }
        public AuthenticodeInfo this[string key] { set => _table[key] = value; }

        public AuthenticodeInfo Read(string path)
        {
            OnRead?.Invoke(path);
            return _table[path == "self" ? "self" : "other"];
        }
    }

    private sealed class BytesHandler(byte[] bytes) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}
