using System.CommandLine;
using Instella.CLI.Commands;
using Instella.CLI.Templates;
using TUnit.Assertions.Enums;

namespace Instella.CLI.Tests;

/// <summary>
/// <c>instella ci init</c>: the workflow for each host and signing method keeps credentials out of
/// the build job, asks for OIDC only where the host issues it, and never mixes signing methods.
/// </summary>
public class CiTemplateTests
{
    private static CiOptions Options(CiHost host, CiSigning signing) => new()
    {
        Host = host,
        Signing = signing,
        AppProject = "src/QuickNotes/QuickNotes.csproj",
        InstallerProject = "src/QuickNotes.Installer/QuickNotes.Installer.csproj",
        PackageId = "com.example.quicknotes",
        ServerUrl = "https://updates.example.com",
        AppName = "QuickNotes",
    };

    public static IEnumerable<(CiHost, CiSigning)> AllCombinations() =>
        from host in Enum.GetValues<CiHost>()
        from signing in Enum.GetValues<CiSigning>()
        select (host, signing);

    [Test]
    [MethodDataSource(nameof(AllCombinations))]
    [DisplayName("$host $signing")]
    public async Task EveryWorkflow_BuildsWithoutCredentials_AndUploadsBothInstallers(CiHost host, CiSigning signing)
    {
        var yaml = CiTemplate.Generate(Options(host, signing));
        var build = yaml[yaml.IndexOf("  build:", StringComparison.Ordinal)..yaml.IndexOf("  publish:", StringComparison.Ordinal)];

        await Assert.That(yaml).DoesNotContain("\t").Because("YAML must not contain tabs");
        await Assert.That(build).DoesNotContain("secrets.").And.DoesNotContain("id-token").Because("the build job holds no credentials");
        await Assert.That(build).Contains("-p:InstellaEnabled=false -o out/online");
        await Assert.That(build.IndexOf("out/online", StringComparison.Ordinal)).IsLessThan(build.IndexOf("-o out/offline", StringComparison.Ordinal)).Because("the online installer is built before the offline one");
        await Assert.That(yaml).Contains("--installer \"out/installers/$APP_NAME-WebSetup-$VERSION$ext\"");
        await Assert.That(yaml).Contains("--offline-installer \"out/installers/$APP_NAME-Setup-$VERSION$ext\"");
        await Assert.That(yaml).Contains("secrets.INSTELLA_API_KEY");
        await Assert.That(yaml).Contains("--os windows --arch x64");
    }

    [Test]
    [Arguments(CiSigning.KmsAzure, "az keyvault key sign", "azure/login@")]
    [Arguments(CiSigning.KmsAws, "aws kms sign", "aws-actions/configure-aws-credentials@")]
    [Arguments(CiSigning.KmsGcp, "gcloud kms asymmetric-sign", "google-github-actions/auth@")]
    public async Task GitHubKms_UsesOidcInAProtectedEnvironment_AndNoKeyMaterial(CiSigning signing, string command, string login)
    {
        var yaml = CiTemplate.Generate(Options(CiHost.GitHub, signing));

        await Assert.That(yaml).Contains("id-token: write").And.Contains("environment: release");
        await Assert.That(yaml).Contains("INSTELLA_SIGN_COMMAND: " + command).And.Contains("INSTELLA_SIGNING_PUBLIC_KEY");
        await Assert.That(yaml).Contains(login);
        await Assert.That(yaml).DoesNotContain("INSTELLA_SIGNING_KEY:").And.DoesNotContain("SECRET_ACCESS_KEY").And.DoesNotContain("credentials_json");
    }

    [Test]
    public async Task GiteaKms_HasNoOidc_SoCredentialsComeFromSecrets()
    {
        var yaml = CiTemplate.Generate(Options(CiHost.Gitea, CiSigning.KmsAws));

        await Assert.That(CiTemplate.WorkflowPath(CiHost.Gitea)).IsEqualTo(".gitea/workflows/instella-release.yml");
        await Assert.That(yaml).DoesNotContain("id-token").And.DoesNotContain("environment:");
        await Assert.That(yaml).Contains("secrets.AWS_SECRET_ACCESS_KEY");
        await Assert.That(yaml).Contains("actions/upload-artifact@v3").And.Contains("actions/download-artifact@v3");
    }

