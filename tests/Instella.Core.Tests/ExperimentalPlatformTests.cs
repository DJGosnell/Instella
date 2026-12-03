using Instella.Core.Platform;
using Instella.Core.Platform.Linux;

namespace Instella.Core.Tests;

/// <summary>Correctness checks for the experimental platforms (Linux and macOS).</summary>
public class ExperimentalPlatformTests
{
    [Test]
    [Arguments("/opt/app/app", "\"/opt/app/app\"")]
    [Arguments("/opt/my app/app", "\"/opt/my app/app\"")]
    [Arguments("/opt/a\"b", "\"/opt/a\\\\\"b\"")]          // " -> \" -> (string escape) \\"
    [Arguments("/opt/$HOME/`x`", "\"/opt/\\\\$HOME/\\\\`x\\\\`\"")]
    [Arguments("/opt/back\\slash", "\"/opt/back\\\\\\\\slash\"")]   // one backslash becomes four
    [Arguments("/opt/100%/app", "\"/opt/100%%/app\"")]
    public async Task DesktopEntry_QuotesExecArguments(string path, string expected) =>
        await Assert.That(DesktopEntry.QuoteArgument(path)).IsEqualTo(expected);

    [Test]
    public async Task DesktopEntry_Exec_AppendsArgumentsAndFieldCode() =>
        await Assert.That(DesktopEntry.Exec("/opt/my app/app", "--start", "%f")).IsEqualTo("\"/opt/my app/app\" --start %f");

    [Test]
    public async Task DesktopEntry_EscapesNewlinesInValues() =>
        await Assert.That(DesktopEntry.EscapeString("a\nb")).IsEqualTo("a\\nb");

    [Test]
    public async Task ExternalCommand_ZeroExit_Succeeds()
    {
        var result = await ExternalCommand.RunAsync("dotnet", ["--version"], CancellationToken.None);
        await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
    }

    [Test]
    public async Task ExternalCommand_NonZeroExit_FailsWithTheToolsError()
    {
        var result = await ExternalCommand.RunAsync("dotnet", ["this-command-does-not-exist-instella"], CancellationToken.None);
        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Error).Contains("exited");
    }

    [Test]
    public async Task ExternalCommand_MissingTool_FailsNamingIt()
    {
        var result = await ExternalCommand.RunAsync("instella-no-such-tool", [], CancellationToken.None);
        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Error).Contains("instella-no-such-tool");
    }
}
