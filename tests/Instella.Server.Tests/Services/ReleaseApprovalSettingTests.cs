using Instella.Core.Trust;
using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Instella.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions.Enums;

namespace Instella.Server.Tests.Services;

/// <summary>
/// Changing a package's release approval and its publisher keys: logged, never publishes anything,
/// tightening applies at once, and held releases always keep a key to verify against.
/// </summary>
public sealed class ReleaseApprovalSettingTests
{
    [Test]
    [Arguments(ReleaseApproval.Delayed)]
    [Arguments(ReleaseApproval.Required)]
    public async Task HoldingReleases_NeedsARegisteredPublisherKey(ReleaseApproval approval)
    {
        using var bed = await ReleaseTestBed.CreateAsync(registerKey: false);

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, approval, 1440, "admin"));

        await Assert.That(ex!.Message).Contains("publisher key");
    }

    [Test]
    [Arguments(9)]
    [Arguments(43201)]
    public async Task TheDelay_MustBeInRange(int minutes)
    {
        using var bed = await ReleaseTestBed.CreateAsync();

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() =>
            bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, ReleaseApproval.Delayed, minutes, "admin"));
    }

    [Test]
    public async Task EveryChange_IsLogged_WithTheAdmin()
    {
        using var bed = await ReleaseTestBed.CreateAsync();

        await bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, ReleaseApproval.Delayed, 60, "alice");
        await bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, ReleaseApproval.Delayed, 60, "alice");   // no change, no entry

        var entries = await bed.EventsAsync(SecurityEventType.ReleaseApprovalChanged);
        await Assert.That(entries.Select(e => (e.Username, e.Details))).IsEquivalentTo(new[] { ((string?)"alice", (string?)"Automatic → Delayed (1 h)") }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task SwitchingToRequired_CancelsRunningDelayTimers()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Delayed);
        await bed.UploadSignedAsync("1.0.0");
        await bed.UploadSignedAsync("1.0.0", Models.TargetOS.Linux);

        await bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, ReleaseApproval.Required, 1440, "alice");

        await Assert.That(await bed.Fixture.Db.VersionBuilds.AllAsync(b => b.State == BuildState.Pending && b.PublishAfter == null)).IsTrue();
        await Assert.That((await bed.EventsAsync(SecurityEventType.ReleaseApprovalChanged)).Last().Details).IsEqualTo("Delayed (24 h) → Required; 2 pending timer(s) cancelled");
    }

    [Test]
    public async Task Loosening_PublishesNothing()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        await bed.UploadSignedAsync("1.0.0");

        await bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, ReleaseApproval.Automatic, 1440, "alice");

        await Assert.That((await bed.BuildAsync("1.0.0")).State).IsEqualTo(BuildState.Pending).Because("only a decision publishes a held release");
        await Assert.That(await bed.LatestAsync()).IsNull();
        await Assert.That((await bed.UploadSignedAsync("2.0.0")).State).IsEqualTo(BuildState.Published).Because("later uploads follow the new setting");
    }

    [Test]
    public async Task ShorteningTheDelay_KeepsExistingTimers()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Delayed);
        var before = (await bed.UploadSignedAsync("1.0.0")).PublishAfter;

        await bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, ReleaseApproval.Delayed, 10, "alice");

        await Assert.That((await bed.BuildAsync("1.0.0")).PublishAfter).IsEqualTo(before);
    }

    [Test]
    public async Task TheLastKey_CannotBeRemoved_WhileReleasesAreHeld()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var key = await bed.Fixture.Db.PackagePublisherKeys.SingleAsync();

        var ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => bed.Fixture.PackageService.RemovePublisherKeyAsync(key.Id, "alice"));
        await Assert.That(ex!.Message).Contains("last publisher key");

        await bed.UploadSignedAsync("1.0.0");
        await bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, ReleaseApproval.Automatic, 1440, "alice");
        ex = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => bed.Fixture.PackageService.RemovePublisherKeyAsync(key.Id, "alice"));
        await Assert.That(ex!.Message).Contains("pending approval");

        var build = await bed.BuildAsync("1.0.0");
        await bed.Fixture.ReleaseApprovals.RejectAsync(build.Id, null, null, ReleaseActor.Admin("alice"));
        await Assert.That(await bed.Fixture.PackageService.RemovePublisherKeyAsync(key.Id, "alice")).IsTrue();
    }

    [Test]
    public async Task KeyChanges_AreLogged()
    {
        using var bed = await ReleaseTestBed.CreateAsync();
        using var backup = ReleaseKeys.Generate();
        var added = await bed.Fixture.PackageService.AddPublisherKeyAsync(bed.Package.Id, ReleaseKeys.PublicKeyOf(backup).PublicKey,
            "backup", "alice");
        await bed.Fixture.PackageService.RemovePublisherKeyAsync(added.Id, "bob");

        var addedEntry = (await bed.EventsAsync(SecurityEventType.PublisherKeyAdded)).Last();
        var removedEntry = (await bed.EventsAsync(SecurityEventType.PublisherKeyRemoved)).Single();
        await Assert.That((addedEntry.Username, addedEntry.Details)).IsEqualTo(("alice", $"{added.KeyId} (backup)"));
        await Assert.That((removedEntry.Username, removedEntry.PackageId)).IsEqualTo(("bob", ReleaseTestBed.PackageId));
    }

    [Test]
    public async Task AKey_CannotBothUploadAndApprove()
    {
        using var bed = await ReleaseTestBed.CreateAsync();

        await Assert.ThrowsExactlyAsync<ArgumentException>(() => bed.Fixture.AuthService.CreateApiKeyAsync("both", ApiKeyScope.Admin,
            canUpload: true, canApproveReleases: true));
    }
}