    [Test]
    [Arguments(CiHost.GitHub)]
    [Arguments(CiHost.Gitea)]
    public async Task Manual_UploadsWithoutAnyKey(CiHost host)
    {
        var yaml = CiTemplate.Generate(Options(host, CiSigning.Manual));

        await Assert.That(yaml).Contains("--draft");
        await Assert.That(yaml).DoesNotContain("INSTELLA_SIGN").And.DoesNotContain("id-token").And.DoesNotContain("environment:");
        await Assert.That(CiTemplate.SetupNotes(Options(host, CiSigning.Manual))).Contains("instella publish");
    }

    [Test]
    public async Task Secret_OnGitHub_KeepsTheKeyInTheProtectedEnvironment()
    {
        var yaml = CiTemplate.Generate(Options(CiHost.GitHub, CiSigning.Secret));

        await Assert.That(yaml).Contains("INSTELLA_SIGNING_KEY: ${{ secrets.INSTELLA_SIGNING_KEY }}").And.Contains("environment: release");
        await Assert.That(yaml).DoesNotContain("id-token").And.DoesNotContain("INSTELLA_SIGN_COMMAND");
    }

    [Test]
    public async Task Draft_IsADeprecatedAliasOfManual()
    {
        await Assert.That(CiTemplate.TryParseSigning("draft", out var signing, out var deprecated)).IsTrue();
        await Assert.That((signing, deprecated)).IsEqualTo((CiSigning.Manual, true));
        await Assert.That(CiTemplate.TryParseSigning("manual", out signing, out deprecated)).IsTrue();
        await Assert.That((signing, deprecated)).IsEqualTo((CiSigning.Manual, false));
        await Assert.That(CiTemplate.Name(CiSigning.Manual)).IsEqualTo("manual");
    }

