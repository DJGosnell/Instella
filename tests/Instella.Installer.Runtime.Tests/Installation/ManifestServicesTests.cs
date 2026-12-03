using System;
using System.Text.Json;
using Instella.Core.Installation;
using Instella.Core.Platform;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// The installed manifest's optional <c>services</c> list: round-trips through the source-generated
/// context, is absent (null) in older manifests, keeps version 4 and unknown-field preservation.
/// </summary>
public sealed class ManifestServicesTests
{
    private static InstalledManifest Manifest() => new()
    {
        AppName = "Test",
        AppId = "com.test.app",
        Version = new Version(1, 0, 0),
        InstallDirectory = @"C:\apps\test",
        ExecutableName = "Test.exe",
        InstalledAt = new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc),
        Platform = TargetPlatform.Windows,
        Files = Array.Empty<InstalledFile>(),
    };

    [Test]
    public async Task Services_RoundTrip()
    {
        var manifest = Manifest() with
        {
            Services =
            [
                new ManifestService("TestSvc", @"bin\TestSvc.exe", @"NT AUTHORITY\LocalService", ManifestService.AutomaticDelayed, CreatedByInstella: true),
                new ManifestService("Existing", "Existing.exe", null, ManifestService.Manual, CreatedByInstella: false),
            ],
        };

        var json = JsonSerializer.Serialize(manifest, InstalledManifestJsonContext.Default.InstalledManifest);
        var read = JsonSerializer.Deserialize(json, InstalledManifestJsonContext.Default.InstalledManifest)!;

        await Assert.That(json).Contains("\"services\"");
        await Assert.That(json).Contains("\"createdByInstella\"");
        await Assert.That(read.ManifestVersion).IsEqualTo(4);
        await Assert.That(read.Services).IsEquivalentTo(manifest.Services, CollectionOrdering.Matching);
    }

    [Test]
    public async Task StartTypes_AreStableStrings()
    {
        await Assert.That(new[] { ManifestService.Automatic, ManifestService.AutomaticDelayed, ManifestService.Manual, ManifestService.Disabled }).IsEquivalentTo(new[] { "automatic", "automatic-delayed", "manual", "disabled" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AManifestWithoutServices_ReadsAsNull_AndWritesNoServicesKey()
    {
        const string json = """{"manifestVersion":4,"appName":"A","appId":"a","version":"1.0.0","installDirectory":"x","executableName":"a.exe","installedAt":"2026-01-01T00:00:00Z","files":[]}""";
        var read = JsonSerializer.Deserialize(json, InstalledManifestJsonContext.Default.InstalledManifest)!;

        await Assert.That(read.Services).IsNull();
        await Assert.That(JsonSerializer.Serialize(read, InstalledManifestJsonContext.Default.InstalledManifest)).DoesNotContain("\"services\"");
    }

    [Test]
    public async Task UnknownFields_SurviveBesideServices()
    {
        const string json = """{"manifestVersion":4,"appName":"A","appId":"a","version":"1.0.0","installDirectory":"x","executableName":"a.exe","installedAt":"2026-01-01T00:00:00Z","files":[],"services":[{"name":"S","executablePath":"s.exe","accountName":null,"startType":"automatic","createdByInstella":true,"futureServiceField":1}],"futureField":["x"]}""";
        var read = JsonSerializer.Deserialize(json, InstalledManifestJsonContext.Default.InstalledManifest)!;
        var again = JsonSerializer.Serialize(read with { Version = new Version(2, 0) }, InstalledManifestJsonContext.Default.InstalledManifest);

        await Assert.That(read.Services).Count().IsEqualTo(1);
        await Assert.That(read.Services![0].Name).IsEqualTo("S");
        await Assert.That(read.Services[0].StartType).IsEqualTo(ManifestService.Automatic);
        await Assert.That(again).Contains("futureField");
        await Assert.That(again).Contains("\"services\"");
    }
}
