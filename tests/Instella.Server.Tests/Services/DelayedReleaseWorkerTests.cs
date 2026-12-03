using Instella.Core.Trust;
using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Instella.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Instella.Server.Tests.Services;

/// <summary>
/// Release approval Delayed: the worker publishes a pending release once its stored time has passed
/// (also right after a restart), never before, never one that was decided, and never one whose key
/// was removed.
/// </summary>
public sealed class DelayedReleaseWorkerTests
{
    private ReleaseTestBed _bed = null!;

    [Before(Test)]
    public async Task SetUp() => _bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Delayed);

    [After(Test)]
    public void TearDown() => _bed.Dispose();

    private DelayedReleaseWorker NewWorker() => new(_bed.Fixture.ScopeFactory, NullLogger<DelayedReleaseWorker>.Instance);

    [Test]
    public async Task BeforeTheDelayEnds_NothingIsPublished()
    {
        var build = await _bed.UploadSignedAsync("1.0.0");

        var published = await NewWorker().PublishDueAsync(build.PublishAfter!.Value.AddSeconds(-1), CancellationToken.None);

        await Assert.That(published).IsZero();
        await Assert.That((await _bed.BuildAsync("1.0.0")).State).IsEqualTo(BuildState.Pending);
    }

    [Test]
    public async Task WhenTheDelayEnds_TheReleaseIsPublished_AndLogged()
    {
        var build = await _bed.UploadSignedAsync("1.0.0");

        var published = await NewWorker().PublishDueAsync(build.PublishAfter!.Value, CancellationToken.None);

        await Assert.That(published).IsEqualTo(1);
        var after = await _bed.BuildAsync("1.0.0");
        await Assert.That((after.State, after.PublishAfter)).IsEqualTo((BuildState.Published, (DateTime?)null));
        await Assert.That(await _bed.LatestAsync()).IsEqualTo("1.0.0");
        var entry = (await _bed.EventsAsync(SecurityEventType.ReleaseAutoPublished)).Single();
        await Assert.That((entry.IpAddress, entry.Username, entry.ApiKeyName)).IsEqualTo(("server", (string?)null, (string?)null));
    }

    [Test]
    public async Task AfterARestart_OverdueReleasesArePublishedOnTheFirstPass()
    {
        var build = await _bed.UploadSignedAsync("1.0.0");
        // The server was down past the release's time: a new worker instance starts much later.
        var restartedAt = build.PublishAfter!.Value.AddDays(3);

        await Assert.That(await NewWorker().PublishDueAsync(restartedAt, CancellationToken.None)).IsEqualTo(1);
        await Assert.That(await NewWorker().PublishDueAsync(restartedAt, CancellationToken.None)).IsZero().Because("published once");
        await Assert.That(await _bed.EventsAsync(SecurityEventType.ReleaseAutoPublished)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ARejectedOrApprovedRelease_IsLeftAlone()
    {
        var rejected = await _bed.UploadSignedAsync("1.0.0");
        var approved = await _bed.UploadSignedAsync("1.1.0");
        await _bed.Fixture.ReleaseApprovals.RejectAsync(rejected.Id, null, null, ReleaseActor.Admin("alice"));
        await _bed.Fixture.ReleaseApprovals.ApproveAsync(approved.Id, ReleaseTestBed.Hash(approved), ReleaseActor.Admin("alice"));

        await Assert.That(await NewWorker().PublishDueAsync(DateTime.UtcNow.AddDays(30), CancellationToken.None)).IsZero();
        await Assert.That(await _bed.EventsAsync(SecurityEventType.ReleaseAutoPublished)).IsEmpty();
    }

    [Test]
    public async Task SwitchingToRequired_StopsTheTimer()
    {
        await _bed.UploadSignedAsync("1.0.0");
        await _bed.Fixture.ReleaseApprovals.SetReleaseApprovalAsync(_bed.Package.Id, ReleaseApproval.Required, 1440, "alice");

        await Assert.That(await NewWorker().PublishDueAsync(DateTime.UtcNow.AddDays(30), CancellationToken.None)).IsZero();
        await Assert.That((await _bed.BuildAsync("1.0.0")).State).IsEqualTo(BuildState.Pending);
    }

    [Test]
    public async Task AReleaseSignedByARemovedKey_IsHeldForAPerson()
    {
        var build = await _bed.UploadSignedAsync("1.0.0");
        using var backup = ReleaseKeys.Generate();
        await _bed.Fixture.PackageService.AddPublisherKeyAsync(_bed.Package.Id, ReleaseKeys.PublicKeyOf(backup).PublicKey, "backup");
        var ci = await _bed.Fixture.Db.PackagePublisherKeys.SingleAsync(k => k.Label == "ci");
        await _bed.Fixture.PackageService.RemovePublisherKeyAsync(ci.Id, "alice");

        var published = await NewWorker().PublishDueAsync(build.PublishAfter!.Value.AddMinutes(1), CancellationToken.None);

        await Assert.That(published).IsZero();
        var after = await _bed.BuildAsync("1.0.0");
        await Assert.That((after.State, after.PublishAfter)).IsEqualTo((BuildState.Pending, (DateTime?)null)).Because("timer cancelled");
        await Assert.That((await _bed.EventsAsync(SecurityEventType.ReleaseAutoPublishBlocked)).Single().Details).Contains("no longer registered");
        await Assert.That(await NewWorker().PublishDueAsync(DateTime.UtcNow.AddDays(30), CancellationToken.None)).IsZero();
        await Assert.That(await _bed.EventsAsync(SecurityEventType.ReleaseAutoPublishBlocked)).Count().IsEqualTo(1).Because("logged once");
    }

    [Test]
    public async Task TwoWorkers_PublishARelease_Once()
    {
        var build = await _bed.UploadSignedAsync("1.0.0");
        var due = build.PublishAfter!.Value;

        // Both passes read the build as due; the second one's conditional UPDATE finds it published.
        var first = await _bed.Fixture.ReleaseApprovals.AutoPublishAsync(build.Id, due);
        using var scope = _bed.Fixture.ScopeFactory.CreateScope();
        var second = await ((ReleaseApprovalService)scope.ServiceProvider.GetService(typeof(ReleaseApprovalService))!).AutoPublishAsync(build.Id, due);

        await Assert.That((first, second)).IsEqualTo((true, false));
        await Assert.That(await _bed.EventsAsync(SecurityEventType.ReleaseAutoPublished)).Count().IsEqualTo(1);
    }
}
