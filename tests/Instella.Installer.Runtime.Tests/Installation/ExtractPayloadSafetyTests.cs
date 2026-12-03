using System.IO.Compression;
using Instella.Core.FileSystem;
using Instella.Installer.Runtime.Installation.BuiltIn;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Payload entry names are untrusted. A crafted archive must never write
/// outside the install directory, and the executable bit recorded by the build must
/// reach the file system.
/// </summary>
public class ExtractPayloadSafetyTests
{
    [Test]
    [Arguments("../evil.dll")]
    [Arguments("a/../../evil.dll")]
    [Arguments("C:\\evil.dll")]
    [Arguments("\\\\?\\C:\\evil.dll")]
    [Arguments("CON")]
    [Arguments("a:b")]
    public async Task MaliciousEntry_IsRefused_AndNothingEscapes(string entryName)
    {
        var builder = new TestContextBuilder { PayloadArchive = Zip((entryName, 0)) };
        var context = builder.Build();

        await Assert.ThrowsExactlyAsync<UnsafePathException>(() =>
            new ExtractPayloadStep().ExecuteAsync(context, new NullProgress(), CancellationToken.None));

        var root = Path.GetFullPath(builder.InstallPath) + Path.DirectorySeparatorChar;
        await Assert.That(builder.FileSystem.Files.Keys.Where(k => !Path.GetFullPath(k).StartsWith(root, StringComparison.OrdinalIgnoreCase))).IsEmpty();
    }

    [Test]
    public async Task ExecutableBit_IsCarriedToTheFileSystem()
    {
        const int rwxr_xr_x = 0b111_101_101;
        const int rw_r__r__ = 0b110_100_100;
        var builder = new TestContextBuilder { PayloadArchive = Zip(("bin/tool", rwxr_xr_x), ("readme.txt", rw_r__r__)) };

        var context = builder.Build();
        var result = await new ExtractPayloadStep().ExecuteAsync(context, new NullProgress(), CancellationToken.None);
        await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
        await context.Transaction!.CommitAsync();

        // The mode is set while staging and a rename keeps it.
        await Assert.That(builder.FileSystem.Modes[SafePath.Combine(builder.InstallPath, "bin/tool")]).IsEqualTo(ExtractPayloadStep.ExecutableMode);
        await Assert.That(builder.FileSystem.Modes.ContainsKey(SafePath.Combine(builder.InstallPath, "readme.txt"))).IsFalse();
    }

    [Test]
    public async Task InstalledFileList_UsesCanonicalRelativePaths()
    {
        var builder = new TestContextBuilder { PayloadArchive = Zip(("sub\\file.txt", 0)) };
        var context = builder.Build();

        await new ExtractPayloadStep().ExecuteAsync(context, new NullProgress(), CancellationToken.None);

        await Assert.That(context.ExtractedFiles.Select(f => f.RelativePath)).IsEquivalentTo(new[] { "sub/file.txt" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task CarriedStub_IsNotExtracted_ButStagedAsTheStub()
    {
        // The payload carries the signed stub; extraction leaves it to the stub step.
        var stubEntry = Instella.Core.Installation.InstellaOwnedPaths.PayloadStub;
        var builder = new TestContextBuilder { PayloadArchive = Zip(("app.dll", 0), (stubEntry, 0b111_101_101)) };
        var context = builder.Build();

        var extract = await new ExtractPayloadStep().ExecuteAsync(context, new NullProgress(), CancellationToken.None);
        await Assert.That(extract.Success).IsTrue().Because(extract.Error ?? "");
        await Assert.That(context.ExtractedFiles.Select(f => f.RelativePath)).IsEquivalentTo(new[] { "app.dll" }, CollectionOrdering.Matching);

        var stage = await new StageUninstallerStubStep().ExecuteAsync(context, new NullProgress(), CancellationToken.None);
        await Assert.That(stage.Success).IsTrue().Because(stage.Error ?? "");
        await Assert.That(stage.Warnings).IsNull().Or.IsEmpty();
        await context.Transaction!.CommitAsync();

        var staged = SafePath.Combine(builder.InstallPath, StageUninstallerStubStep.UninstallExeName);
        await Assert.That(builder.FileSystem.Files[staged]).IsEquivalentTo("x"u8.ToArray(), CollectionOrdering.Matching).Because("the carried stub, not a truncated installer");
    }

    private static MemoryStream Zip(params (string Name, int UnixMode)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, mode) in entries)
            {
                var entry = zip.CreateEntry(name);
                if (mode != 0) entry.ExternalAttributes = mode << 16;
                using var s = entry.Open();
                s.Write("x"u8);
            }
        }
        ms.Position = 0;
        return ms;
    }

    private sealed class NullProgress : Instella.Core.Installation.IStepProgress
    {
        public void Report(double fraction, string? status = null) { }
    }
}
