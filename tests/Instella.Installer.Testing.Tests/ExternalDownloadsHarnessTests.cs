using System.Security.Cryptography;
using System.Text;
using Instella.Core.Installation;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Testing;
using NUnit.Framework;

namespace Instella.Installer.Testing.Tests;

/// <summary>The harness answers external-file downloads from memory and fails an unanswered one.</summary>
[TestFixture]
public class ExternalDownloadsHarnessTests
{
    private const string Url = "https://downloads.example.test/llm.gguf";
    private static readonly byte[] Model = Encoding.UTF8.GetBytes("model");

    private static InstellaTestHarness Harness(string installPath) => InstellaTestHarness.Create()
        .WithInstaller(InstellaInstaller.Create().WithApp("App", "com.app", new Version(1, 0)).WithExecutableName("App.exe")
            .WithElevation(ElevationMode.PerUser).Build())
        .WithPayload(new Dictionary<string, string>
        {
            ["App.exe"] = "app",
            ["instella-external.json"] = $$"""
                {"contractVersion":1,"files":[{"url":"{{Url}}","sha256":"{{Convert.ToHexStringLower(SHA256.HashData(Model))}}",
                 "size":{{Model.Length}},"folder":"LocalAppData","path":"Corp/llm.gguf"}]}
                """,
        })
        .Build();

    private static string NewPath() => Path.Combine(Path.GetTempPath(), "instella-harness-ext", Guid.NewGuid().ToString("N"), "App");

    [Test]
    public async Task AnAnsweredDownload_IsPlaced_AndRecorded()
    {
        var path = NewPath();
        await using var h = Harness(path);
        h.AnswerDownload(Url, DownloadAnswer.Bytes(Model));

        Assert.That(await h.RunFullWithArgsAsync(["--install", "--silent", "--path", path]), Is.Zero);

        var placed = Path.Combine(h.KnownFolderPath(KnownFolder.LocalAppData), "Corp", "llm.gguf");
        Assert.That(h.FileSystem.Exists(placed), Is.True);
        Assert.That(h.Downloads.Single().AbsoluteUri, Is.EqualTo(Url));
    }

    [Test]
    public async Task AnUnansweredDownload_FailsTheInstall()
    {
        var path = NewPath();
        await using var h = Harness(path);

        Assert.That(await h.RunFullWithArgsAsync(["--install", "--silent", "--path", path]),
            Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
        Assert.That(h.LogSink.Entries.Select(e => e.Message), Has.Some.Contains("no answer for"));
    }

    [Test]
    public async Task AStall_FailsAfterTheStallTimeout()
    {
        var path = NewPath();
        await using var h = Harness(path);
        h.AnswerDownload(Url, DownloadAnswer.Stall());
        h.DownloadStallTimeout = TimeSpan.FromMilliseconds(50);

        Assert.That(await h.RunFullWithArgsAsync(["--install", "--silent", "--path", path]),
            Is.EqualTo((int)InstellaExitCode.InstallGeneralFailure));
        Assert.That(h.LogSink.Entries.Select(e => e.Message), Has.Some.Contains("no data arrived"));
    }
}
