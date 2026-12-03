using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Instella.Installer.Build.Tasks;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;
using TUnit.Assertions.Enums;
using TUnit.Core.Enums;
using Task = System.Threading.Tasks.Task;

namespace Instella.Installer.Build.Tests;

/// <summary>
/// Exercises the MSBuild task that wraps
/// <see cref="PayloadAppender.AppendOfflinePayload"/>. The task's input is
/// <c>PayloadFiles</c> (ITaskItem[]): each item's <c>Identity</c> is the on-disk source,
/// <c>TargetPath</c> is the zip-entry path. These tests construct the
/// item array directly and verify the resulting zip.
/// </summary>
public sealed partial class AppendPayloadToSelfTaskTests
{
    private string _tempDir = null!;

    [Before(Test)]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"instella-task-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [After(Test)]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); }
            catch { /* best effort — CI cleanup */ }
        }
    }

    [Test]
    public async Task Execute_happyPath_appendsPayloadAndReturnsTrue()
    {
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");

        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A, 0x90, 0x00 }); // MZ header
        File.WriteAllText(manifestPath, """{"appName":"TaskTest","appId":"com.task.test"}""");

        var files = new[]
        {
            MakePayloadFile("app.txt", "hello"),
            MakePayloadFile("readme.md", "# test"),
        };

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = files,
        };

        var ok = task.Execute();

        await Assert.That(ok).IsTrue();
        await Assert.That(PayloadAppender.HasPayload(exePath)).IsTrue();
    }

    [Test]
    public async Task Execute_missingExe_logsErrorAndReturnsFalse()
    {
        var engine = new StubBuildEngine();
        var task = new AppendPayloadToSelf
        {
            BuildEngine = engine,
            InstallerExePath = Path.Combine(_tempDir, "does-not-exist.exe"),
            ManifestPath = Path.Combine(_tempDir, "manifest.json"),
            PayloadFiles = Array.Empty<ITaskItem>(),
        };

        var ok = task.Execute();

        await Assert.That(ok).IsFalse();
        await Assert.That(engine.Errors.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Execute_missingManifest_logsErrorAndReturnsFalse()
    {
        var exePath = Path.Combine(_tempDir, "test.exe");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });

        var engine = new StubBuildEngine();
        var task = new AppendPayloadToSelf
        {
            BuildEngine = engine,
            InstallerExePath = exePath,
            ManifestPath = Path.Combine(_tempDir, "missing.json"),
            PayloadFiles = Array.Empty<ITaskItem>(),
        };

        await Assert.That(task.Execute()).IsFalse();
        await Assert.That(engine.Errors.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Execute_missingSourceFile_warnsAndSkips()
    {
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "keepme.zip");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });
        File.WriteAllText(manifestPath, "{}");

        var engine = new StubBuildEngine();
        var files = new[]
        {
            MakePayloadFile("real.txt", "here"),
            new TaskItem(Path.Combine(_tempDir, "ghost.txt"), new System.Collections.Generic.Dictionary<string, string>
            {
                ["TargetPath"] = "ghost.txt",
            }),
        };

        var task = new AppendPayloadToSelf
        {
            BuildEngine = engine,
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = files,
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(engine.Warnings).Contains(w => w.Message != null && w.Message.Contains("ghost.txt", StringComparison.Ordinal));
        await Assert.That(ReadZipEntries(archivePath)).IsEquivalentTo(new[] { "real.txt" });
    }

    [Test]
    public async Task Execute_customIntermediateArchive_keepsFileAfter()
    {
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "keepme.zip");

        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });
        File.WriteAllText(manifestPath, "{}");

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = new[] { MakePayloadFile("a.txt", "x") },
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();
        // When the caller supplies the intermediate path explicitly, the
        // task must NOT delete it — callers may re-use the archive for
        // reproducibility checks or signing.
        await Assert.That(File.Exists(archivePath)).IsTrue();
    }

    [Test]
    public async Task Execute_targetPathMissing_fallsBackToFilename()
    {
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "keepme.zip");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });
        File.WriteAllText(manifestPath, "{}");

        var srcPath = Path.Combine(_tempDir, "buried", "deep", "foo.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(srcPath)!);
        File.WriteAllText(srcPath, "contents");

        // TaskItem with no TargetPath metadata → task uses the file's base name.
        var item = new TaskItem(srcPath);

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = new ITaskItem[] { item },
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(ReadZipEntries(archivePath)).IsEquivalentTo(new[] { "foo.dll" });
    }

    [Test]
    public async Task Execute_targetPathCollision_lastWritesAndWarns()
    {
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "keepme.zip");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });
        File.WriteAllText(manifestPath, "{}");

        var firstSrc = Path.Combine(_tempDir, "first.dll");
        var secondSrc = Path.Combine(_tempDir, "second.dll");
        File.WriteAllText(firstSrc, "FIRST");
        File.WriteAllText(secondSrc, "SECOND");

        var engine = new StubBuildEngine();
        var task = new AppendPayloadToSelf
        {
            BuildEngine = engine,
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = new ITaskItem[]
            {
                new TaskItem(firstSrc, new System.Collections.Generic.Dictionary<string, string> { ["TargetPath"] = "shared.dll" }),
                new TaskItem(secondSrc, new System.Collections.Generic.Dictionary<string, string> { ["TargetPath"] = "shared.dll" }),
            },
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(engine.Warnings).Contains(w => w.Message != null && w.Message.Contains("shared.dll", StringComparison.Ordinal))
            .Because("Collision should emit an MSBuild warning naming the conflicting target path.");

        using var zip = ZipFile.OpenRead(archivePath);
        await Assert.That(zip.Entries.Count).IsEqualTo(1);
        using var reader = new StreamReader(zip.Entries[0].Open());
        await Assert.That(reader.ReadToEnd()).IsEqualTo("SECOND").Because("Last item with the same TargetPath wins — second source's bytes should be in the zip.");
    }

    [Test]
    public async Task Execute_backslashesInTargetPath_normalizedToForwardSlash()
    {
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "keepme.zip");
        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A });
        File.WriteAllText(manifestPath, "{}");

        var src = Path.Combine(_tempDir, "src.txt");
        File.WriteAllText(src, "x");

        var item = new TaskItem(src, new System.Collections.Generic.Dictionary<string, string>
        {
            ["TargetPath"] = @"sub\nested\file.txt",
        });

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = new ITaskItem[] { item },
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(ReadZipEntries(archivePath)).IsEquivalentTo(new[] { "sub/nested/file.txt" });
    }

    [Test]
    public async Task Execute_payloadFilterExclude_pdbDropped()
    {
        var (exePath, manifestPath, archivePath, files) = SetupFilterFixture(
            manifestJson: """{"payloadFilter":{"exclude":["**/*.pdb"]}}""",
            files: new (string target, string content)[]
            {
                ("app.dll", "dll"),
                ("app.pdb", "pdb-should-be-excluded"),
                ("sub/child.dll", "child"),
                ("sub/child.pdb", "child-pdb-should-be-excluded"),
            });

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = files,
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();

        var entries = ReadZipEntries(archivePath);
        await Assert.That(entries).Contains("app.dll");
        await Assert.That(entries).Contains("sub/child.dll");
        await Assert.That(entries).DoesNotContain("app.pdb");
        await Assert.That(entries).DoesNotContain("sub/child.pdb");
    }

    [Test]
    public async Task Execute_payloadFilterInclude_onlyMatchesZipped()
    {
        var (exePath, manifestPath, archivePath, files) = SetupFilterFixture(
            manifestJson: """{"payloadFilter":{"include":["**/*.dll"]}}""",
            files: new (string, string)[]
            {
                ("app.dll", "dll"),
                ("app.exe", "exe"),
                ("app.pdb", "pdb"),
            });

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = files,
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();

        var entries = ReadZipEntries(archivePath);
        await Assert.That(entries).IsEquivalentTo(new[] { "app.dll" });
    }

    [Test]
    public async Task Execute_payloadFilterIncludePlusExclude_excludeWins()
    {
        var (exePath, manifestPath, archivePath, files) = SetupFilterFixture(
            manifestJson: """{"payloadFilter":{"include":["**/*"],"exclude":["**/debug/*"]}}""",
            files: new (string, string)[]
            {
                ("app.dll", "dll"),
                ("debug/symbols.pdb", "debug"),
                ("release/app.exe", "exe"),
            });

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = files,
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();

        var entries = ReadZipEntries(archivePath);
        await Assert.That(entries).IsEquivalentTo(new[] { "app.dll", "release/app.exe" });
    }

    [Test]
    public async Task Execute_manifestWithoutFilter_includesEveryItem()
    {
        var (exePath, manifestPath, archivePath, files) = SetupFilterFixture(
            manifestJson: """{"appName":"NoFilter"}""",
            files: new (string, string)[]
            {
                ("a.txt", "1"),
                ("b.pdb", "2"),
            });

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = files,
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();

        var entries = ReadZipEntries(archivePath);
        await Assert.That(entries).IsEquivalentTo(new[] { "a.txt", "b.pdb" });
    }

    [Test]
    public async Task Execute_payloadFilterEmptyArrays_includesEveryItem()
    {
        var (exePath, manifestPath, archivePath, files) = SetupFilterFixture(
            manifestJson: """{"payloadFilter":{"include":[],"exclude":[]}}""",
            files: new (string, string)[]
            {
                ("a.txt", "1"),
                ("b.pdb", "2"),
            });

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exePath,
            ManifestPath = manifestPath,
            PayloadFiles = files,
            IntermediateArchivePath = archivePath,
        };

        await Assert.That(task.Execute()).IsTrue();

        var entries = ReadZipEntries(archivePath);
        await Assert.That(entries).IsEquivalentTo(new[] { "a.txt", "b.pdb" }).Because("A payloadFilter object with both lists empty is treated as absent so no items are dropped.");
    }

    // ---- executable name and icon are resolved at build time ----

    [Test]
    public async Task Execute_singlePayloadExecutable_isWrittenIntoTheManifest()
    {
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a"}""");
        var task = NewTask(exe, manifest, archive, new StubBuildEngine(), names: ["QuickNotes.exe"]);

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(await EmbeddedManifest(exe)).Contains("\"executableName\":\"QuickNotes.exe\"");
        await Assert.That(File.ReadAllText(manifest)).DoesNotContain("executableName").Because("the emitted manifest is never rewritten");
    }

    [Test]
    public async Task Execute_explicitExecutableName_isKept()
    {
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a","executableName":"Main.exe"}""");
        var task = NewTask(exe, manifest, archive, new StubBuildEngine(), names: ["Other.exe", "Third.exe"]);

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(await EmbeddedManifest(exe)).Contains("Main.exe");
    }

    [Test]
    public async Task Execute_multiplePayloadProjectsWithoutExecutableName_failsWithINSTELLA0102()
    {
        var engine = new StubBuildEngine();
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a"}""");
        var task = NewTask(exe, manifest, archive, engine, names: ["One.exe", "Two.exe"]);

        await Assert.That(task.Execute()).IsFalse();
        await Assert.That(engine.Errors.Select(e => e.Code)).Contains("INSTELLA0102");
    }

    [Test]
    public async Task Execute_icon_isEmbeddedAtOwnedPath_andManifestRewritten()
    {
        var icon = Path.Combine(_tempDir, "brand.ico");
        File.WriteAllBytes(icon, [0, 0, 1, 0]);
        var (exe, manifest, archive) = Fixture($$"""{"appName":"A","appId":"a","iconPath":{{System.Text.Json.JsonSerializer.Serialize(icon)}}}""");
        var task = NewTask(exe, manifest, archive, new StubBuildEngine(), names: ["A.exe"]);
        task.ApplicationIcon = "set.ico";   // the exe icon comes from the project; nothing to stamp

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(ReadZipEntries(archive)).Contains(".instella/app.ico");
        await Assert.That(await EmbeddedManifest(exe)).Contains("\"iconPath\":\".instella/app.ico\"");
    }

    [Test]
    public async Task Execute_missingIcon_failsWithINSTELLA0104()
    {
        var engine = new StubBuildEngine();
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a","iconPath":"C:/nope/missing.ico"}""");

        await Assert.That(NewTask(exe, manifest, archive, engine, names: ["A.exe"]).Execute()).IsFalse();
        await Assert.That(engine.Errors.Select(e => e.Code)).Contains("INSTELLA0104");
    }

    // ---- idempotent, deterministic, signed stub ----

    [Test]
    public async Task Execute_twice_replacesThePayload_andProducesIdenticalBytes()
    {
        var (exe, manifest, _) = Fixture("""{"appName":"A","appId":"a","executableName":"A.exe"}""");
        var files = new[] { MakePayloadFile("A.exe", "app"), MakePayloadFile("lib/b.dll", "lib") };
        var first = await Run(exe, manifest, files);
        var second = await Run(exe, manifest, files);

        await Assert.That(second).IsEquivalentTo(first, CollectionOrdering.Matching).Because("republishing never stacks payloads, and the output is deterministic");
    }

    [Test]
    public async Task Execute_withAStamp_skipsAnUnchangedRepublish_butNotAFreshExe()
    {
        var (exe, manifest, _) = Fixture("""{"appName":"A","appId":"a","executableName":"A.exe"}""");
        var files = new[] { MakePayloadFile("A.exe", "app") };
        var stamp = Path.Combine(_tempDir, "append.stamp");
        var first = await Run(exe, manifest, files, stamp: stamp);
        var writeTime = File.GetLastWriteTimeUtc(exe);

        var engine = new StubBuildEngine();
        await Run(exe, manifest, files, engine, stamp: stamp);
        await Assert.That(File.GetLastWriteTimeUtc(exe)).IsEqualTo(writeTime).Because("an unchanged republish does not touch the exe");

        File.WriteAllBytes(exe, [0x4D, 0x5A, 0x90, 0x00]);   // publish copied a fresh, payload-less exe
        await Assert.That(await Run(exe, manifest, files, stamp: stamp)).IsEquivalentTo(first, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Execute_zipEntries_areSortedWithFixedTimestampsAndUnixModes()
    {
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a","executableName":"A.exe"}""");
        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exe,
            ManifestPath = manifest,
            PayloadFiles = [MakePayloadFile("z.txt", "z"), MakePayloadFile("A.exe", "app"), MakePayloadFile("m/n.dll", "n")],
            IntermediateArchivePath = archive,
        };

        await Assert.That(task.Execute()).IsTrue();
        using var zip = ZipFile.OpenRead(archive);
        await Assert.That(zip.Entries.Select(e => e.FullName)).IsEquivalentTo(new[] { "A.exe", "m/n.dll", "z.txt" }, CollectionOrdering.Matching);
        await Assert.That(zip.Entries.Select(e => e.LastWriteTime.Year)).All(year => year == 1980);
        var modeOf = zip.Entries.ToDictionary(e => e.FullName, e => (e.ExternalAttributes >> 16) & 0x1FF);
        if (OperatingSystem.IsWindows())
        {
            await Assert.That(modeOf["A.exe"]).IsEqualTo(Convert.ToInt32("755", 8)).Because("the main executable is marked executable");
            await Assert.That(modeOf["z.txt"]).IsEqualTo(Convert.ToInt32("644", 8));
        }
    }

    [Test]
    public async Task Execute_withAStubPath_carriesTheStrippedExeAsTheStub()
    {
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a","executableName":"A.exe"}""");
        var stub = Path.Combine(_tempDir, "stub", "installer.exe");
        var task = NewTask(exe, manifest, archive, new StubBuildEngine(), names: []);
        task.StubOutputPath = stub;

        await Assert.That(task.Execute()).IsTrue();
        using var zip = ZipFile.OpenRead(archive);
        var entry = zip.GetEntry(".instella/instella.exe");
        await Assert.That(entry).IsNotNull();
        using var content = new MemoryStream();
        using (var s = entry!.Open()) s.CopyTo(content);
        await Assert.That(content.ToArray()).IsEquivalentTo(new byte[] { 0x4D, 0x5A, 0x90, 0x00 }, CollectionOrdering.Matching).Because("the stub is the exe without any payload");
        if (OperatingSystem.IsWindows())
            await Assert.That((entry.ExternalAttributes >> 16) & 0x1FF).IsEqualTo(Convert.ToInt32("755", 8));
    }

    [Test]
    public async Task Execute_withASignCommand_signsTheStubAndTheInstaller()
    {
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a","executableName":"A.exe"}""");
        var stub = Path.Combine(_tempDir, "stub", "installer.exe");
        var task = NewTask(exe, manifest, archive, new StubBuildEngine(), names: []);
        task.StubOutputPath = stub;
        task.SignCommand = "echo signed> \"{0}.sig\"";

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(File.Exists(stub + ".sig")).IsTrue().Because("the stub is signed before it is zipped");
        await Assert.That(File.Exists(exe + ".sig")).IsTrue().Because("the finished installer is signed");
    }

    [Test]
    [Arguments("echo no placeholder")]
    [Arguments("exit 3 {0}")]
    public async Task Execute_aBadSignCommand_failsWithINSTELLA0204(string command)
    {
        var engine = new StubBuildEngine();
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a","executableName":"A.exe"}""");
        var task = NewTask(exe, manifest, archive, engine, names: []);
        task.SignCommand = command;

        await Assert.That(task.Execute()).IsFalse();
        await Assert.That(engine.Errors.Select(e => e.Code)).Contains("INSTELLA0204");
    }

    [Test]
    public async Task Execute_anAlreadySignedExe_failsWithINSTELLA0201()
    {
        var engine = new StubBuildEngine();
        var (exe, manifest, archive) = Fixture("""{"appName":"A","appId":"a","executableName":"A.exe"}""");
        File.WriteAllBytes(exe, PeFixtures.SignedPe());

        await Assert.That(NewTask(exe, manifest, archive, engine, names: []).Execute()).IsFalse();
        await Assert.That(engine.Errors.Select(e => e.Code)).Contains("INSTELLA0201");
        await Assert.That(engine.Errors.Single(e => e.Code == "INSTELLA0201").Message)
            .Contains(PayloadAppender.SigningDocs).Because("the error links the signing page");
        await Assert.That(PayloadAppender.SigningDocs)
            .StartsWith("https://").And.EndsWith("/distribution-and-signing.html").Because("InstellaDocsUrl assembly metadata");
        await Assert.That(File.ReadAllBytes(exe)).IsEquivalentTo(PeFixtures.SignedPe(), CollectionOrdering.Matching).Because("the signed exe is left untouched");
    }

    [Test]
    public async Task Execute_overItsOwnSignedOutput_dropsSignatureAndPayload_andAppendsAgain()
    {
        // A signed publish followed by a republish without a clean build.
        var (exe, manifest, _) = Fixture("""{"appName":"A","appId":"a","executableName":"A.exe"}""");
        var unsignedPe = PeFixtures.UnsignedPe();
        File.WriteAllBytes(exe, unsignedPe);
        var files = new[] { MakePayloadFile("A.exe", "app") };
        var appended = await Run(exe, manifest, files);
        File.WriteAllBytes(exe, PeFixtures.SimulateSigning(appended));

        await Assert.That(await Run(exe, manifest, files)).IsEquivalentTo(appended, CollectionOrdering.Matching).Because("same bytes as the unsigned publish");
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task Execute_icoIcon_isStampedIntoTheExe_whenNoApplicationIcon()
    {
        var exe = Path.Combine(_tempDir, "host.exe");
        File.Copy(Environment.ProcessPath!, exe);
        var icon = Path.Combine(_tempDir, "brand.ico");
        File.WriteAllBytes(icon, PeFixtures.PngIcon());
        var manifest = Path.Combine(_tempDir, "stamp.json");
        File.WriteAllText(manifest, $$"""{"appName":"A","appId":"a","executableName":"A.exe","iconPath":{{System.Text.Json.JsonSerializer.Serialize(icon)}}}""");

        var task = new AppendPayloadToSelf
        {
            BuildEngine = new StubBuildEngine(),
            InstallerExePath = exe,
            ManifestPath = manifest,
            PayloadFiles = [MakePayloadFile("A.exe", "app")],
        };
        // A copy of a signed host exe: drop the signature first, as a fresh link would have none.
        PeFixtures.StripSignature(exe);

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(PeFixtures.HasGroupIcon(exe, 1)).IsTrue().Because("RT_GROUP_ICON 1 was written");
    }

    private async Task<byte[]> Run(string exe, string manifest, ITaskItem[] files, StubBuildEngine? engine = null, string? stamp = null)
    {
        var task = new AppendPayloadToSelf
        {
            BuildEngine = engine ?? new StubBuildEngine(),
            InstallerExePath = exe,
            ManifestPath = manifest,
            PayloadFiles = files,
            StampPath = stamp ?? string.Empty,
        };
        await Assert.That(task.Execute()).IsTrue();
        return File.ReadAllBytes(exe);
    }

    private static async Task<string> EmbeddedManifest(string exe)
    {
        using var stream = File.OpenRead(exe);
        var footer = Instella.Core.Internal.PayloadFooterReader.ReadFooter(stream, stream.Length);
        await Assert.That(footer.IsValid).IsTrue();
        var bytes = new byte[footer.ManifestLength];
        stream.Seek(footer.ManifestOffset, SeekOrigin.Begin);
        stream.ReadExactly(bytes);
        return System.Text.Encoding.UTF8.GetString(bytes);
    }

    private (string Exe, string Manifest, string Archive) Fixture(string manifestJson)
    {
        var exe = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.exe");
        var manifest = Path.Combine(_tempDir, $"{Guid.NewGuid():N}.json");
        File.WriteAllBytes(exe, [0x4D, 0x5A, 0x90, 0x00]);
        File.WriteAllText(manifest, manifestJson);
        return (exe, manifest, Path.Combine(_tempDir, $"{Guid.NewGuid():N}.zip"));
    }

    private AppendPayloadToSelf NewTask(string exe, string manifest, string archive, StubBuildEngine engine, string[] names) => new()
    {
        BuildEngine = engine,
        InstallerExePath = exe,
        ManifestPath = manifest,
        PayloadFiles = [MakePayloadFile("app.dll", "dll")],
        PayloadExecutableNames = names,
        IntermediateArchivePath = archive,
    };

    private ITaskItem MakePayloadFile(string targetPath, string content)
    {
        var sourcePath = Path.Combine(_tempDir, "src-" + Guid.NewGuid().ToString("N"), targetPath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(sourcePath)!);
        File.WriteAllText(sourcePath, content);
        return new TaskItem(sourcePath, new System.Collections.Generic.Dictionary<string, string>
        {
            ["TargetPath"] = targetPath,
        });
    }

    private (string exe, string manifest, string archive, ITaskItem[] files) SetupFilterFixture(
        string manifestJson, (string target, string content)[] files)
    {
        var exePath = Path.Combine(_tempDir, "test.exe");
        var manifestPath = Path.Combine(_tempDir, "instella.json");
        var archivePath = Path.Combine(_tempDir, "keepme.zip");

        File.WriteAllBytes(exePath, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
        File.WriteAllText(manifestPath, manifestJson);

        var items = files.Select(f => MakePayloadFile(f.target, f.content)).ToArray();
        return (exePath, manifestPath, archivePath, items);
    }

    private static string[] ReadZipEntries(string archivePath)
    {
        using var zip = ZipFile.OpenRead(archivePath);
        return zip.Entries.Select(e => e.FullName.Replace('\\', '/')).ToArray();
    }

    private sealed class StubBuildEngine : IBuildEngine
    {
        public List<BuildErrorEventArgs> Errors { get; } = new();
        public List<BuildWarningEventArgs> Warnings { get; } = new();
        public bool ContinueOnError => false;
        public int LineNumberOfTaskNode => 0;
        public int ColumnNumberOfTaskNode => 0;
        public string ProjectFileOfTaskNode => string.Empty;

        public bool BuildProjectFile(string projectFileName, string[] targetNames, System.Collections.IDictionary globalProperties, System.Collections.IDictionary targetOutputs) => true;
        public void LogCustomEvent(CustomBuildEventArgs e) { }
        public void LogErrorEvent(BuildErrorEventArgs e) => Errors.Add(e);
        public void LogMessageEvent(BuildMessageEventArgs e) { }
        public void LogWarningEvent(BuildWarningEventArgs e) => Warnings.Add(e);
    }
}
