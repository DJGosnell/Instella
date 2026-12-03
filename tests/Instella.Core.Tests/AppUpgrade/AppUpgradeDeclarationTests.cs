using System.Text;
using Instella.Core.Installation;
using Instella.Core.Platform;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests.AppUpgrade;

/// <summary>
/// <c>instella-upgrade.json</c>: what a valid declaration reads as, and every declaration a reader
/// must refuse (the operation then fails and rolls back rather than skipping the app's upgrade).
/// </summary>
public class AppUpgradeDeclarationTests
{
    private static AppUpgradeDeclarationRead Parse(string json, TargetPlatform platform = TargetPlatform.Windows) =>
        AppUpgradeDeclarations.Parse(Encoding.UTF8.GetBytes(json), platform);

    private static async Task<string> Refusal(string json, TargetPlatform platform = TargetPlatform.Windows)
    {
        var read = Parse(json, platform);
        await Assert.That(read).IsAssignableTo<AppUpgradeDeclarationRead.Refused>().Because($"expected a refusal of {json}");
        var reason = ((AppUpgradeDeclarationRead.Refused)read).Reason;
        await Assert.That(reason).StartsWith("instella-upgrade.json ").Because("the message names the file");
        return reason;
    }

    [Test]
    public async Task AFullDeclaration_ReadsEveryField()
    {
        var read = Parse("""
            {
              "contractVersion": 1,
              "program": "tools/App.Upgrade.exe",
              "arguments": ["--verbose", "a b"],
              "timeoutMinutes": 90,
              "handlesUninstall": true
            }
            """);

        var valid = (AppUpgradeDeclarationRead.Valid)read;
        using (Assert.Multiple())
        {
            await Assert.That(valid.ProgramRelativePath).IsEqualTo("tools/App.Upgrade.exe");
            await Assert.That(valid.Declaration.ContractVersion).IsEqualTo(1);
            await Assert.That(valid.Declaration.Program).IsEqualTo("tools/App.Upgrade.exe");
            await Assert.That(valid.Declaration.Arguments).IsEquivalentTo(new[] { "--verbose", "a b" }, CollectionOrdering.Matching);
            await Assert.That(valid.Declaration.TimeoutMinutes).IsEqualTo(90);
            await Assert.That(valid.Declaration.HandlesUninstall).IsTrue();
        }
    }

    [Test]
    public async Task OptionalFields_TakeTheirDefaults()
    {
        var valid = (AppUpgradeDeclarationRead.Valid)Parse("""{"contractVersion":1,"program":"App.Upgrade"}""");
        using (Assert.Multiple())
        {
            await Assert.That(valid.Declaration.Arguments).IsEmpty();
            await Assert.That(valid.Declaration.TimeoutMinutes).IsEqualTo(30);
            await Assert.That(valid.Declaration.HandlesUninstall).IsFalse();
        }
    }

    [Test]
    public async Task UnknownFields_CommentsAndTrailingCommas_AreAccepted()
    {
        var read = Parse("""
            {
              // written by a later SDK
              "contractVersion": 1,
              "program": "App.Upgrade.exe",
              "somethingNew": { "x": 1 },
            }
            """);
        await Assert.That(read).IsAssignableTo<AppUpgradeDeclarationRead.Valid>();
    }

    [Test]
    [Arguments("App.Upgrade", TargetPlatform.Windows, "App.Upgrade.exe")]
    [Arguments("App.Upgrade.exe", TargetPlatform.Windows, "App.Upgrade.exe")]
    [Arguments("App.Upgrade.EXE", TargetPlatform.Windows, "App.Upgrade.EXE")]
    [Arguments("App.Upgrade", TargetPlatform.Linux, "App.Upgrade")]
    [Arguments("App.Upgrade.exe", TargetPlatform.Linux, "App.Upgrade")]
    [Arguments("App.Upgrade.exe", TargetPlatform.MacOS, "App.Upgrade")]
    [Arguments(@"tools\App.Upgrade", TargetPlatform.Windows, "tools/App.Upgrade.exe")]
    public async Task TheProgramName_FollowsThePlatform(string program, TargetPlatform platform, string expected)
    {
        var valid = (AppUpgradeDeclarationRead.Valid)Parse($$"""{"contractVersion":1,"program":{{System.Text.Json.JsonSerializer.Serialize(program)}}}""", platform);
        await Assert.That(valid.ProgramRelativePath).IsEqualTo(expected);
    }

    [Test]
    public async Task NotJson_IsRefused() => await Assert.That(await Refusal("not json")).Contains("is not valid");

    [Test]
    public async Task AnArray_IsRefused() => await Assert.That(await Refusal("[1,2]")).Contains("is not valid");

