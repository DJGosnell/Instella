using Instella.Core.Installation;
using TUnit.Assertions.Enums;

namespace Instella.Sdk.Tests;

/// <summary>
/// <see cref="AppUpgradeContext.RemoveAppData"/>: read from INSTELLA_UNINSTALL_REMOVE_DATA by
/// <see cref="InstellaUpgrade"/>, true only for an uninstall with the value 1; the arguments are unchanged.
/// </summary>
[NotInParallel("Environment")]
public class UninstallDataChoiceTests
{
    private string? _saved;

    [Before(Test)]
    public void SetUp() => _saved = Environment.GetEnvironmentVariable(AppUpgradeContext.RemoveAppDataVariable);

    [After(Test)]
    public void TearDown() => Environment.SetEnvironmentVariable(AppUpgradeContext.RemoveAppDataVariable, _saved);

    private static AppUpgradeContext Context(AppUpgradeMode mode) => new()
    {
        Mode = mode,
        FromVersion = new Version(1, 0),
        ToVersion = mode == AppUpgradeMode.Uninstall ? null : new Version(2, 0),
        Scope = AppUpgradeScope.PerUser,
        InstallPath = @"C:\Apps\Example",
        AppId = "com.example.app",
    };

    private static async Task<AppUpgradeContext?> Seen(AppUpgradeMode mode, string? variable)
    {
        Environment.SetEnvironmentVariable(AppUpgradeContext.RemoveAppDataVariable, variable);
        AppUpgradeContext? seen = null;
        var exit = await InstellaUpgrade.RunAsync(Context(mode).ToArguments().ToArray(),
            (c, _, _) => { seen = c; return Task.CompletedTask; },
            (c, _) => { seen = c; return Task.CompletedTask; },
            TextWriter.Null, TextWriter.Null, CancellationToken.None);
        await Assert.That(exit).IsEqualTo(0);
        return seen;
    }

    [Test]
    [Arguments("1", true)]
    [Arguments(null, false)]
    [Arguments("0", false)]
    [Arguments("true", false)]
    public async Task Uninstall_ReadsTheVariable(string? value, bool expected)
    {
        await Assert.That((await Seen(AppUpgradeMode.Uninstall, value))!.RemoveAppData).IsEqualTo(expected);
    }

    [Test]
    [Arguments(AppUpgradeMode.FirstInstall)]
    [Arguments(AppUpgradeMode.Upgrade)]
    [Arguments(AppUpgradeMode.Repair)]
    [Arguments(AppUpgradeMode.Downgrade)]
    [Arguments(AppUpgradeMode.Update)]
    public async Task OtherModes_NeverRemoveAppData(AppUpgradeMode mode)
    {
        await Assert.That((await Seen(mode, "1"))!.RemoveAppData).IsFalse();
        var c = Context(mode);
        var set = new AppUpgradeContext
        {
            Mode = c.Mode, FromVersion = c.FromVersion, ToVersion = c.ToVersion, Scope = c.Scope,
            InstallPath = c.InstallPath, AppId = c.AppId, RemoveAppData = true,
        };
        await Assert.That(set.RemoveAppData).IsFalse().Because("true only for an uninstall");
    }

    [Test]
    public async Task ToArguments_IsUnchanged_AndTheContractStays1()
    {
        var keep = Context(AppUpgradeMode.Uninstall);
        var remove = new AppUpgradeContext
        {
            Mode = keep.Mode, FromVersion = keep.FromVersion, ToVersion = keep.ToVersion, Scope = keep.Scope,
            InstallPath = keep.InstallPath, AppId = keep.AppId, RemoveAppData = true,
        };

        await Assert.That(remove.RemoveAppData).IsTrue();
        await Assert.That(remove.ToArguments()).IsEquivalentTo(keep.ToArguments(), CollectionOrdering.Matching);
        // Read through reflection: TUnit refuses Assert.That on a constant, and the published value is the contract.
        var contract = typeof(AppUpgradeContract).GetField(nameof(AppUpgradeContract.CurrentVersion))!.GetRawConstantValue();
        await Assert.That(contract).IsEqualTo(1);
        await Assert.That(AppUpgradeContext.RemoveAppDataVariable).IsEqualTo("INSTELLA_UNINSTALL_REMOVE_DATA");
    }
}
