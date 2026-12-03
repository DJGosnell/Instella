using Instella.Core.Installation;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests.AppUpgrade;

/// <summary>
/// The launch contract, version 1: the exact arguments for every operation, and how progress
/// lines are read. Both are frozen formats (docs/compatibility.md).
/// </summary>
internal class AppUpgradeContractTests
{
    // Read through a call so the frozen values are checked at run time; asserting a constant directly is refused by the analyzer.
    private static T Frozen<T>(T value) => value;

    private const string Path = @"C:\Program Files\App";

    private static IReadOnlyList<string> Args(AppUpgradeLaunchMode mode, Version? from, Version? to,
        InstallationScope scope = InstallationScope.PerUser, params string[] extra) =>
        AppUpgradeContract.BuildArguments(new AppUpgradeLaunch(mode, from, to, scope, Path, "com.example.app"), extra);

    [Test]
    public async Task AFirstInstall_HasNoFromVersion()
    {
        await Assert.That(Args(AppUpgradeLaunchMode.FirstInstall, null, new Version(1, 2, 0))).IsEquivalentTo(new[]
        {
            "--instella-upgrade", "--contract", "1", "--mode", "first-install", "--from", "none", "--to", "1.2.0",
            "--scope", "user", "--install-path", Path, "--app-id", "com.example.app",
        }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(AppUpgradeLaunchMode.Upgrade, "1.0.0", "2.0.0", "upgrade")]
    [Arguments(AppUpgradeLaunchMode.Downgrade, "2.0.0", "1.0.0", "downgrade")]
    [Arguments(AppUpgradeLaunchMode.Repair, "1.5.0", "1.5.0", "repair")]
    [Arguments(AppUpgradeLaunchMode.Update, "1.5.0", "1.6.0", "update")]
    public async Task EveryUpgradeMode_UsesTheUpgradeSwitch(AppUpgradeLaunchMode mode, string from, string to, string name)
    {
        var args = Args(mode, Version.Parse(from), Version.Parse(to), InstallationScope.SystemWide);
        await Assert.That(args).IsEquivalentTo(new[]
        {
            "--instella-upgrade", "--contract", "1", "--mode", name, "--from", from, "--to", to,
            "--scope", "machine", "--install-path", Path, "--app-id", "com.example.app",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Uninstall_UsesTheUninstallSwitch_AndHasNoToVersion()
    {
        await Assert.That(Args(AppUpgradeLaunchMode.Uninstall, new Version(3, 1), null)).IsEquivalentTo(new[]
        {
            "--instella-uninstall", "--contract", "1", "--mode", "uninstall", "--from", "3.1.0", "--to", "none",
            "--scope", "user", "--install-path", Path, "--app-id", "com.example.app",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Versions_AreCanonical()
    {
        var args = Args(AppUpgradeLaunchMode.Upgrade, new Version(1, 2), new Version(1, 3, 0, 0));
        await Assert.That(args[6]).IsEqualTo("1.2.0");
        await Assert.That(args[8]).IsEqualTo("1.3.0");
        await Assert.That(Args(AppUpgradeLaunchMode.Upgrade, new Version(1, 2), new Version(1, 3, 0, 4))[8]).IsEqualTo("1.3.0.4");
    }

    [Test]
    public async Task DeclaredArguments_ComeLast_Unchanged()
    {
        var args = Args(AppUpgradeLaunchMode.Upgrade, new Version(1, 0), new Version(2, 0), InstallationScope.PerUser, "--verbose", "a b", "");
        await Assert.That(args.Skip(15)).IsEquivalentTo(new[] { "--verbose", "a b", "" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task EveryModeName_RoundTrips()
    {
        foreach (var mode in Enum.GetValues<AppUpgradeLaunchMode>())
        {
            await Assert.That(AppUpgradeContract.TryParseMode(AppUpgradeContract.ModeName(mode), out var parsed)).IsTrue();
            await Assert.That(parsed).IsEqualTo(mode);
        }
        await Assert.That(AppUpgradeContract.TryParseMode("Upgrade", out _)).IsFalse().Because("mode names are exact and lower case");
        await Assert.That(AppUpgradeContract.TryParseMode(null, out _)).IsFalse();
    }

    [Test]
    public async Task TheReservedExitCodes_AreFrozen()
    {
        using (Assert.Multiple())
        {
            await Assert.That(Frozen(AppUpgradeContract.ExitSuccess)).IsEqualTo(0);
            await Assert.That(Frozen(AppUpgradeContract.ExitFailed)).IsEqualTo(1);
            await Assert.That(Frozen(AppUpgradeContract.ExitRefused)).IsEqualTo(2);
            await Assert.That(Frozen(AppUpgradeContract.ExitNotUnderstood)).IsEqualTo(3);
            await Assert.That(Frozen(AppUpgradeContract.CurrentVersion)).IsEqualTo(1);
            await Assert.That(Frozen(AppUpgradeContract.DeclarationFileName)).IsEqualTo("instella-upgrade.json");
        }
    }

    [Test]
    [Arguments("Migrating table 3 of 7")]
    [Arguments("")]
    [Arguments("  ##instella progress 5 indented lines are ordinary")]
    [Arguments("##instellaprogress 5")]
    [Arguments("#instella progress 5")]
    public async Task OrdinaryLines_AreNotInstructions(string line)
    {
        await Assert.That(AppUpgradeContract.TryParseInstruction(line, out _, out var problem)).IsFalse();
        await Assert.That(problem).IsNull();
    }

    [Test]
    [Arguments("##instella progress 40 Migrating the database", 40, "Migrating the database")]
    [Arguments("##instella progress 40", 40, null)]
    [Arguments("##instella progress 100 Done ", 100, "Done")]
    [Arguments("##instella progress 0", 0, null)]
    [Arguments("##instella progress -5 x", 0, "x")]
    [Arguments("##instella progress 250 x", 100, "x")]
    [Arguments("##instella progress 12.6 x", 13, "x")]
    [Arguments("##instella  progress  7  spaced   text", 7, "spaced   text")]
    public async Task ProgressLines_AreRead(string line, int percent, string? text)
    {
        await Assert.That(AppUpgradeContract.TryParseInstruction(line, out var progress, out var problem)).IsTrue().Because(problem ?? "");
        await Assert.That(progress).IsEqualTo(new AppUpgradeProgressLine(percent, text));
    }

    [Test]
    [Arguments("##instella", "without an instruction")]
    [Arguments("##instella ", "without an instruction")]
    [Arguments("##instella progress", "percentage")]
    [Arguments("##instella progress abc text", "percentage")]
    [Arguments("##instella progress NaN", "percentage")]
    [Arguments("##instella frobnicate 3", "unknown instruction 'frobnicate'")]
    [Arguments("##instella Progress 3", "unknown instruction 'Progress'")]
    public async Task MalformedInstructions_AreProblems_NotErrors(string line, string expected)
    {
        await Assert.That(AppUpgradeContract.TryParseInstruction(line, out _, out var problem)).IsFalse();
        await Assert.That(problem).Contains(expected);
    }

    [Test]
    public async Task FormatProgress_WritesOneLineThatReadsBack()
    {
        var line = AppUpgradeContract.FormatProgress(55, "two\r\nlines\nhere");
        await Assert.That(line).IsEqualTo("##instella progress 55 two lines here");
        await Assert.That(AppUpgradeContract.TryParseInstruction(line, out var progress, out _)).IsTrue();
        await Assert.That(progress).IsEqualTo(new AppUpgradeProgressLine(55, "two lines here"));
        await Assert.That(AppUpgradeContract.FormatProgress(120, null)).IsEqualTo("##instella progress 100");
    }
}
