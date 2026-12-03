using System;
using System.IO;
using Instella.Installer.Runtime.Core.Processes;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Runners;

/// <summary>
/// After an update of a machine-wide install the updater is elevated, and a process it starts
/// directly would inherit its admin token. An elevated launcher therefore starts the app through
/// Explorer, which runs as the signed-in user, when there is an unelevated token to fall back to.
/// </summary>
public class AppLauncherTests
{
    [Test]
    public async Task Elevated_StartsTheAppThroughExplorer_ByAbsolutePath_WithoutArguments()
    {
        var psi = AppLauncher.BuildStartInfo(@"C:\Program Files\QN\QuickNotes.exe", @"C:\Program Files\QN", dropElevation: true);

        await Assert.That(psi.FileName).IsEqualTo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
        await Assert.That(Path.IsPathFullyQualified(psi.FileName) || !OperatingSystem.IsWindows()).IsTrue().Because("never a search-path lookup");
        await Assert.That(psi.ArgumentList).IsEquivalentTo(new[] { @"C:\Program Files\QN\QuickNotes.exe" }, CollectionOrdering.Matching);
        await Assert.That(psi.UseShellExecute).IsFalse();
    }

    [Test]
    [Arguments(true, (int)TokenElevationType.Full, true, DisplayName = "Elevated half of a UAC pair: through Explorer")]
    [Arguments(true, (int)TokenElevationType.Default, false, DisplayName = "UAC off or built-in Administrator: directly")]
    [Arguments(false, (int)TokenElevationType.Limited, false, DisplayName = "Not elevated: directly")]
    [Arguments(false, (int)TokenElevationType.Default, false, DisplayName = "Standard user without UAC: directly")]
    public async Task DropsElevation_OnlyWhenAnUnelevatedTokenExists(bool privileged, int elevationType, bool expected)
    {
        // With UAC off there is no unelevated token, and Explorer may not be running at all (a
        // service session or a headless build machine), where the Explorer route starts nothing.
        await Assert.That(AppLauncher.ShouldDropElevation(privileged, (TokenElevationType)elevationType)).IsEqualTo(expected);
    }

    [Test]
    public async Task TheCurrentProcessHasAReadableElevationType()
    {
        if (OperatingSystem.IsWindows())
            await Assert.That(Enum.IsDefined(TokenElevation.Current())).IsTrue();
        else
            Skip.Test("Windows tokens only");
    }

    [Test]
    public async Task NotElevated_StartsTheAppDirectly_InItsFolder()
    {
        var psi = AppLauncher.BuildStartInfo(@"C:\Users\me\QN\QuickNotes.exe", @"C:\Users\me\QN", dropElevation: false);

        await Assert.That(psi.FileName).IsEqualTo(@"C:\Users\me\QN\QuickNotes.exe");
        await Assert.That(psi.ArgumentList).IsEmpty();
        await Assert.That(psi.WorkingDirectory).IsEqualTo(@"C:\Users\me\QN");
    }
}
