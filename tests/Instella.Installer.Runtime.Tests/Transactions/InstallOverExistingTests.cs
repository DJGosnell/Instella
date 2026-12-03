using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.FileSystem;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Manifest;
using Instella.Core.Platform;
using Instella.Core.Trust;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Core;
using Instella.Installer.Runtime.Installation;
using Instella.Installer.Runtime.Installation.Builders;
using Instella.Installer.Runtime.Installation.BuiltIn;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Testing;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Transactions;

/// <summary>
/// Running an installer over an existing installation is a transactional
/// upgrade or repair, and a failed upgrade leaves the previous version fully working.
/// </summary>
public class InstallOverExistingTests
{
    private const string AppId = "com.test.quicknotes";
    private static readonly Version V1 = new(1, 0, 0);
    private static readonly Version V2 = new(2, 0, 0);

    private string _root = null!;
    private InMemoryFileSystem _fs = null!;
    private FakePlatformServices _platform = null!;

    [Before(Test)]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "instella-over-tests", Guid.NewGuid().ToString("N"), "QuickNotes");
        _fs = new InMemoryFileSystem();
        _platform = new FakePlatformServices();
    }

    [Test]
    public async Task FirstInstall_ThenUpgrade_SwapsFilesAndDropsRemovedOnes()
    {
        var first = await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe-v1", ["old.dll"] = "old" });
        await Assert.That(first.Success).IsTrue().Because(first.Error ?? string.Empty);

        var upgrade = await InstallAsync(V2, new() { ["QuickNotes.exe"] = "exe-v2", ["lib/new.dll"] = "new" });

        await Assert.That(upgrade.Success).IsTrue().Because(upgrade.Error ?? string.Empty);
        await Assert.That(PayloadTree()).IsEquivalentTo(new Dictionary<string, string>
        {
            ["QuickNotes.exe"] = "exe-v2",
            ["lib/new.dll"] = "new",
        });
        var manifest = await ReadManifest();
        await Assert.That(manifest.Version).IsEqualTo(V2);
        await Assert.That(manifest.Files.Select(f => f.RelativePath)).IsEquivalentTo(new[] { "QuickNotes.exe", "lib/new.dll" });
        await Assert.That(_fs.DirectoryExists(Path.Combine(_root, ".instella"))).IsFalse().Because("no transaction folder is left behind");
    }

    [Test]
    public async Task UpgradeFailingInRegisterStage_LeavesPreviousVersionFullyWorking()
    {
        await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe-v1", ["lib.dll"] = "lib-v1" });
        var shortcutsBefore = _platform.Shortcuts.Count;

        var failing = StepBuilder.Create("user-register-step")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Fail("user step exploded")))
            .NoRollbackNeeded("never succeeds")
            .Build();
        var upgrade = await InstallAsync(V2, new() { ["QuickNotes.exe"] = "exe-v2", ["new.dll"] = "n" }, userSteps: [failing]);

        await Assert.That(upgrade.Success).IsFalse();
        // Files and manifest are v1 again.
        await Assert.That(PayloadTree()).IsEquivalentTo(new Dictionary<string, string>
        {
            ["QuickNotes.exe"] = "exe-v1",
            ["lib.dll"] = "lib-v1",
        });
        await Assert.That((await ReadManifest()).Version).IsEqualTo(V1);
        // Shortcuts and the ARP entry are restored, never removed.
        await Assert.That(_platform.ShortcutsRemoved).IsEmpty();
        await Assert.That(_platform.Shortcuts.Count).IsGreaterThan(shortcutsBefore).Because("the upgrade re-created the v1 shortcuts on rollback");
        await Assert.That(_platform.Shortcuts[^1].TargetPath).EndsWith("QuickNotes.exe");
        await Assert.That(_platform.UninstallEntriesRemoved).IsEmpty();
        await Assert.That(_platform.UninstallEntries[^1].DisplayVersion).IsEqualTo("1.0.0");
        await Assert.That(_platform.PathEntriesRemoved).IsEmpty();
    }

    [Test]
    public async Task UpgradeFailingInRegisterStage_RestoresOverwrittenRegistryValues()
    {
        var writes = new[] { new RegistryWriteSpec(RegistryHive.CurrentUser, @"Software\QuickNotes", "Theme", InstellaRegistryValueKind.String, _ => "v1-theme") };
        await InstallAsync(V1, new() { ["QuickNotes.exe"] = "v1" }, registry: writes);
        await Assert.That(_platform.Registry.Get(RegistryHive.CurrentUser, @"Software\QuickNotes", "Theme")).IsEqualTo("v1-theme");

        var writesV2 = new[] { new RegistryWriteSpec(RegistryHive.CurrentUser, @"Software\QuickNotes", "Theme", InstellaRegistryValueKind.String, _ => "v2-theme") };
        var failing = StepBuilder.Create("boom").InStage(InstallStage.Register).After("write-registry-specs")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Fail("boom"))).NoRollbackNeeded("fails").Build();
        await InstallAsync(V2, new() { ["QuickNotes.exe"] = "v2" }, registry: writesV2, userSteps: [failing]);

        await Assert.That(_platform.Registry.Get(RegistryHive.CurrentUser, @"Software\QuickNotes", "Theme")).IsEqualTo("v1-theme").Because("a value the previous version had is restored, not deleted");
    }

    [Test]
    public async Task Repair_KeepsTrustedKeysAnUpdateRotatedIn_ButANewerInstallerInstallsItsOwn()
    {
        var keyA = NewKey();
        var keyB = NewKey();
        await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe" }, publisherKeys: [keyA]);
        await Assert.That((await ReadManifest()).TrustedKeys).IsEquivalentTo(new[] { keyA }, CollectionOrdering.Matching);

        // An update signed by A rotated the installation to [B] (A revoked).
        var rotated = (await ReadManifest()) with { TrustedKeys = [keyB] };
        await new InstallManifestWriter(_fs).WriteAsync(_root, rotated, CancellationToken.None);

        var repair = await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe" }, publisherKeys: [keyA]);
        await Assert.That(repair.Success).IsTrue().Because(repair.Error ?? string.Empty);
        await Assert.That((await ReadManifest()).TrustedKeys).IsEquivalentTo(new[] { keyB }, CollectionOrdering.Matching).Because("an older installer must not reinstate a revoked key");

        var upgrade = await InstallAsync(V2, new() { ["QuickNotes.exe"] = "exe2" }, publisherKeys: [keyB, keyA]);
        await Assert.That(upgrade.Success).IsTrue().Because(upgrade.Error ?? string.Empty);
        await Assert.That((await ReadManifest()).TrustedKeys).IsEquivalentTo(new[] { keyB, keyA }, CollectionOrdering.Matching).Because("a newer installer carries the publisher's current keys");
    }

    [Test]
    public async Task TheDownloadToken_IsWrittenToTheInstalledManifest()
    {
        var token = "idt_" + new string('B', 43);

        var result = await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe" }, downloadToken: token);

        await Assert.That(result.Success).IsTrue().Because(result.Error ?? string.Empty);
        await Assert.That((await ReadManifest()).DownloadToken).IsEqualTo(token);
    }

    // ---- an upgrade keeps and removes integrations correctly ----

    private InstallOptions Options(bool desktop = true, bool startMenu = true, bool path = true, bool autoStart = false, bool associations = false) => new()
    {
        InstallPath = _root,
        CreateDesktopShortcut = desktop,
        CreateStartMenuShortcut = startMenu,
        AddToPath = path,
        ConfigureAutoStart = autoStart,
        RegisterFileAssociations = associations,
        Elevation = ElevationMode.PerUser,
    };

    [Test]
    public async Task UpgradeWithoutTheDesktopShortcut_RemovesIt_AndUninstallLeavesNoTrace()
    {
        var before = _platform.Snapshot();
        await Assert.That((await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe-v1" }, options: Options(autoStart: true))).Success).IsTrue();
        await Assert.That(_platform.Snapshot().Shortcuts).Contains(x => x.StartsWith("Desktop:", StringComparison.Ordinal));

        var upgrade = await InstallAsync(V2, new() { ["QuickNotes.exe"] = "exe-v2" }, options: Options(desktop: false, path: false, autoStart: false));

        await Assert.That(upgrade.Success).IsTrue().Because(upgrade.Error ?? string.Empty);
        var after = _platform.Snapshot();
        await Assert.That(after.Shortcuts).DoesNotContain(x => x.StartsWith("Desktop:", StringComparison.Ordinal)).Because("the unticked shortcut is gone");
        await Assert.That(after.Shortcuts).Contains(x => x.StartsWith("StartMenu:", StringComparison.Ordinal));
        await Assert.That(after.PathEntries).IsEmpty().Because("the dropped PATH entry is gone");
        await Assert.That(after.AutoStarts).IsEmpty().Because("the dropped auto-start is gone");

        var exit = await new UninstallModeRunner(Config(V2), new NullLog(), _platform, _fs)
            .RunAsync(new DispatchResult(DispatchKind.Mode, InstallerMode.Uninstall, _root, IsSilent: true), CancellationToken.None);
        await Assert.That(exit).IsEqualTo(InstellaExitCode.Success);
        await Assert.That(_platform.Snapshot().SameAs(before)).IsTrue().Because($"left behind: {_platform.Snapshot()}");
    }

    [Test]
    public async Task AVersionThatDropsAnAssociation_UnregistersIt()
    {
        var qnote = new FileAssociation(".qnote", "QuickNotes note", null);
        var qtext = new FileAssociation(".qtext", "QuickNotes text", null);
        await Assert.That((await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe-v1" }, options: Options(associations: true), associations: [qnote, qtext])).Success).IsTrue();
        await Assert.That(_platform.Snapshot().FileAssociations).Contains(x => x.Contains(".qnote", StringComparison.Ordinal));

        var upgrade = await InstallAsync(V2, new() { ["QuickNotes.exe"] = "exe-v2" }, options: Options(associations: true), associations: [qtext]);

        await Assert.That(upgrade.Success).IsTrue().Because(upgrade.Error ?? string.Empty);
        await Assert.That(_platform.Snapshot().FileAssociations).DoesNotContain(x => x.Contains(".qnote", StringComparison.Ordinal));
        await Assert.That(_platform.Snapshot().FileAssociations).Contains(x => x.Contains(".qtext", StringComparison.Ordinal));
        await Assert.That((await ReadManifest()).FileAssociations).IsEquivalentTo(new[] { ".qtext" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task FailedUpgrade_AfterTheRemoval_RestoresTheShortcut_PointingAtTheOldExe()
    {
        await Assert.That((await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe-v1" }, options: Options())).Success).IsTrue();
        var failing = StepBuilder.Create("boom").InStage(InstallStage.Register).After("remove-dropped-integrations")
            .Execute((_, _, _) => Task.FromResult(StepResult.Fail("boom"))).NoRollbackNeeded("never succeeds").Build();

        var upgrade = await InstallAsync(V2, new() { ["QuickNotes.exe"] = "exe-v2" }, userSteps: [failing], options: Options(desktop: false));

        await Assert.That(upgrade.Success).IsFalse();
        await Assert.That(_platform.Snapshot().Shortcuts).Contains(x => x.StartsWith("Desktop:", StringComparison.Ordinal)).Because("re-created by rollback");
        var recreated = _platform.Shortcuts.Last(s => s.Location == ShortcutLocation.Desktop);
        await Assert.That(recreated.TargetPath).IsEqualTo(Path.Combine(_root, "QuickNotes.exe"));
        await Assert.That((await ReadManifest()).Version).IsEqualTo(V1);
    }

    [Test]
    public async Task SilentUpgrade_KeepsARemovedShortcutRemoved()
    {
        var config = ((InstellaInstallerImpl)InstellaInstaller.Create().WithApp("QuickNotes", AppId, V2)
            .WithShortcuts(s => s.Desktop().StartMenu()).Build()).ConfigForTests;
        var existing = new InstalledManifest
        {
            AppName = "QuickNotes", AppId = AppId, Version = V1, InstallDirectory = _root, ExecutableName = "QuickNotes.exe",
            InstalledAt = DateTime.UtcNow, HasDesktopShortcut = false, HasStartMenuShortcut = true, Files = [],
        };

        var options = InstallModeResolver.FollowExisting(Options(), config, existing);

        await Assert.That(options.CreateDesktopShortcut).IsFalse();
        await Assert.That(options.CreateStartMenuShortcut).IsTrue();
        await Assert.That(InstallModeResolver.FollowExisting(Options(), config, null)).IsEqualTo(Options()).Because("a first install is unchanged");
    }

    private static PublisherKey NewKey()
    {
        using var key = ReleaseKeys.Generate();
        return ReleaseKeys.PublicKeyOf(key);
    }

    [Test]
    public async Task RerunningTheSameInstaller_IsARepair_ThatRestoresADeletedDll()
    {
        await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe", ["lib.dll"] = "lib" });
        await _fs.DeleteFileAsync(Path.Combine(_root, "lib.dll"), CancellationToken.None);

        var (mode, existing) = await InstallModeResolver.ResolveAsync(Config(V1), _fs, _root, default, new NullLog(), CancellationToken.None);
        await Assert.That(mode).IsEqualTo(InstallerMode.Repair);

        var repair = await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe", ["lib.dll"] = "lib" });

        await Assert.That(repair.Success).IsTrue().Because(repair.Error ?? string.Empty);
        await Assert.That(PayloadTree()["lib.dll"]).IsEqualTo("lib");
        await Assert.That(existing!.Version).IsEqualTo(V1);
    }

    [Test]
    public async Task UserFinalizeStep_SeesCommittedFiles()
    {
        string? seen = null;
        var probe = StepBuilder.Create("probe").InStage(InstallStage.Finalize)
            .Execute(async (ctx, p, ct) =>
            {
                var read = await ctx.FileSystem.ReadAllBytesAsync(Path.Combine(ctx.InstallPath, "QuickNotes.exe"), ct);
                seen = read.Success ? Encoding.UTF8.GetString(read.Value!) : null;
                return StepResult.Ok;
            })
            .NoRollbackNeeded("read-only").Build();

        var result = await InstallAsync(V1, new() { ["QuickNotes.exe"] = "exe-v1" }, userSteps: [probe]);

        await Assert.That(result.Success).IsTrue().Because(result.Error ?? string.Empty);
        await Assert.That(seen).IsEqualTo("exe-v1");
    }

    [Test]
    public async Task PointOfNoReturn_OutsideFinalize_IsABuildError_AndDefaultsToFinalize()
    {
        var defaulted = StepBuilder.Create("ponr").Execute((c, p, t) => Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("x").PointOfNoReturn("irreversible").Build();
        await Assert.That(defaulted.Stage).IsEqualTo(InstallStage.Finalize);

        Assert.ThrowsExactly<InvalidOperationException>(() => StepBuilder.Create("ponr").InStage(InstallStage.Register)
            .Execute((c, p, t) => Task.FromResult(StepResult.Ok)).NoRollbackNeeded("x").PointOfNoReturn("irreversible").Build());
    }

    [Test]
    public async Task PointOfNoReturn_IsOrderedAfterCommit()
    {
        var ponr = StepBuilder.Create("ponr").Execute((c, p, t) => Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("x").PointOfNoReturn("irreversible").Before("write-manifest").Build();

        await Assert.That(() => StepOrdering.BuildOrderedSteps(OfflineInstallRunner.BuildDefaultSteps(), [ponr]))
            .ThrowsExactly<InvalidOperationException>().Because("a point of no return can never run before the commit, even when asked to");

        var plain = StepBuilder.Create("plain").InStage(InstallStage.Finalize)
            .Execute((c, p, t) => Task.FromResult(StepResult.Ok)).NoRollbackNeeded("x").Build();
        var names = StepOrdering.BuildOrderedSteps(OfflineInstallRunner.BuildDefaultSteps(), [plain]).Select(s => s.Name).ToList();
        await Assert.That(names.IndexOf("plain")).IsGreaterThan(names.IndexOf(CommitTransactionStep.StepName));
    }

    // ---- Mode resolution table ----

    [Test]
    public async Task ModeResolution_Table()
    {
        // Empty / missing directory: first install.
        await Assert.That((await Resolve(V1)).Mode).IsEqualTo(InstallerMode.FirstInstall);

        await InstallAsync(V1, new() { ["QuickNotes.exe"] = "x" });
        await Assert.That((await Resolve(V2)).Mode).IsEqualTo(InstallerMode.Upgrade);
        await Assert.That((await Resolve(V1)).Mode).IsEqualTo(InstallerMode.Repair);

        var older = new Version(0, 9);
        var refused = await Assert.ThrowsExactlyAsync<InstallRefusedException>(() => Resolve(older));
        await Assert.That(refused!.ExitCode).IsEqualTo(InstellaExitCode.UsageInvalidArgs);
        await Assert.That((await Resolve(older, new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, _root, AllowDowngrade: true))).Mode).IsEqualTo(InstallerMode.Upgrade);

        var foreign = await Assert.ThrowsExactlyAsync<InstallRefusedException>(() => InstallModeResolver.ResolveAsync(
            Config(V2, appId: "com.other.app"), _fs, _root, default, new NullLog(), CancellationToken.None));
        await Assert.That(foreign!.ExitCode).IsEqualTo(InstellaExitCode.InstallGeneralFailure);
        await Assert.That(foreign.Message).Contains("different application");
    }

    [Test]
    public async Task Precheck_MatchesResolve_AndStepsAsideForAnInterruptedTransaction()
    {
        await Assert.That(await Precheck(V1)).IsNull().Because("nothing installed");
        await InstallAsync(V2, new() { ["QuickNotes.exe"] = "x" });

        await Assert.That(await Precheck(V2)).IsNull().Because("repair");
        var older = await Precheck(V1);
        await Assert.That(older?.ExitCode).IsEqualTo(InstellaExitCode.UsageInvalidArgs);
        await Assert.That(older!.Message).Contains("2.0.0").And.Contains("1.0.0").And.Contains("--allow-downgrade");
        await Assert.That(await Precheck(V1, new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, _root, AllowDowngrade: true))).IsNull();

        // Recovery of an interrupted update can roll the version back: leave that to ResolveAsync.
        _fs.AddFile(Path.Combine(_root, ".instella", "txn", "abc", "journal.json"), [1]);
        await Assert.That(await Precheck(V1)).IsNull();
    }

    private Task<InstallRefusedException?> Precheck(Version installerVersion, DispatchResult? dispatch = null) =>
        InstallModeResolver.PrecheckAsync(Config(installerVersion), _fs, _root,
            dispatch ?? new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, _root), CancellationToken.None);

    [Test]
    public async Task ModeResolution_NonEmptyUnmanagedDirectory_IsRefusedUnlessForced()
    {
        _fs.AddFile(Path.Combine(_root, "unrelated.txt"), [1]);

        var refused = await Assert.ThrowsExactlyAsync<InstallRefusedException>(() => Resolve(V1));
        await Assert.That(refused!.ExitCode).IsEqualTo(InstellaExitCode.InstallGeneralFailure);
        await Assert.That(refused.Message).Contains("--force");

        var forced = await Resolve(V1, new DispatchResult(DispatchKind.Mode, InstallerMode.FirstInstall, _root, Force: true));
        await Assert.That(forced.Mode).IsEqualTo(InstallerMode.FirstInstall);
    }

    // ---- helpers ----

    private Task<(InstallerMode Mode, InstalledManifest? Existing)> Resolve(Version version, DispatchResult dispatch = default) =>
        InstallModeResolver.ResolveAsync(Config(version), _fs, _root, dispatch, new NullLog(), CancellationToken.None);

    private static FrozenConfig Config(Version version, string appId = AppId)
    {
        var b = new InstallerBuilder();
        b.WithApp("QuickNotes", appId, version);
        return ((InstellaInstallerImpl)b.Build()).ConfigForTests;
    }

    /// <summary>Resolves the mode like the runners do, then runs the full built-in pipeline.</summary>
    private async Task<ExecutionResult> InstallAsync(
        Version version, Dictionary<string, string> payload,
        IReadOnlyList<StepSpec>? userSteps = null, IReadOnlyList<RegistryWriteSpec>? registry = null,
        IReadOnlyList<PublisherKey>? publisherKeys = null, InstallOptions? options = null,
        IReadOnlyList<FileAssociation>? associations = null, string? downloadToken = null)
    {
        var (mode, existing) = await InstallModeResolver.ResolveAsync(Config(version), _fs, _root, default, new NullLog(), CancellationToken.None);
        var manifest = new InstellaManifest
        {
            AppName = "QuickNotes",
            AppId = AppId,
            Version = version,
            ServerUrl = "https://updates.example.test",
            ExecutableName = "QuickNotes.exe",
            FileAssociations = associations ?? [],
            PublisherKeys = publisherKeys,
            DownloadToken = downloadToken,
        };
        var context = new InstallContext
        {
            AppName = "QuickNotes",
            AppId = AppId,
            AppVersion = version,
            InstallPath = _root,
            Mode = mode,
            Scope = InstallationScope.PerUser,
            Manifest = manifest,
            Options = options ?? new InstallOptions
            {
                InstallPath = _root,
                CreateDesktopShortcut = true,
                CreateStartMenuShortcut = true,
                AddToPath = true,
                ConfigureAutoStart = false,
                RegisterFileAssociations = false,
                Elevation = ElevationMode.PerUser,
            },
            Platform = _platform,
            FileSystem = _fs,
            Log = new NullLog(),
            PayloadArchive = Zip(payload),
            ExistingInstallation = existing,
        };

        var builtIns = new List<IInstallStepExecution>(OfflineInstallRunner.BuildDefaultSteps());
        if (registry is { Count: > 0 }) builtIns.Add(new WriteRegistrySpecsStep(registry));
        var steps = StepOrdering.BuildOrderedSteps(builtIns, userSteps ?? []);
        return await new StepExecutor(steps).ExecuteAsync(context, progress: null, CancellationToken.None);
    }

    private Dictionary<string, string> PayloadTree()
    {
        var prefix = Path.GetFullPath(_root) + Path.DirectorySeparatorChar;
        return _fs.Snapshot()
            .Where(kv => kv.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(kv => (Rel: kv.Key[prefix.Length..].Replace(Path.DirectorySeparatorChar, '/'), kv.Value))
            .Where(x => !InstellaOwnedPaths.IsOwned(x.Rel))
            .ToDictionary(x => x.Rel, x => Encoding.UTF8.GetString(x.Value), StringComparer.OrdinalIgnoreCase);
    }

    private async Task<InstalledManifest> ReadManifest() =>
        (await new InstallManifestWriter(_fs).ReadAsync(_root, CancellationToken.None))!;

    private static MemoryStream Zip(Dictionary<string, string> files)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, text) in files)
            {
                using var s = zip.CreateEntry(path).Open();
                s.Write(Encoding.UTF8.GetBytes(text));
            }
        }
        ms.Position = 0;
        return ms;
    }

    private sealed class NullLog : IInstellaLogger
    {
        public void Trace(string message) { }
        public void Debug(string message) { }
        public void Info(string message) { }
        public void Warn(string message) { }
        public void Error(string message, Exception? exception = null) { }
        public IDisposable Scope(string segment) => new MemoryStream();
        public bool IsEnabled(InstellaLogLevel level) => false;
    }
}
