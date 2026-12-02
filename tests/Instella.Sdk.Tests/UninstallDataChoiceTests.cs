using Instella.Core.Installation;
using NUnit.Framework;

namespace Instella.Sdk.Tests;

/// <summary>
/// <see cref="AppUpgradeContext.RemoveAppData"/>: read from INSTELLA_UNINSTALL_REMOVE_DATA by
/// <see cref="InstellaUpgrade"/>, true only for an uninstall with the value 1; the arguments are unchanged.
/// </summary>
[TestFixture]
[NonParallelizable]
public class UninstallDataChoiceTests
{
    private string? _saved;

    [SetUp]
    public void SetUp() => _saved = Environment.GetEnvironmentVariable(AppUpgradeContext.RemoveAppDataVariable);

    [TearDown]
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
        Assert.That(exit, Is.Zero);
        return seen;
    }

    [TestCase("1", true)]
    [TestCase(null, false)]
    [TestCase("0", false)]
    [TestCase("true", false)]
    public async Task Uninstall_ReadsTheVariable(string? value, bool expected)
    {
        Assert.That((await Seen(AppUpgradeMode.Uninstall, value))!.RemoveAppData, Is.EqualTo(expected));
    }

    [TestCase(AppUpgradeMode.FirstInstall)]
    [TestCase(AppUpgradeMode.Upgrade)]
    [TestCase(AppUpgradeMode.Repair)]
    [TestCase(AppUpgradeMode.Downgrade)]
    [TestCase(AppUpgradeMode.Update)]
    public async Task OtherModes_NeverRemoveAppData(AppUpgradeMode mode)
    {
        Assert.That((await Seen(mode, "1"))!.RemoveAppData, Is.False);
        var c = Context(mode);
        var set = new AppUpgradeContext
        {
            Mode = c.Mode, FromVersion = c.FromVersion, ToVersion = c.ToVersion, Scope = c.Scope,
            InstallPath = c.InstallPath, AppId = c.AppId, RemoveAppData = true,
        };
        Assert.That(set.RemoveAppData, Is.False, "true only for an uninstall");
    }

    [Test]
    public void ToArguments_IsUnchanged_AndTheContractStays1()
    {
        var keep = Context(AppUpgradeMode.Uninstall);
        var remove = new AppUpgradeContext
        {
            Mode = keep.Mode, FromVersion = keep.FromVersion, ToVersion = keep.ToVersion, Scope = keep.Scope,
            InstallPath = keep.InstallPath, AppId = keep.AppId, RemoveAppData = true,
        };

        Assert.That(remove.RemoveAppData, Is.True);
        Assert.That(remove.ToArguments(), Is.EqualTo(keep.ToArguments()));
        Assert.That(AppUpgradeContract.CurrentVersion, Is.EqualTo(1));
        Assert.That(AppUpgradeContext.RemoveAppDataVariable, Is.EqualTo("INSTELLA_UNINSTALL_REMOVE_DATA"));
    }
}
