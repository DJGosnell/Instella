using Instella.Core.Installation;
using TUnit.Assertions.Enums;

namespace Instella.Sdk.Tests;

/// <summary>
/// The SDK side of the launch contract: <see cref="InstellaUpgrade"/> parses exactly what the
/// installer and updater pass, writes progress lines they read, and maps every ending to the
/// reserved exit codes.
/// </summary>
public class InstellaUpgradeTests
{
    private const string Path = @"C:\Program Files\Example";

    private static AppUpgradeContext Context(AppUpgradeMode mode = AppUpgradeMode.Update, string? from = "1.0.0", string? to = "2.0.0") => new()
    {
        Mode = mode,
        FromVersion = from is null ? null : Version.Parse(from),
        ToVersion = to is null ? null : Version.Parse(to),
        Scope = AppUpgradeScope.Machine,
        InstallPath = Path,
        AppId = "com.example.app",
        ExtraArguments = ["--db", "data.db"],
    };

    private static async Task<(int Exit, string Output, string Error)> Run(
        IReadOnlyList<string> args,
        Func<AppUpgradeContext, IAppUpgradeProgress, CancellationToken, Task>? upgrade = null,
        Func<AppUpgradeContext, CancellationToken, Task>? uninstall = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await InstellaUpgrade.RunAsync(args.ToArray(), upgrade ?? ((_, _, _) => Task.CompletedTask), uninstall,
            output, error, CancellationToken.None);
        return (exit, output.ToString(), error.ToString());
    }

    [Test]
    [Arguments(AppUpgradeMode.FirstInstall, null, "1.0.0")]
    [Arguments(AppUpgradeMode.Upgrade, "1.0.0", "2.0.0")]
    [Arguments(AppUpgradeMode.Repair, "1.5.0", "1.5.0")]
    [Arguments(AppUpgradeMode.Downgrade, "2.0.0", "1.0.0")]
    [Arguments(AppUpgradeMode.Update, "1.0.0", "1.1.0")]
    [Arguments(AppUpgradeMode.Uninstall, "3.0.0", null)]
    public async Task ToArguments_RoundTripsThroughTryParse(AppUpgradeMode mode, string? from, string? to)
    {
        var context = Context(mode, from, to);
        await Assert.That(InstellaUpgrade.TryParse(context.ToArguments(), out var parsed, out var error)).IsTrue().Because(error ?? string.Empty);
        using (Assert.Multiple())
        {
            await Assert.That(parsed!.Mode).IsEqualTo(mode);
            await Assert.That(parsed.FromVersion).IsEqualTo(context.FromVersion);
            await Assert.That(parsed.ToVersion).IsEqualTo(context.ToVersion);
            await Assert.That(parsed.Scope).IsEqualTo(AppUpgradeScope.Machine);
            await Assert.That(parsed.InstallPath).IsEqualTo(Path);
            await Assert.That(parsed.AppId).IsEqualTo("com.example.app");
            await Assert.That(parsed.ContractVersion).IsEqualTo(1);
            await Assert.That(parsed.ExtraArguments).IsEquivalentTo(new[] { "--db", "data.db" }, CollectionOrdering.Matching);
            await Assert.That(parsed.IsDowngrade).IsEqualTo(mode == AppUpgradeMode.Downgrade);
            await Assert.That(parsed.IsRepair).IsEqualTo(mode == AppUpgradeMode.Repair);
        }
    }

