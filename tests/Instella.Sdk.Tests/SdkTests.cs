using Instella.Core.Update;
using Instella.Sdk;

namespace Instella.Sdk.Tests;

/// <summary>
/// Tests for the Instella SDK public API.
/// </summary>
public class SdkTests
{
    #region InstellaInfo Tests

    [Test]
    public async Task InstellaInfo_CanBeCreated()
    {
        var info = new InstellaInfo
        {
            AppName = "TestApp",
            AppId = "com.test.app",
            Version = new Version(1, 0, 0),
            InstallRoot = "/path/to/app",
            ServerUrl = "https://example.com",
            Channel = "stable"
        };

        using (Assert.Multiple())
        {
            await Assert.That(info.AppName).IsEqualTo("TestApp");
            await Assert.That(info.AppId).IsEqualTo("com.test.app");
            await Assert.That(info.Version).IsEqualTo(new Version(1, 0, 0));
            await Assert.That(info.InstallRoot).IsEqualTo("/path/to/app");
            await Assert.That(info.ServerUrl).IsEqualTo("https://example.com");
            await Assert.That(info.Channel).IsEqualTo("stable");
        }
    }

    [Test]
    public async Task InstellaInfo_ChannelDefaultsToStable()
    {
        var info = new InstellaInfo
        {
            AppName = "TestApp",
            AppId = "com.test.app",
            Version = new Version(1, 0, 0),
            InstallRoot = "/path/to/app",
            ServerUrl = "https://example.com"
        };

        await Assert.That(info.Channel).IsEqualTo("stable");
    }

    #endregion

    #region UpdateOptions Tests

    [Test]
    public async Task UpdateOptions_HasCorrectDefaults()
    {
        var options = new UpdateOptions();

        using (Assert.Multiple())
        {
            await Assert.That(options.AllowForceClose).IsTrue();
            await Assert.That(options.GracefulCloseTimeout).IsEqualTo(TimeSpan.FromSeconds(30));
            await Assert.That(options.RestartAfterUpdate).IsTrue();
            await Assert.That(options.Silent).IsFalse();
            await Assert.That(options.PreferPatch).IsTrue();
            await Assert.That(options.AdditionalArgs).IsNull();
        }
    }

    [Test]
    public async Task UpdateOptions_CanBeCustomized()
    {
        var options = new UpdateOptions
        {
            AllowForceClose = false,
            GracefulCloseTimeout = TimeSpan.FromMinutes(2),
            RestartAfterUpdate = false,
            Silent = true,
            PreferPatch = false,
            AdditionalArgs = ["--updated", "--silent"]
        };

        using (Assert.Multiple())
        {
            await Assert.That(options.AllowForceClose).IsFalse();
            await Assert.That(options.GracefulCloseTimeout).IsEqualTo(TimeSpan.FromMinutes(2));
            await Assert.That(options.RestartAfterUpdate).IsFalse();
            await Assert.That(options.Silent).IsTrue();
            await Assert.That(options.PreferPatch).IsFalse();
            await Assert.That(options.AdditionalArgs).IsEquivalentTo(new[] { "--updated", "--silent" });
        }
    }

    #endregion

    #region UpdateInfo Tests

    [Test]
    public async Task UpdateInfo_CanBeCreated()
    {
        var info = new UpdateInfo
        {
            Version = new Version(2, 0, 0),
            Changelog = "New features!",
            FullSize = 50_000_000,
            Channel = "stable"
        };

        using (Assert.Multiple())
        {
            await Assert.That(info.Version).IsEqualTo(new Version(2, 0, 0));
            await Assert.That(info.Changelog).IsEqualTo("New features!");
            await Assert.That(info.FullSize).IsEqualTo(50_000_000);
            await Assert.That(info.Channel).IsEqualTo("stable");
        }
    }

    [Test]
    public async Task UpdateInfo_PatchFieldsOptional()
    {
        var info = new UpdateInfo
        {
            Version = new Version(2, 0, 0),
            Changelog = "",
            FullSize = 50_000_000,
        };

        using (Assert.Multiple())
        {
            await Assert.That(info.PatchAvailable).IsFalse();
            await Assert.That(info.PatchSize).IsNull();
            await Assert.That(info.PatchSha256).IsNull();
            await Assert.That(info.Mandatory).IsFalse();
        }
    }

    [Test]
    public async Task UpdateInfo_PatchAvailableWhenSizeProvided()
    {
        var info = new UpdateInfo
        {
            Version = new Version(2, 0, 0),
            Changelog = "",
            FullSize = 50_000_000,
            PatchAvailable = true,
            PatchSize = 1_000_000,
            PatchSha256 = "def456"
        };

        using (Assert.Multiple())
        {
            await Assert.That(info.PatchAvailable).IsTrue();
            await Assert.That(info.PatchSize).IsEqualTo(1_000_000);
            await Assert.That(info.PatchSha256).IsEqualTo("def456");
        }
    }

    [Test]
    public async Task UpdateInfo_ChannelDefaultsToStable()
    {
        var info = new UpdateInfo
        {
            Version = new Version(1, 0, 0),
            Changelog = "",
            FullSize = 1000,
        };

        await Assert.That(info.Channel).IsEqualTo("stable");
    }

    #endregion

    #region UpdateCheckResult Tests

    [Test]
    public async Task UpdateCheckResult_NoUpdateAvailable()
    {
        var result = new UpdateCheckResult(UpdateCheckStatus.UpToDate, null, null);

        using (Assert.Multiple())
        {
            await Assert.That(result.UpdateAvailable).IsFalse();
            await Assert.That(result.Update).IsNull();
            await Assert.That(result.Error).IsNull();
        }
    }

    [Test]
    public async Task UpdateCheckResult_UpdateAvailable()
    {
        var updateInfo = new UpdateInfo
        {
            Version = new Version(2, 0, 0),
            Changelog = "Changelog",
            FullSize = 1000,
        };

        var result = new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, updateInfo, null);

        using (Assert.Multiple())
        {
            await Assert.That(result.UpdateAvailable).IsTrue();
            await Assert.That(result.Update).IsNotNull();
            await Assert.That(result.Update!.Version).IsEqualTo(new Version(2, 0, 0));
            await Assert.That(result.Error).IsNull();
        }
    }

    [Test]
    public async Task UpdateCheckResult_ErrorState()
    {
        var result = new UpdateCheckResult(UpdateCheckStatus.Failed, null, "Network error");

        using (Assert.Multiple())
        {
            await Assert.That(result.UpdateAvailable).IsFalse();
            await Assert.That(result.Update).IsNull();
            await Assert.That(result.Error).IsEqualTo("Network error");
        }
    }

    #endregion
}
