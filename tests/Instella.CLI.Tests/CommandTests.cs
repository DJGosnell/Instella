using System.CommandLine;
using Instella.CLI.Commands;
using Instella.CLI.Templates;
using Instella.Core.Platform;
using TUnit.Assertions.Enums;

namespace Instella.CLI.Tests;

/// <summary>Parse + exit-code behaviour of the CLI commands that needs no server.</summary>
[NotInParallel("Environment")]
public class CommandTests
{
    private string _dir = null!;
    private string? _savedKeyEnv;

    [Before(Test)]
    public void SetUp()
    {
        _dir = Directory.CreateTempSubdirectory("instella-cli-").FullName;
        File.WriteAllText(Path.Combine(_dir, "app.exe"), "x");
        _savedKeyEnv = Environment.GetEnvironmentVariable("INSTELLA_SIGNING_KEY");
        Environment.SetEnvironmentVariable("INSTELLA_SIGNING_KEY", null);
    }

    [After(Test)]
    public void TearDown()
    {
        Environment.SetEnvironmentVariable("INSTELLA_SIGNING_KEY", _savedKeyEnv);
        Directory.Delete(_dir, recursive: true);
    }

    private static Task<int> Run(params string[] args)
    {
        var root = new RootCommand
        {
            InitCommand.Create(), KeysCommand.Create(), UploadCommand.Create(), ListCommand.Create(), DeleteCommand.Create(),
        };
        return root.Parse(args).InvokeAsync();
    }

    [Test]
    public async Task Init_WithASpacedName_PrintsTheRealFolder_AndNumbersItsSteps()
    {
        // "Quick Notes" creates QuickNotes.Installer, and the printed next step must name that folder.
        var exit = await Run("init", "--name", "Quick Notes", "--output", _dir);

        await Assert.That(exit).IsEqualTo(ExitCodes.Success);
        var text = TestContext.Current!.GetStandardOutput();
        await Assert.That(text).Contains("1. cd QuickNotes.Installer ");
        await Assert.That(text).Contains("2. Run 'instella keys generate --out").And.Contains(".instella");
        await Assert.That(text).Contains("3. Run 'dotnet publish");
        await Assert.That(Directory.Exists(Path.Combine(_dir, "QuickNotes.Installer"))).IsTrue();
    }

    [Test]
    public async Task Init_WithAPublisherKey_NumbersTheRemainingSteps()
    {
        await Run("init", "--name", "App", "--output", _dir, "--publisher-key", "BASE64KEY");

        // Match a step line, not any "3." substring: the temp output path printed above is random
        // (e.g. instella-cli-cwi4udp3.4ig) and can contain "3.".
        await Assert.That(TestContext.Current!.GetStandardOutput()).Contains("2. Run 'dotnet publish").And.DoesNotMatch(@"(?m)^\s*3\.\s");
    }

    [Test]
    public async Task Init_WithApp_ReferencesItRelativeToTheInstaller()
    {
        var app = Path.Combine(_dir, "src", "Notes", "Notes.csproj");

        await Run("init", "--name", "Notes", "--output", Path.Combine(_dir, "installer"), "--app", app);

        var csproj = File.ReadAllText(Path.Combine(_dir, "installer", "Notes.Installer", "Notes.Installer.csproj"));
        await Assert.That(csproj).Contains(Path.Combine("..", "..", "src", "Notes", "Notes.csproj"));
    }

    [Test]
    public async Task Upload_WithoutSigningKey_IsRefusedBeforeAnyNetworkCall()
    {
        // Port 1 on loopback: if the command tried to connect, it would fail with a server
        // error (2), not a usage error (1).
        var exit = await Run("upload", "--server", "http://127.0.0.1:1", "--api-key", "k", "--package", "p",
            "--version", "1.0.0", "--path", _dir, "--os", "windows", "--arch", "x64");
        await Assert.That(exit).IsEqualTo(ExitCodes.Usage);
    }

