using Instella.Core.Trust;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Instella.Server.Services;
using Instella.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using TUnit.Assertions.Enums;

namespace Instella.Server.Tests.Services;

/// <summary>
/// Release approval: which state an upload gets, and the approve and reject rules. Pending builds are
/// invisible to clients until a decision publishes them; nothing but a decision or the delay publishes.
/// </summary>
public sealed class ReleaseApprovalServiceTests
{
    [Test]
    [Arguments(ReleaseApproval.Automatic, false, BuildState.Published, false)]
    [Arguments(ReleaseApproval.Delayed, false, BuildState.Pending, true)]
    [Arguments(ReleaseApproval.Required, false, BuildState.Pending, false)]
    [Arguments(ReleaseApproval.Required, true, BuildState.Draft, false)]
    [Arguments(ReleaseApproval.Delayed, true, BuildState.Draft, false)]
    public async Task InitialState_FollowsTheReleaseApproval(ReleaseApproval approval, bool draft, BuildState expected, bool timer)
    {
        var now = new DateTime(2026, 9, 28, 12, 0, 0, DateTimeKind.Utc);
        var package = new Package { PackageId = "p", DisplayName = "p", ReleaseApproval = approval, ReleaseDelayMinutes = 60 };

        var (state, publishAfter) = ReleaseApprovalService.InitialState(package, draft, now);

        await Assert.That(state).IsEqualTo(expected);
        await Assert.That(publishAfter).IsEqualTo(timer ? now.AddHours(1) : (DateTime?)null);
    }

    [Test]
    public async Task Automatic_PublishesAtOnce()
    {
        using var bed = await ReleaseTestBed.CreateAsync();
        var build = await bed.UploadSignedAsync("1.0.0");

        await Assert.That(build.State).IsEqualTo(BuildState.Published);
        await Assert.That(await bed.LatestAsync()).IsEqualTo("1.0.0");
    }

    [Test]
    public async Task Required_HoldsTheUpload_InvisibleToClients_UntilApproved()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        await bed.UploadSignedAsync("1.0.0");
        bed.Fixture.Db.ChangeTracker.Clear();
        await bed.Fixture.ReleaseApprovals.ApproveAsync((await bed.BuildAsync("1.0.0")).Id,
            ReleaseTestBed.Hash(await bed.BuildAsync("1.0.0")), ReleaseActor.Admin("admin"));

        var build = await bed.UploadSignedAsync("2.0.0");
        await Assert.That(build.State).IsEqualTo(BuildState.Pending);
        await Assert.That(build.PublishAfter).IsNull().Because("Required has no timer");
        await Assert.That(build.UploadedByApiKeyId).IsEqualTo(bed.Uploader.Id);
        await Assert.That(build.UploadedByKeyName).IsEqualTo("ci-upload");

        await Assert.That(await bed.LatestAsync()).IsEqualTo("1.0.0").Because("latest ignores the pending release");
        await Assert.That(await bed.Fixture.PackageService.GetBuildAsync(ReleaseTestBed.PackageId, "2.0.0", TargetOS.Windows, Architecture.X64)).IsNull();
        await Assert.That(await bed.Fixture.PackageService.GetBuildAsync(ReleaseTestBed.PackageId, "2.0.0", TargetOS.Windows, Architecture.X64,
            includeUnpublished: true)).IsNotNull();
        await Assert.That(await bed.Fixture.ReleaseApprovals.CountPendingAsync(bed.Package.Id)).IsEqualTo(1);

        var decision = await bed.Fixture.ReleaseApprovals.ApproveAsync(build.Id, ReleaseTestBed.Hash(build), ReleaseActor.Admin("alice"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.Done).Because(decision.Message);
        await Assert.That((await bed.BuildAsync("2.0.0")).State).IsEqualTo(BuildState.Published);
        await Assert.That(await bed.LatestAsync()).IsEqualTo("2.0.0");
        var approved = (await bed.EventsAsync(SecurityEventType.ReleaseApproved)).Last();
        await Assert.That(approved.Username).IsEqualTo("alice");
        await Assert.That(approved.Details).Contains("2.0.0 windows/x64");
        await Assert.That(await bed.EventsAsync(SecurityEventType.ReleasePending)).IsEmpty().Because("the upload's pending entry is written by the API controller, not the service");
    }

