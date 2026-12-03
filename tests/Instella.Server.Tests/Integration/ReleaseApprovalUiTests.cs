using Bunit;
using Instella.Server.Components.Shared;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Services;
using Instella.Server.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;

namespace Instella.Server.Tests.Integration;

/// <summary>
/// The admin UI's release approval: a pending build shows Approve and Reject behind a confirmation,
/// the decision is recorded with the signed-in admin, and the package pane sets the release approval.
/// </summary>
public sealed class ReleaseApprovalUiTests
{
    private BunitContext _ctx = null!;

    [Before(Test)]
    public void SetUp()
    {
        _ctx = new BunitContext();
        _ctx.AddAuthorization().SetAuthorized("alice");
    }

    [After(Test)]
    public void TearDown()
    {
        _ctx.Dispose();
    }

    private void AddServices(ReleaseTestBed bed)
    {
        var fixture = bed.Fixture;
        _ctx.Services.AddSingleton(fixture.PackageService);
        _ctx.Services.AddSingleton(fixture.ReleaseApprovals);
        _ctx.Services.AddSingleton<AppDbContext>(fixture.Db);
        _ctx.Services.AddSingleton(new DownloadTokenService(fixture.Db, new MemoryCache(new MemoryCacheOptions())));
        _ctx.Services.AddSingleton(new PackageTagService(fixture.Db));
    }

    private async Task<IRenderedComponent<BuildProperties>> RenderBuildAsync(ReleaseTestBed bed, VersionBuild uploaded, Action? onChanged = null, Action? onDelete = null)
    {
        var build = (await bed.Fixture.PackageService.GetBuildByIdAsync(uploaded.Id))!;
        return _ctx.Render<BuildProperties>(p => p
            .Add(x => x.Build, build)
            .Add(x => x.Version, build.Version)
            .Add(x => x.Package, build.Version.Package)
            .Add(x => x.OnChanged, () => onChanged?.Invoke())
            .Add(x => x.OnDelete, () => onDelete?.Invoke()));
    }

    [Test]
    public async Task PendingBuild_ApproveAfterConfirmation_PublishesIt_AsTheSignedInAdmin()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        AddServices(bed);
        var uploaded = await bed.UploadSignedAsync("1.0.0");
        var changed = false;

        var cut = await RenderBuildAsync(bed, uploaded, onChanged: () => changed = true);
        await Assert.That(cut.Markup).Contains("Pending approval").And.Contains(ReleaseTestBed.Hash(uploaded));

        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Approve…").Click();
        await Assert.That(cut.Markup).Contains("Installations can update to it");
        await Assert.That((await bed.BuildAsync("1.0.0")).State).IsEqualTo(BuildState.Pending).Because("nothing happens before the confirmation");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Approve").ClickAsync(new());

        await Assert.That(changed).IsTrue();
        await Assert.That((await bed.BuildAsync("1.0.0")).State).IsEqualTo(BuildState.Published);
        await Assert.That((await bed.EventsAsync(SecurityEventType.ReleaseApproved)).Single().Username).IsEqualTo("alice");
    }

    [Test]
    public async Task PendingBuild_RejectWithAReason_DeletesIt()
    {
        using var bed = await ReleaseTestBed.CreateAsync(ReleaseApproval.Required);
        AddServices(bed);
        var uploaded = await bed.UploadSignedAsync("1.0.0");
        var deleted = false;

        var cut = await RenderBuildAsync(bed, uploaded, onDelete: () => deleted = true);
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reject…").Click();
        cut.Find("input.form-control").Change("wrong tag");
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Reject and delete").ClickAsync(new());

        await Assert.That(deleted).IsTrue();
        await Assert.That(await bed.Fixture.Db.VersionBuilds.CountAsync()).IsZero();
        var entry = (await bed.EventsAsync(SecurityEventType.ReleaseRejected)).Single();
        await Assert.That(entry.Username).IsEqualTo("alice");
        await Assert.That(entry.Details).Contains("reason: wrong tag");
    }

    [Test]
    public async Task PublishedBuild_HasNoApprovalButtons()
    {
        using var bed = await ReleaseTestBed.CreateAsync();
        AddServices(bed);
        var uploaded = await bed.UploadSignedAsync("1.0.0");

        var cut = await RenderBuildAsync(bed, uploaded);

        await Assert.That(cut.FindAll("button").Select(b => b.TextContent.Trim())).All(text => !text.StartsWith("Approve", StringComparison.Ordinal) && !text.StartsWith("Reject", StringComparison.Ordinal));
    }

    [Test]
    public async Task PackagePane_SetsReleaseApproval_AndListsWhatAwaitsADecision()
    {
        using var bed = await ReleaseTestBed.CreateAsync();
        AddServices(bed);
        var package = (await bed.Fixture.PackageService.GetPackageByIdAsync(bed.Package.Id))!;

        var cut = _ctx.Render<PackageProperties>(p => p.Add(x => x.Package, package));
        cut.Find("#release-approval").Change(ReleaseApproval.Required.ToString());
        await cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save release approval").ClickAsync(new());

        bed.Fixture.Db.ChangeTracker.Clear();
        await Assert.That((await bed.Fixture.Db.Packages.SingleAsync()).ReleaseApproval).IsEqualTo(ReleaseApproval.Required);
        await Assert.That((await bed.EventsAsync(SecurityEventType.ReleaseApprovalChanged)).Single().Username).IsEqualTo("alice");

        await bed.UploadSignedAsync("1.0.0");
        var reloaded = (await bed.Fixture.PackageService.GetPackageByIdAsync(bed.Package.Id))!;
        cut.Render(p => p.Add(x => x.Package, reloaded));
        await Assert.That(cut.Markup).Contains("Awaiting a decision").And.Contains("pending approval");
    }
}
