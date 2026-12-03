using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Core;
using Instella.Installer.Runtime.Migrations;
using Instella.Installer.Testing;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Migrations;

/// <summary>The installed-manifest fields, path guards and Run-command parsing migrations build on.</summary>
public class MigrationFoundationTests
{
    private static string Root => Path.Combine(Path.GetTempPath(), "instella-migration-foundation", "App");

    private static InstalledManifest Manifest() => new()
    {
        AppName = "App", AppId = "com.app", Version = new Version(1, 0, 0), InstallDirectory = Root,
        ExecutableName = "App.exe", InstalledAt = DateTime.UtcNow, Files = [],
    };

    [Test]
    public async Task CompletedMigrations_AndAdoptedItems_RoundTrip()
    {
        var fs = new InMemoryFileSystem();
        var writer = new InstallManifestWriter(fs);
        await writer.WriteAsync(Root, Manifest() with
        {
            CompletedMigrations = ["a", "b"],
            AdoptedItems = [new ManifestAdoptedItem(ManifestAdoptedItem.RunValue, "ExampleApp", true, "replace-old-copy")],
        }, CancellationToken.None);

        var json = Encoding.UTF8.GetString((await fs.ReadAllBytesAsync(Path.Combine(Root, InstellaOwnedPaths.InstalledManifest), CancellationToken.None)).Value!);
        await Assert.That(json).Contains("\"completedMigrations\"").And.Contains("\"adoptedItems\"").And.Contains("\"run-value\"");

        var read = (await writer.ReadAsync(Root, CancellationToken.None))!;
        await Assert.That(read.CompletedMigrations).IsEquivalentTo(new[] { "a", "b" }, CollectionOrdering.Matching);
        await Assert.That(read.AdoptedItems).IsEquivalentTo(new[] { new ManifestAdoptedItem("run-value", "ExampleApp", true, "replace-old-copy") }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ManifestWithoutTheFields_ReadsAsNull_AndWritesNeither()
    {
        var fs = new InMemoryFileSystem();
        var writer = new InstallManifestWriter(fs);
        await writer.WriteAsync(Root, Manifest(), CancellationToken.None);
        var json = Encoding.UTF8.GetString((await fs.ReadAllBytesAsync(Path.Combine(Root, InstellaOwnedPaths.InstalledManifest), CancellationToken.None)).Value!);
        await Assert.That(json).DoesNotContain("completedMigrations").And.DoesNotContain("adoptedItems");

        var read = (await writer.ReadAsync(Root, CancellationToken.None))!;
        await Assert.That(read.CompletedMigrations).IsNull();
        await Assert.That(read.AdoptedItems).IsNull();
    }

    [Test]
    public async Task TheUpdatersWithRewrite_KeepsBothFields()
    {
        var installed = Manifest() with
        {
            CompletedMigrations = ["a"],
            AdoptedItems = [new ManifestAdoptedItem("run-value", "X", true, "a")],
        };
        // UpdaterEngine rewrites the manifest with "installed with { Version, Files, ... }".
        var updated = installed with { Version = new Version(2, 0, 0), Files = [] };
        var json = JsonSerializer.Serialize(updated, InstalledManifestJsonContext.Default.InstalledManifest);
        var back = JsonSerializer.Deserialize(json, InstalledManifestJsonContext.Default.InstalledManifest)!;
        await Assert.That(back.CompletedMigrations).IsEquivalentTo(new[] { "a" }, CollectionOrdering.Matching);
        await Assert.That(back.AdoptedItems).Count().IsEqualTo(1);
    }

    [Test]
    public async Task AnOlderReader_KeepsTheFieldsAsUnknown()
    {
        // A 0.1.0 stub does not know the fields: it keeps them in UnknownFields. Simulated by a
        // field this version does not know.
        const string json = """{"manifestVersion":4,"appName":"A","appId":"a","version":"1.0.0","installDirectory":"x","executableName":"a.exe","installedAt":"2026-01-01T00:00:00Z","files":[],"futureField":["x"]}""";
        var read = JsonSerializer.Deserialize(json, InstalledManifestJsonContext.Default.InstalledManifest)!;
        var again = JsonSerializer.Serialize(read with { Version = new Version(2, 0) }, InstalledManifestJsonContext.Default.InstalledManifest);
        await Assert.That(again).Contains("futureField");
    }

    [Test]
    public async Task PathGuards_RefuseVolumeRoots_ProtectedFolders_AndTheirAncestors()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        await Assert.That(PathGuards.RefusalFor(Path.GetPathRoot(local)!, [])).IsNotNull().Because("volume root");
        await Assert.That(PathGuards.RefusalFor(local, [])).IsNotNull().Because("protected folder");
        await Assert.That(PathGuards.RefusalFor(local + Path.DirectorySeparatorChar, [])).IsNotNull().Because("trailing separator");
        await Assert.That(PathGuards.RefusalFor(Path.GetDirectoryName(local)!, [])).IsNotNull().Because("ancestor");
        await Assert.That(PathGuards.RefusalFor(Path.Combine(local, "ExampleApp"), [])).IsNull().Because("a child is allowed");
    }

    [Test]
    public async Task PathGuards_HonourExtraProtectedFolders()
    {
        var extra = Path.Combine(Path.GetTempPath(), "guards-extra", "Protected");
        await Assert.That(PathGuards.RefusalFor(extra, [extra])).IsNotNull();
        await Assert.That(PathGuards.RefusalFor(Path.GetDirectoryName(extra)!, [extra])).IsNotNull();
        await Assert.That(PathGuards.RefusalFor(Path.Combine(extra, "child"), [extra])).IsNull();
    }

    [Test]
    public async Task IsSameOrInside_IsSeparatorAware()
    {
        var root = Path.Combine(Path.GetTempPath(), "guards", "App");
        await Assert.That(PathGuards.IsSameOrInside(root, root)).IsTrue();
        await Assert.That(PathGuards.IsSameOrInside(Path.Combine(root, "a.exe"), root)).IsTrue();
        await Assert.That(PathGuards.IsSameOrInside(root + "Other", root)).IsFalse().Because("a sibling sharing a prefix is not inside");
        await Assert.That(PathGuards.IsSameOrInside(Path.GetDirectoryName(root)!, root)).IsFalse();
    }

    [Test]
    [Arguments("\"C:\\Users\\u\\AppData\\Local\\ExampleApp\\ExampleApp.exe\"", "C:\\Users\\u\\AppData\\Local\\ExampleApp\\ExampleApp.exe", "")]
    [Arguments("\"C:\\A B\\app.exe\" --minimized", "C:\\A B\\app.exe", "--minimized")]
    [Arguments("C:\\Program Files\\Example App\\app.exe --tray", "C:\\Program Files\\Example App\\app.exe", "--tray")]
    [Arguments("C:\\Tools\\app.exe", "C:\\Tools\\app.exe", "")]
    [Arguments("C:\\Tools\\run.cmd /x", "C:\\Tools\\run.cmd", "/x")]
    public async Task RunCommand_ParsesTheExecutable(string command, string exe, string args)
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows paths");
        await Assert.That(RunCommand.TryGetExecutable(command, out var path, out var arguments)).IsTrue();
        await Assert.That(path).IsEqualTo(exe);
        await Assert.That(arguments).IsEqualTo(args);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("\"unterminated")]
    [Arguments("app.exe --relative")]
    public async Task RunCommand_RejectsGarbage(string? command)
    {
        await Assert.That(RunCommand.TryGetExecutable(command, out _, out _)).IsFalse();
    }

    [Test]
    public async Task RunCommand_ExpandsEnvironmentVariables()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows paths");
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        await Assert.That(RunCommand.TryGetExecutable("\"%LOCALAPPDATA%\\ExampleApp\\ExampleApp.exe\"", out var path, out _)).IsTrue();
        await Assert.That(path).IsEqualTo(Path.Combine(local, "ExampleApp", "ExampleApp.exe")).IgnoringCase();
    }

    [Test]
    public async Task RunCommand_FormatQuotesThePath()
    {
        await Assert.That(RunCommand.Format(@"C:\A B\app.exe", "")).IsEqualTo("\"C:\\A B\\app.exe\"");
        await Assert.That(RunCommand.Format(@"C:\A B\app.exe", " --tray ")).IsEqualTo("\"C:\\A B\\app.exe\" --tray");
    }
}