    [Test]
    [Arguments("Beta_1")]
    [Arguments("-rc")]
    [Arguments("abcdefghijabcdefghijabcdefghijabc")]
    public async Task Upload_AnInvalidChannel_IsRefusedWithTheRule(string channel)
    {
        // The same rule as the server, checked before any network call.
        var exit = await Run("upload", "--server", "http://127.0.0.1:1", "--api-key", "k", "--package", "p",
            "--version", "1.0.0", "--path", _dir, "--os", "windows", "--arch", "x64", "--unsigned", "--channel", channel);

        await Assert.That(exit).IsEqualTo(ExitCodes.Usage);
        await Assert.That(TestContext.Current!.GetErrorOutput()).Contains(Instella.Core.Wire.ChannelNames.Rule);
    }

    [Test]
    [Arguments("latest")]
    [Arguments("1.2-beta")]
    public async Task Delete_AnInvalidVersion_IsRefused(string version)
    {
        var exit = await Run("delete", "--server", "http://127.0.0.1:1", "--api-key", "k", "--package", "p", "--version", version, "--yes");

        await Assert.That(exit).IsEqualTo(ExitCodes.Usage);
    }

    [Test]
    public async Task Upload_PlainHttpToRemoteHost_IsRefused()
    {
        var exit = await Run("upload", "--server", "http://updates.example.com", "--api-key", "k", "--package", "p",
            "--version", "1.0.0", "--path", _dir, "--os", "windows", "--arch", "x64", "--unsigned");
        await Assert.That(exit).IsEqualTo(ExitCodes.Usage);
    }

    [Test]
    public async Task Upload_UnknownArchitecture_IsAUsageError()
    {
        var exit = await Run("upload", "--server", "http://127.0.0.1:1", "--api-key", "k", "--package", "p",
            "--version", "1.0.0", "--path", _dir, "--os", "windows", "--arch", "sparc", "--unsigned");
        await Assert.That(exit).IsEqualTo(ExitCodes.Usage);
    }

    [Test]
    public async Task Upload_InvalidTrustedKey_IsAUsageError()
    {
        var keyFile = Path.Combine(_dir, "k.pem");
        await Assert.That(await Run("keys", "generate", "--out", keyFile)).IsEqualTo(ExitCodes.Success);
        var exit = await Run("upload", "--server", "http://127.0.0.1:1", "--api-key", "k", "--package", "p",
            "--version", "1.0.0", "--path", _dir, "--os", "windows", "--arch", "x64", "--signing-key", keyFile,
            "--trusted-key", "not-a-key");
        await Assert.That(exit).IsEqualTo(ExitCodes.Usage);
    }

    [Test]
    public async Task Upload_TrustedKeyWithoutSigningKey_IsAUsageError()
    {
        using var key = Core.Trust.ReleaseKeys.Generate();
        var exit = await Run("upload", "--server", "http://127.0.0.1:1", "--api-key", "k", "--package", "p",
            "--version", "1.0.0", "--path", _dir, "--os", "windows", "--arch", "x64", "--unsigned",
            "--trusted-key", Core.Trust.ReleaseKeys.PublicKeyOf(key).PublicKey);
        await Assert.That(exit).IsEqualTo(ExitCodes.Usage);
    }