    [Test]
    public async Task Approve_SetsTheReleaseDate_WhenThePendingBuildGoesLive()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var build = await bed.UploadSignedAsync("1.0.0");
        await bed.Fixture.Db.PackageVersions.ExecuteUpdateAsync(u => u.SetProperty(v => v.ReleasedAt, new DateTime(2020, 1, 1)));

        await bed.Fixture.ReleaseApprovals.ApproveAsync(build.Id, ReleaseTestBed.Hash(build), ReleaseActor.Admin("alice"));

        await Assert.That((await bed.BuildAsync("1.0.0")).Version.ReleasedAt).IsGreaterThan(DateTime.UtcNow.AddMinutes(-1));
    }

    [Test]
    public async Task Approve_RefusesAManifestThatWasNotReviewed()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var build = await bed.UploadSignedAsync("1.0.0");

        var decision = await bed.Fixture.ReleaseApprovals.ApproveAsync(build.Id, new string('0', 64), ReleaseActor.Admin("alice"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.ManifestChanged);
        await Assert.That((await bed.BuildAsync("1.0.0")).State).IsEqualTo(BuildState.Pending);
    }

    [Test]
    public async Task Approve_ByTheUploadingKey_IsRefused()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var build = await bed.UploadSignedAsync("1.0.0");

        var decision = await bed.Fixture.ReleaseApprovals.ApproveAsync(build.Id, ReleaseTestBed.Hash(build), ReleaseActor.Key(bed.Uploader, "10.0.0.1"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.SelfApproval);
        await Assert.That((await bed.BuildAsync("1.0.0")).State).IsEqualTo(BuildState.Pending);
    }

    [Test]
    public async Task Approve_ByAnotherKey_IsRecordedWithTheKeyName()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var build = await bed.UploadSignedAsync("1.0.0");
        var (approver, _) = await bed.Fixture.AuthService.CreateApiKeyAsync("laptop", ApiKeyScope.Package, canUpload: false,
            packageId: bed.Package.Id, canApproveReleases: true);

        var decision = await bed.Fixture.ReleaseApprovals.ApproveAsync(build.Id, ReleaseTestBed.Hash(build), ReleaseActor.Key(approver, "10.0.0.2"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.Done).Because(decision.Message);
        var entry = (await bed.EventsAsync(SecurityEventType.ReleaseApproved)).Single();
        await Assert.That((entry.ApiKeyName, entry.IpAddress, entry.Username)).IsEqualTo(("laptop", "10.0.0.2", (string?)null));
    }

    [Test]
    public async Task Approve_ABuildSignedByARemovedKey_IsRefused()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var build = await bed.UploadSignedAsync("1.0.0");
        using var other = ReleaseKeys.Generate();
        await bed.Fixture.PackageService.AddPublisherKeyAsync(bed.Package.Id, ReleaseKeys.PublicKeyOf(other).PublicKey, "backup");
        var ci = await bed.Fixture.Db.PackagePublisherKeys.SingleAsync(k => k.Label == "ci");
        await bed.Fixture.PackageService.RemovePublisherKeyAsync(ci.Id, "admin");

        var decision = await bed.Fixture.ReleaseApprovals.ApproveAsync(build.Id, ReleaseTestBed.Hash(build), ReleaseActor.Admin("alice"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.SignatureRejected);
        await Assert.That(decision.Message).Contains("no longer registered");
    }

    [Test]
    public async Task Approve_ADraft_IsRefused()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var draft = await bed.UploadDraftAsync("1.0.0");

        var decision = await bed.Fixture.ReleaseApprovals.ApproveAsync(draft.Id, ReleaseTestBed.Hash(draft), ReleaseActor.Admin("alice"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.NotAwaiting);
    }

    [Test]
    public async Task Reject_DeletesThePendingBuild_AndItsEmptyVersion_AndTheNumberCanBeUploadedAgain()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var build = await bed.UploadSignedAsync("1.0.0");

        var decision = await bed.Fixture.ReleaseApprovals.RejectAsync(build.Id, ReleaseTestBed.Hash(build), "not ours", ReleaseActor.Admin("alice"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.Done).Because(decision.Message);
        bed.Fixture.Db.ChangeTracker.Clear();
        await Assert.That(await bed.Fixture.Db.VersionBuilds.CountAsync()).IsZero();
        await Assert.That(await bed.Fixture.Db.PackageVersions.CountAsync()).IsZero().Because("the version had no other build");
        await Assert.That(await bed.Fixture.Db.StoredFiles.SumAsync(f => f.ReferenceCount)).IsZero().Because("references released");
        var entry = (await bed.EventsAsync(SecurityEventType.ReleaseRejected)).Single();
        await Assert.That(entry.Details).Contains("reason: not ours").And.Contains("(pending)");

        var again = await bed.UploadSignedAsync("1.0.0");
        await Assert.That(again.State).IsEqualTo(BuildState.Pending).Because("a re-upload needs approval again");
    }

    [Test]
    public async Task Reject_KeepsTheVersion_WhenAnotherPlatformIsPublished()
    {
        using var bed = await ReleaseTestBed.CreateAsync();
        await bed.UploadSignedAsync("1.0.0", TargetOS.Linux);
        await bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(bed.Package.Id, ReleaseApproval.Required, 1440, "admin");
        var build = await bed.UploadSignedAsync("1.0.0");

        await bed.Fixture.ReleaseApprovals.RejectAsync(build.Id, null, null, ReleaseActor.Admin("alice"));

        await Assert.That(await bed.Fixture.Db.PackageVersions.CountAsync()).IsEqualTo(1);
        await Assert.That(await bed.LatestAsync(TargetOS.Linux)).IsEqualTo("1.0.0");
    }

    [Test]
    public async Task Reject_ADraft_DeletesIt()
    {
        using var bed = await ReleaseTestBed.CreateAsync();
        var draft = await bed.UploadDraftAsync("1.0.0");

        var decision = await bed.Fixture.ReleaseApprovals.RejectAsync(draft.Id, null, null, ReleaseActor.Admin("alice"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.Done).Because(decision.Message);
        await Assert.That((await bed.EventsAsync(SecurityEventType.ReleaseRejected)).Single().Details).Contains("(a draft)");
    }

    [Test]
    public async Task Reject_APublishedBuild_IsRefused()
    {
        using var bed = await ReleaseTestBed.CreateAsync();
        var build = await bed.UploadSignedAsync("1.0.0");

        var decision = await bed.Fixture.ReleaseApprovals.RejectAsync(build.Id, null, null, ReleaseActor.Admin("alice"));

        await Assert.That(decision.Status).IsEqualTo(ReleaseDecisionStatus.NotAwaiting);
        await Assert.That(decision.Message).Contains("deprecate or delete");
        await Assert.That(await bed.LatestAsync()).IsEqualTo("1.0.0");
    }

    [Test]
    public async Task ApproveThenReject_OnlyTheFirstDecisionWins()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var build = await bed.UploadSignedAsync("1.0.0");
        using var other = bed.Fixture.ScopeFactory.CreateScope();
        var second = (ReleaseApprovalService)other.ServiceProvider.GetService(typeof(ReleaseApprovalService))!;

        var approve = await bed.Fixture.ReleaseApprovals.ApproveAsync(build.Id, ReleaseTestBed.Hash(build), ReleaseActor.Admin("alice"));
        var reject = await second.RejectAsync(build.Id, ReleaseTestBed.Hash(build), null, ReleaseActor.Admin("bob"));
        var approveAgain = await second.ApproveAsync(build.Id, ReleaseTestBed.Hash(build), ReleaseActor.Admin("bob"));

        await Assert.That((approve.Status, reject.Status, approveAgain.Status)).IsEqualTo((ReleaseDecisionStatus.Done, ReleaseDecisionStatus.NotAwaiting, ReleaseDecisionStatus.NotAwaiting));
        await Assert.That(await bed.EventsAsync(SecurityEventType.ReleaseApproved)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ThreeApprovalsWithinAMinute_LeaveThreeEntries()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var builds = new[]
        {
            await bed.UploadSignedAsync("1.0.0", TargetOS.Windows),
            await bed.UploadSignedAsync("1.0.0", TargetOS.Linux),
            await bed.UploadSignedAsync("1.0.0", TargetOS.MacOS),
        };

        foreach (var build in builds)
            await bed.Fixture.ReleaseApprovals.ApproveAsync(build.Id, ReleaseTestBed.Hash(build), ReleaseActor.Admin("alice"));

        await Assert.That(await bed.EventsAsync(SecurityEventType.ReleaseApproved)).Count().IsEqualTo(3);
        var throttle = new SecurityEventThrottle();
        await Assert.That(throttle.ShouldWrite(SecurityEventType.ReleaseApproved, "1.2.3.4", "p", out _)
                    && throttle.ShouldWrite(SecurityEventType.ReleaseApproved, "1.2.3.4", "p", out _)).IsTrue().Because("the security log never collapses release decisions");
    }

    [Test]
    public async Task SignedDraft_TakesThePackagesReleaseApproval()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        var draft = await bed.UploadDraftAsync("1.0.0");

        var result = await bed.SignDraftAsync(draft);

        await Assert.That(result).IsEqualTo(new DraftPublishResult(BuildState.Pending, null));
        await Assert.That(await bed.LatestAsync()).IsNull().Because("signed, but still waiting for approval");
        var signed = await bed.BuildAsync("1.0.0");
        await Assert.That(signed.ReleaseKeyId).IsEqualTo(ReleaseKeys.PublicKeyOf(bed.Key).KeyId);
        await Assert.That((await bed.Fixture.ReleaseApprovals.ApproveAsync(signed.Id, ReleaseTestBed.Hash(signed), ReleaseActor.Admin("alice"))).Status).IsEqualTo(ReleaseDecisionStatus.Done);
    }

    [Test]
    public async Task SignedDraft_UnderDelayed_StartsTheTimerAtSigning()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Delayed);
        var draft = await bed.UploadDraftAsync("1.0.0");

        var result = await bed.SignDraftAsync(draft);

        await Assert.That(result!.State).IsEqualTo(BuildState.Pending);
        await Assert.That(result.PublishAfter.GetValueOrDefault()).IsEqualTo(DateTime.UtcNow.AddMinutes(1440)).Within(TimeSpan.FromMinutes(1));
    }

    [Test]
    public async Task ListUnpublished_ShowsDraftsAndPending_WithKeyLabels()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        await bed.UploadDraftAsync("1.0.0");
        var pending = await bed.UploadSignedAsync("1.1.0");

        var list = await bed.Fixture.ReleaseApprovals.ListUnpublishedAsync(bed.Package.Id);

        await Assert.That(list.Select(u => (u.Version, u.State))).IsEquivalentTo(new[] { ("1.0.0", BuildState.Draft), ("1.1.0", BuildState.Pending) }, CollectionOrdering.Matching);
        var item = list[1];
        await Assert.That((item.KeyLabel, item.UploadedByKeyName, item.ManifestSha256)).IsEqualTo(("ci", "ci-upload", ReleaseTestBed.Hash(pending)));
        await Assert.That(await bed.Fixture.ReleaseApprovals.GetUnpublishedAsync(ReleaseTestBed.PackageId, "1.1", TargetOS.Windows, Architecture.X64)).IsNotNull();
    }
}