    [Test]
    public async Task Null_IsRefused() => await Assert.That(await Refusal("null")).Contains("is not a JSON object");

    [Test]
    public async Task AFieldOfTheWrongType_IsRefused() =>
        await Assert.That(await Refusal("""{"contractVersion":1,"program":"a","timeoutMinutes":"soon"}""")).Contains("is not valid");

    [Test]
    public async Task AMissingContractVersion_IsRefused() =>
        await Assert.That(await Refusal("""{"program":"App.Upgrade"}""")).Contains("has no contractVersion");

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    public async Task AContractVersionBelowOne_IsRefused(int version) =>
        await Assert.That(await Refusal($$"""{"contractVersion":{{version}},"program":"App.Upgrade"}""")).Contains("does not exist");

    [Test]
    public async Task ANewerContractVersion_IsRefused_AndPointsAtTheLatestInstaller()
    {
        var reason = await Refusal("""{"contractVersion":2,"program":"App.Upgrade"}""");
        await Assert.That(reason).Contains("contract version 2").And.Contains("supports up to 1").And.Contains("latest installer");
    }

    [Test]
    [Arguments("""{"contractVersion":1}""", "names no program")]
    [Arguments("""{"contractVersion":1,"program":""}""", "names no program")]
    [Arguments("""{"contractVersion":1,"program":"   "}""", "names no program")]
    [Arguments("""{"contractVersion":1,"program":"C:\\tools\\up.exe"}""", "is absolute")]
    [Arguments("""{"contractVersion":1,"program":"/usr/bin/up"}""", "is absolute")]
    [Arguments("""{"contractVersion":1,"program":"../up.exe"}""", "illegal segment")]
    [Arguments("""{"contractVersion":1,"program":"tools/../../up.exe"}""", "illegal segment")]
    [Arguments("""{"contractVersion":1,"program":".instella/up.exe"}""", "belongs to Instella")]
    [Arguments("""{"contractVersion":1,"program":"instella.exe"}""", "belongs to Instella")]
    [Arguments("""{"contractVersion":1,"program":"instella"}""", "belongs to Instella")]
    [Arguments("""{"contractVersion":1,"program":".instella-manifest.json"}""", "belongs to Instella")]
    public async Task AnUnusableProgram_IsRefused(string json, string expected) =>
        await Assert.That(await Refusal(json)).Contains(expected);

    [Test]
    public async Task AProgramThatIsOnlyAnExeExtension_IsRefusedWhereTheExtensionIsDropped() =>
        await Assert.That(await Refusal("""{"contractVersion":1,"program":"tools/.exe"}""", TargetPlatform.Linux)).Contains("not a usable file name");

    [Test]
    public async Task ANullArgument_IsRefused() =>
        await Assert.That(await Refusal("""{"contractVersion":1,"program":"a","arguments":["x",null]}""")).Contains("null entry");

    [Test]
    public async Task AnArgumentWithNul_IsRefused() =>
        await Assert.That(await Refusal("""{"contractVersion":1,"program":"a","arguments":["x\u0000y"]}""")).Contains("NUL");

    [Test]
    [Arguments(0)]
    [Arguments(1441)]
    [Arguments(-5)]
    public async Task ATimeoutOutOfRange_IsRefused(int minutes) =>
        await Assert.That(await Refusal($$"""{"contractVersion":1,"program":"a","timeoutMinutes":{{minutes}}}""")).Contains("from 1 to 1440");

    [Test]
    [Arguments(1)]
    [Arguments(1440)]
    public async Task TheTimeoutLimits_AreAccepted(int minutes) =>
        await Assert.That(((AppUpgradeDeclarationRead.Valid)Parse($$"""{"contractVersion":1,"program":"a","timeoutMinutes":{{minutes}}}""")).Declaration.TimeoutMinutes).IsEqualTo(minutes);

    [Test]
    public async Task ReadAsync_WithoutAFile_IsAbsent()
    {
        var root = Directory.CreateTempSubdirectory("instella-decl-").FullName;
        try
        {
            var read = await AppUpgradeDeclarations.ReadAsync(Instella.Core.FileSystem.RealFileSystem.Instance, root, TargetPlatform.Windows, CancellationToken.None);
            await Assert.That(read).IsAssignableTo<AppUpgradeDeclarationRead.Absent>();

            await File.WriteAllTextAsync(Path.Combine(root, "instella-upgrade.json"), """{"contractVersion":1,"program":"App.Upgrade"}""");
            read = await AppUpgradeDeclarations.ReadAsync(Instella.Core.FileSystem.RealFileSystem.Instance, root, TargetPlatform.Windows, CancellationToken.None);
            await Assert.That(((AppUpgradeDeclarationRead.Valid)read).ProgramRelativePath).IsEqualTo("App.Upgrade.exe");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