    [Test]
    public async Task Command_AcceptsDraft_WithAWarning()
    {
        var dir = Directory.CreateTempSubdirectory("instella-ci-").FullName;
        try
        {
            var exit = await Run(["ci", "init", "--host", "github", "--signing", "draft", "--app-project", "src/App/App.csproj",
                "--installer-project", "src/App.Installer/App.Installer.csproj", "--package", "com.example.app",
                "--server", "https://updates.example.com", "--output", dir]);

            await Assert.That(exit).IsEqualTo(ExitCodes.Success);
            await Assert.That(TestContext.Current!.GetErrorOutput()).Contains("--signing draft is deprecated; use --signing manual");
            await Assert.That(File.ReadAllText(Path.Combine(dir, ".github", "workflows", "instella-release.yml"))).Contains("--signing manual`").And.Contains("--draft");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    [Arguments(CiSigning.KmsAws, "StringLike 'repo:<owner>/<repo>:ref:refs/tags/v*'")]
    [Arguments(CiSigning.KmsAzure, "'repo:<owner>/<repo>:ref:refs/tags/v*'")]
    [Arguments(CiSigning.KmsGcp, "refs/tags/v*")]
    public async Task GitHubKms_WithoutAnEnvironment_TrustsTheTagRef(CiSigning signing, string subject)
    {
        var options = Options(CiHost.GitHub, signing) with { UseEnvironment = false };

        var yaml = CiTemplate.Generate(options);
        var notes = CiTemplate.SetupNotes(options);

        await Assert.That(yaml).DoesNotContain("environment: release");
        await Assert.That(yaml).Contains("id-token: write").And.Contains("--no-environment`").And.Contains("release approval on the server");
        await Assert.That(notes).Contains(subject).And.DoesNotContain("environment:release");
        await Assert.That(notes).Contains("Release approval");
    }

    [Test]
    public async Task GitHubKms_WithAnEnvironment_TrustsTheEnvironment()
    {
        var notes = CiTemplate.SetupNotes(Options(CiHost.GitHub, CiSigning.KmsAws));

        await Assert.That(notes).Contains("sub = 'repo:<owner>/<repo>:environment:release'");
    }

    [Test]
    public async Task Secret_WithoutAnEnvironment_OmitsIt_AndRecommendsTheOfflineBackupKey()
    {
        var options = Options(CiHost.GitHub, CiSigning.Secret) with { UseEnvironment = false };

        var yaml = CiTemplate.Generate(options);
        var notes = CiTemplate.SetupNotes(options);

        await Assert.That(yaml).DoesNotContain("environment: release");
        await Assert.That(yaml).Contains("INSTELLA_SIGNING_KEY: ${{ secrets.INSTELLA_SIGNING_KEY }}");
        await Assert.That(notes).Contains("offline backup key").And.Contains("WithPublisherKey twice").And.DoesNotContain("'release' environment");
    }

    [Test]
    [MethodDataSource(nameof(AllCombinations))]
    [DisplayName("$host $signing")]
    public async Task EveryWorkflow_NamesItsTier_AndTheNotesExplainReleaseApproval(CiHost host, CiSigning signing)
    {
        await Assert.That(CiTemplate.Generate(Options(host, signing))).Contains("# Tier: ");
        await Assert.That(CiTemplate.SetupNotes(Options(host, signing))).Contains("Release approval (server");
    }

    [Test]
    public async Task Command_WritesTheWorkflow_AndRefusesToOverwriteWithoutForce()
    {
        var dir = Directory.CreateTempSubdirectory("instella-ci-").FullName;
        try
        {
            string[] args = ["ci", "init", "--host", "github", "--signing", "kms-aws", "--app-project", "src/App/App.csproj",
                "--installer-project", "src/App.Installer/App.Installer.csproj", "--package", "com.example.app",
                "--server", "https://updates.example.com", "--output", dir];
            await Assert.That(await Run(args)).IsEqualTo(ExitCodes.Success);
            var path = Path.Combine(dir, ".github", "workflows", "instella-release.yml");
            await Assert.That(File.ReadAllText(path)).Contains("APP_NAME: 'App'").Because("the name defaults to the app project's");

            await Assert.That(await Run(args)).IsEqualTo(ExitCodes.Usage).Because("an existing workflow is not overwritten");
            await Assert.That(await Run([.. args, "--force"])).IsEqualTo(ExitCodes.Success);
            await Assert.That(await Run([.. args[..5], "unknown", .. args[6..], "--force"])).IsEqualTo(ExitCodes.Usage).Because("unknown signing method");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    [Arguments(CiHost.GitHub, "linux-x64")]
    [Arguments(CiHost.Gitea, "win-x64")]
    public async Task Workflow_TakesVersionAndChannelFromTheTag_AndPublishesToThatChannel(CiHost host, string rid)
    {
        var yaml = CiTemplate.Generate(Options(host, CiSigning.Manual) with { Rid = rid });
        var build = yaml[yaml.IndexOf("  build:", StringComparison.Ordinal)..yaml.IndexOf("  publish:", StringComparison.Ordinal)];
        var publish = yaml[yaml.IndexOf("  publish:", StringComparison.Ordinal)..];

        await Assert.That(yaml).Contains("tags: ['v[0-9]*']");
        await Assert.That(build).Contains("- name: Version and channel from the tag").And.Contains("id: tag");
        await Assert.That(build).Contains(rid.StartsWith("win", StringComparison.Ordinal) ? CiTemplate.TagParsePwsh[0] : CiTemplate.TagParseBash[0]);
        await Assert.That(build).Contains("version: ${{ steps.tag.outputs.version }}").And.Contains("channel: ${{ steps.tag.outputs.channel }}");
        await Assert.That(publish).Contains("VERSION: ${{ needs.build.outputs.version }}").And.Contains("CHANNEL: ${{ needs.build.outputs.channel }}");
        await Assert.That(publish).Contains("--channel \"$CHANNEL\"").And.DoesNotContain("GITHUB_REF_NAME").Because("the publish job does not parse the tag again");
        await Assert.That(build).Contains("out/online/QuickNotes.Installer").And.DoesNotContain("*.Installer").Because("the installer is found by its assembly name");
        await Assert.That(yaml.Contains("include-hidden-files: true", StringComparison.Ordinal)).IsEqualTo(host == CiHost.GitHub).Because("upload-artifact v4 leaves out dot-files unless asked; Gitea's v3 keeps them");
    }

    [Test]
    public async Task Links_UseTheDocsUrlCompiledFromTheBuild()
    {
        var yaml = CiTemplate.Generate(Options(CiHost.GitHub, CiSigning.Manual));

        await Assert.That(Services.InstellaDocs.Url).StartsWith("https://").And.DoesNotEndWith("/").Because("InstellaDocsUrl assembly metadata");
        await Assert.That(yaml).Contains(Services.InstellaDocs.Page("publishing.md"));
        await Assert.That(yaml).DoesNotContain("in the Instella repository");
    }

    public static IEnumerable<(string, string?, string?)> Tags() =>
    [
        ("v1.3.0", "1.3.0", "stable"),
        ("v1.3.0-beta", "1.3.0", "beta"),
        ("v1.3.0.2-rc.1", "1.3.0.2", "rc"),
        ("v1.3", null, null),
        ("v1.3.0-Beta_1", null, null),
    ];

    [Test]
    [MethodDataSource(nameof(Tags))]
    public async Task BashTagParsing(string tag, string? version, string? channel)
    {
        var bash = FindBash();
        if (bash is null) Skip.Test("bash is not available");
        await AssertTagParsing(bash, ["-c", string.Join("\n", CiTemplate.TagParseBash)], tag, version, channel);
    }

    [Test]
    [MethodDataSource(nameof(Tags))]
    public async Task PwshTagParsing(string tag, string? version, string? channel)
    {
        var pwsh = FindOnPath(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh");
        if (pwsh is null) Skip.Test("pwsh is not available");
        await AssertTagParsing(pwsh, ["-NoProfile", "-NonInteractive", "-Command", string.Join("\n", CiTemplate.TagParsePwsh)], tag, version, channel);
    }

    private static async Task AssertTagParsing(string shell, string[] args, string tag, string? version, string? channel)
    {
        var dir = Directory.CreateTempSubdirectory("instella-tag-").FullName;
        try
        {
            var env = Path.Combine(dir, "env");
            var output = Path.Combine(dir, "output");
            File.WriteAllText(env, "");
            File.WriteAllText(output, "");
            var psi = new System.Diagnostics.ProcessStartInfo(shell) { RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["GITHUB_REF_NAME"] = tag;
            psi.Environment["GITHUB_ENV"] = env;
            psi.Environment["GITHUB_OUTPUT"] = output;
            using var process = System.Diagnostics.Process.Start(psi)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await Assert.That(process.WaitForExit(60_000)).IsTrue().Because("the snippet finished");
            var log = stdout.Result + stderr.Result;

            if (version is null)
            {
                await Assert.That(process.ExitCode).IsNotZero().Because(log);
                await Assert.That(log).Contains("::error::");
                return;
            }
            await Assert.That(process.ExitCode).IsZero().Because(log);
            await Assert.That(Lines(env)).IsEquivalentTo(new[] { $"VERSION={version}", $"CHANNEL={channel}" }, CollectionOrdering.Matching);
            await Assert.That(Lines(output)).IsEquivalentTo(new[] { $"version={version}", $"channel={channel}" }, CollectionOrdering.Matching);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        static string[] Lines(string path) =>
            File.ReadAllLines(path).Select(l => l.Trim('\uFEFF', ' ')).Where(l => l.Length > 0).ToArray();
    }

    /// <summary>Git's bash on Windows (not WSL's launcher in System32), bash on the path elsewhere.</summary>
    private static string? FindBash()
    {
        if (!OperatingSystem.IsWindows()) return FindOnPath("bash");
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"C:\Program Files" })
        {
            var candidate = Path.Combine(root, "Git", "bin", "bash.exe");
            if (File.Exists(candidate)) return candidate;
        }
        var git = FindOnPath("git.exe");
        var fromGit = git is null ? null : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(git)!, "..", "bin", "bash.exe"));
        return fromGit is not null && File.Exists(fromGit) ? fromGit : null;
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    private static Task<int> Run(string[] args) => new RootCommand { CiCommand.Create() }.Parse(args).InvokeAsync();
}