    [Test]
    public async Task TrustedKeys_AreParsedDeduplicatedAndKeyed()
    {
        using var a = Core.Trust.ReleaseKeys.Generate();
        using var b = Core.Trust.ReleaseKeys.Generate();
        var pa = Core.Trust.ReleaseKeys.PublicKeyOf(a);
        var pb = Core.Trust.ReleaseKeys.PublicKeyOf(b);

        await Assert.That(UploadCommand.TryParseTrustedKeys([], out var none)).IsTrue();
        await Assert.That(none).IsNull().Because("no flag means no rotation");
        await Assert.That(UploadCommand.TryParseTrustedKeys([pa.PublicKey, pb.PublicKey, pa.PublicKey], out var keys)).IsTrue();
        await Assert.That(keys).IsEquivalentTo(new[] { pa, pb }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task List_UnreachableServer_ExitsNonZero()
    {
        var exit = await Run("list", "packages", "--server", "http://127.0.0.1:1");
        await Assert.That(exit).IsEqualTo(ExitCodes.Server);
    }

    [Test]
    public async Task Delete_WithoutYesOnRedirectedInput_IsRefused()
    {
        if (!Console.IsInputRedirected) Skip.Test("stdin is interactive in this run");
        var exit = await Run("delete", "--server", "http://127.0.0.1:1", "--api-key", "k", "--package", "p", "--version", "1.0.0");
        await Assert.That(exit).IsEqualTo(ExitCodes.Usage);
    }

    [Test]
    public async Task Keys_GenerateThenShow_RoundTrips_AndRefusesOverwrite()
    {
        var keyFile = Path.Combine(_dir, "publisher.key.pem");
        await Assert.That(await Run("keys", "generate", "--out", keyFile)).IsEqualTo(ExitCodes.Success);
        await Assert.That(File.ReadAllText(keyFile)).Contains("BEGIN PRIVATE KEY");
        await Assert.That(await Run("keys", "show", "--key", keyFile)).IsEqualTo(ExitCodes.Success);
        await Assert.That(await Run("keys", "generate", "--out", keyFile)).IsEqualTo(ExitCodes.Usage);
        await Assert.That(await Run("keys", "generate", "--out", keyFile, "--force")).IsEqualTo(ExitCodes.Success);
    }

    [Test]
    public async Task Keys_GenerateWithPassword_WritesEncryptedPem()
    {
        var keyFile = Path.Combine(_dir, "enc.key.pem");
        Environment.SetEnvironmentVariable("INSTELLA_TEST_KEY_PW", "s3cret");
        try
        {
            await Assert.That(await Run("keys", "generate", "--out", keyFile, "--password-env", "INSTELLA_TEST_KEY_PW")).IsEqualTo(0);
            await Assert.That(File.ReadAllText(keyFile)).Contains("ENCRYPTED PRIVATE KEY");
            await Assert.That(await Run("keys", "show", "--key", keyFile, "--password-env", "INSTELLA_TEST_KEY_PW")).IsEqualTo(0);
            await Assert.That(await Run("keys", "show", "--key", keyFile)).IsEqualTo(ExitCodes.Usage);
        }
        finally
        {
            Environment.SetEnvironmentVariable("INSTELLA_TEST_KEY_PW", null);
        }
    }

    [Test]
    [Arguments(@"C:\build\bin\Release\net10.0\win-x64\publish", TargetPlatform.Windows, Architecture.X64)]
    [Arguments("/home/ci/out/linux-arm64/publish", TargetPlatform.Linux, Architecture.ARM64)]
    [Arguments("/out/osx-arm64", TargetPlatform.MacOS, Architecture.ARM64)]
    [Arguments("/out/linux-arm", TargetPlatform.Linux, Architecture.ARM32)]
    public async Task RidDetection(string path, TargetPlatform os, Architecture arch)
    {
        var (detectedOs, detectedArch) = UploadCommand.TryDetectRidFromPath(path.Replace('\\', Path.DirectorySeparatorChar));
        await Assert.That(detectedOs).IsEqualTo(os);
        await Assert.That(detectedArch).IsEqualTo(arch);
    }

    [Test]
    public async Task Init_Template_ReferencesThePublisherKeyAndThePackagesVersion()
    {
        await ProjectTemplate.ExtractAsync(_dir, new TemplateOptions { AppName = "Demo", PublisherKey = "BASE64KEY" });
        var program = File.ReadAllText(Path.Combine(_dir, "Demo.Installer", "Program.cs"));
        var csproj = File.ReadAllText(Path.Combine(_dir, "Demo.Installer", "Demo.Installer.csproj"));
        await Assert.That(program).Contains(".WithPublisherKey(\"BASE64KEY\")");
        await Assert.That(csproj).Contains($"Version=\"{ProjectTemplate.PackageVersion}\"");
        await Assert.That(ProjectTemplate.PackageVersion).DoesNotContain("+");
    }
}