    [Test]
    public async Task WhatTheRuntimeBuilds_TheSdkParses()
    {
        // The Runtime starts the program with AppUpgradeContract.BuildArguments; the SDK must read every mode.
        foreach (var mode in Enum.GetValues<AppUpgradeLaunchMode>())
        {
            var args = AppUpgradeContract.BuildArguments(new AppUpgradeLaunch(mode,
                mode == AppUpgradeLaunchMode.FirstInstall ? null : new Version(1, 2),
                mode == AppUpgradeLaunchMode.Uninstall ? null : new Version(1, 3),
                InstallationScope.PerUser, "/opt/example", "com.example.app"), ["x"]);

            await Assert.That(InstellaUpgrade.TryParse(args, out var parsed, out var error)).IsTrue().Because($"{mode}: {error}");
            await Assert.That(parsed!.Mode.ToString()).IsEqualTo(mode.ToString()).Because("the public and internal modes line up");
            await Assert.That(parsed.Scope).IsEqualTo(AppUpgradeScope.PerUser);
            await Assert.That(parsed.ExtraArguments).IsEquivalentTo(new[] { "x" }, CollectionOrdering.Matching);
        }
    }

    [Test]
    public async Task ExtraArguments_MayRepeatContractNames()
    {
        var args = Context().ToArguments().Concat(["--mode", "fast"]).ToList();
        await Assert.That(InstellaUpgrade.TryParse(args, out var parsed, out _)).IsTrue();
        await Assert.That(parsed!.Mode).IsEqualTo(AppUpgradeMode.Update);
        await Assert.That(parsed.ExtraArguments).IsEquivalentTo(new[] { "--db", "data.db", "--mode", "fast" }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments(new[] { "--help" }, "first argument")]
    [Arguments(new[] { "--instella-upgrade", "--contract" }, "needs a value")]
    [Arguments(new[] { "--instella-upgrade", "--contract", "2", "--mode", "update" }, "newer than this Instella.Sdk supports")]
    [Arguments(new[] { "--instella-upgrade", "--contract", "x" }, "must be a contract version")]
    [Arguments(new[] { "--instella-upgrade", "--contract", "1", "--mode", "update" }, "--from is missing")]
    public async Task BadArguments_AreRefused(string[] args, string expected)
    {
        await Assert.That(InstellaUpgrade.TryParse(args, out var context, out var error)).IsFalse();
        await Assert.That(context).IsNull();
        await Assert.That(error).Contains(expected);
    }

    [Test]
    [Arguments("--mode", "sideways", "unknown --mode")]
    [Arguments("--mode", "uninstall", "does not go with")]
    [Arguments("--from", "one", "must be versions")]
    [Arguments("--scope", "everyone", "--scope must be")]
    [Arguments("--app-id", "", "must not be empty")]
    public async Task ABadValue_IsRefused(string name, string value, string expected)
    {
        var args = Context().ToArguments().ToList();
        args[args.IndexOf(name) + 1] = value;
        await Assert.That(InstellaUpgrade.TryParse(args, out _, out var error)).IsFalse();
        await Assert.That(error).Contains(expected);
    }

    [Test]
    public async Task AStartWithoutTheContract_ExitsThree_WithoutRunningTheHandler()
    {
        var ran = false;
        var (exit, _, error) = await Run([], (_, _, _) => { ran = true; return Task.CompletedTask; });
        await Assert.That(exit).IsEqualTo(3);
        await Assert.That(ran).IsFalse();
        await Assert.That(error).Contains("not meant to be started directly");
    }

    [Test]
    public async Task ANewerContract_ExitsThree()
    {
        var newer = new AppUpgradeContext
        {
            Mode = AppUpgradeMode.Update, FromVersion = new Version(1, 0), ToVersion = new Version(2, 0),
            Scope = AppUpgradeScope.PerUser, InstallPath = Path, AppId = "com.example.app", ContractVersion = 2,
        };
        var (exit, _, error) = await Run(newer.ToArguments());
        await Assert.That(exit).IsEqualTo(3);
        await Assert.That(error).Contains("update Instella.Sdk");
    }

    [Test]
    public async Task ASucceedingHandler_ExitsZero_AndProgressReaches100()
    {
        AppUpgradeContext? seen = null;
        var (exit, output, _) = await Run(Context().ToArguments(), (ctx, progress, _) =>
        {
            seen = ctx;
            progress.Report(40, "Migrating\r\norders");
            return Task.CompletedTask;
        });

        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(seen!.ToVersion).IsEqualTo(new Version(2, 0, 0));
        var lines = output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        await Assert.That(lines).IsEquivalentTo(new[] { "##instella progress 40 Migrating orders", "##instella progress 100" }, CollectionOrdering.Matching);
        foreach (var line in lines)
            await Assert.That(AppUpgradeContract.TryParseInstruction(line, out _, out _)).IsTrue().Because("the Runtime reads what the SDK writes");
    }

    [Test]
    public async Task AHandlerThatReports100_IsNotToldTwice()
    {
        var (_, output, _) = await Run(Context().ToArguments(), (_, progress, _) =>
        {
            progress.Report(100, "Done");
            return Task.CompletedTask;
        });
        await Assert.That(output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)).IsEquivalentTo(new[] { "##instella progress 100 Done" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AThrowingHandler_ExitsOne_WithTheExceptionOnStderr()
    {
        var (exit, _, error) = await Run(Context().ToArguments(), (_, _, _) => throw new InvalidOperationException("table locked"));
        await Assert.That(exit).IsEqualTo(1);
        await Assert.That(error).Contains("InvalidOperationException").And.Contains("table locked");
    }

    [Test]
    public async Task ACancelledHandler_ExitsOne()
    {
        var (exit, _, _) = await Run(Context().ToArguments(), (_, _, _) => throw new OperationCanceledException());
        await Assert.That(exit).IsEqualTo(1);
    }

    [Test]
    public async Task ARefusingHandler_ExitsTwo_WithItsMessage()
    {
        var (exit, _, error) = await Run(Context(AppUpgradeMode.Downgrade, "2.0.0", "1.0.0").ToArguments(), (ctx, _, _) =>
            throw new AppUpgradeRefusedException($"cannot go back to {ctx.ToVersion}"));
        await Assert.That(exit).IsEqualTo(2);
        await Assert.That(error.Trim()).IsEqualTo("cannot go back to 1.0.0");
    }

    [Test]
    public async Task Uninstall_RunsTheUninstallHandler_NotTheUpgrade()
    {
        var calls = new List<string>();
        var (exit, _, _) = await Run(Context(AppUpgradeMode.Uninstall, "2.0.0", null).ToArguments(),
            (_, _, _) => { calls.Add("upgrade"); return Task.CompletedTask; },
            (ctx, _) => { calls.Add($"uninstall {ctx.FromVersion}"); return Task.CompletedTask; });
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(calls).IsEquivalentTo(new[] { "uninstall 2.0.0" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Uninstall_WithoutAHandler_ExitsZero()
    {
        var (exit, output, _) = await Run(Context(AppUpgradeMode.Uninstall, "2.0.0", null).ToArguments());
        await Assert.That(exit).IsEqualTo(0);
        await Assert.That(output).Contains("no uninstall handler");
    }

    [Test]
    public async Task AFailingUninstallHandler_ExitsOne()
    {
        var (exit, _, _) = await Run(Context(AppUpgradeMode.Uninstall, "2.0.0", null).ToArguments(),
            uninstall: (_, _) => throw new IOException("in use"));
        await Assert.That(exit).IsEqualTo(1);
    }

    [Test]
    public async Task IsInstellaInvocation_LooksAtTheFirstArgumentOnly()
    {
        await Assert.That(InstellaUpgrade.IsInstellaInvocation(["--instella-upgrade"])).IsTrue();
        await Assert.That(InstellaUpgrade.IsInstellaInvocation(["--instella-uninstall"])).IsTrue();
        await Assert.That(InstellaUpgrade.IsInstellaInvocation(["x", "--instella-upgrade"])).IsFalse();
        await Assert.That(InstellaUpgrade.IsInstellaInvocation([])).IsFalse();
    }
}
