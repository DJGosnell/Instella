using System;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Installation.Builders;

namespace Instella.Installer.Runtime.Tests.Installation;

public class StepBuilderValidationTests
{
    [Test]
    public async Task Build_Throws_When_Execute_Not_Set()
    {
        var sb = StepBuilder.Create("step-a")
            .UseTrackedRollback();

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => sb.Build());
        await Assert.That(ex!.Message).Contains("Execute");
    }

    [Test]
    public async Task Build_Throws_When_No_Rollback_Mode_Chosen()
    {
        var sb = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok));

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => sb.Build());
        await Assert.That(ex!.Message).Contains("exactly one");
    }

    [Test]
    public async Task Build_Throws_When_Rollback_And_UseTrackedRollback_Both_Chosen()
    {
        var sb = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .Rollback((ctx, ct) => Task.CompletedTask)
            .UseTrackedRollback();

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => sb.Build());
        await Assert.That(ex!.Message).Contains("mutually exclusive");
    }

    [Test]
    public void Build_Throws_When_Rollback_And_NoRollbackNeeded_Both_Chosen()
    {
        var sb = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .Rollback((ctx, ct) => Task.CompletedTask)
            .NoRollbackNeeded("safe");

        Assert.ThrowsExactly<InvalidOperationException>(() => sb.Build());
    }

    [Test]
    public void Build_Throws_When_All_Three_Rollback_Modes_Chosen()
    {
        var sb = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .Rollback((ctx, ct) => Task.CompletedTask)
            .UseTrackedRollback()
            .NoRollbackNeeded("safe");

        Assert.ThrowsExactly<InvalidOperationException>(() => sb.Build());
    }

    [Test]
    public async Task Build_Succeeds_With_Explicit_Rollback()
    {
        var sb = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .Rollback((ctx, ct) => Task.CompletedTask);

        var spec = sb.Build();
        await Assert.That(spec.Name).IsEqualTo("step-a");
        await Assert.That(spec.RollbackMode).IsEqualTo(RollbackMode.Explicit);
    }

    [Test]
    public async Task Build_Succeeds_With_UseTrackedRollback()
    {
        var spec = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .UseTrackedRollback()
            .Build();

        await Assert.That(spec.RollbackMode).IsEqualTo(RollbackMode.Tracked);
    }

    [Test]
    public async Task Build_Succeeds_With_NoRollbackNeeded()
    {
        var spec = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("idempotent log line");

        var built = spec.Build();
        await Assert.That(built.RollbackMode).IsEqualTo(RollbackMode.None);
    }

    [Test]
    public void NoRollbackNeeded_Rejects_Empty_Reason()
    {
        var sb = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok));

        Assert.ThrowsExactly<ArgumentException>(() => sb.NoRollbackNeeded(""));
    }

    [Test]
    public void PointOfNoReturn_Rejects_Empty_Reason()
    {
        var sb = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok));

        Assert.ThrowsExactly<ArgumentException>(() => sb.PointOfNoReturn(""));
    }

    [Test]
    public async Task PointOfNoReturn_Surfaces_On_Spec()
    {
        var spec = StepBuilder.Create("step-a")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .UseTrackedRollback()
            .PointOfNoReturn("payload extracted")
            .Build();

        await Assert.That(spec.IsPointOfNoReturn).IsTrue();
        await Assert.That(spec.PointOfNoReturnReason).IsEqualTo("payload extracted");
    }

    [Test]
    public void Constructor_Rejects_Empty_Name()
    {
        Assert.ThrowsExactly<ArgumentException>(() => StepBuilder.Create(""));
    }

    [Test]
    public async Task Stage_And_Weight_Defaults_And_Overrides()
    {
        var defaultSpec = StepBuilder.Create("default")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("n/a")
            .Build();
        using (Assert.Multiple())
{
            await Assert.That(defaultSpec.Stage).IsEqualTo(InstallStage.Register);
            await Assert.That(defaultSpec.Weight).IsEqualTo(1);
        }

        var overridden = StepBuilder.Create("override")
            .InStage(InstallStage.Finalize)
            .Weight(7)
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("n/a")
            .Build();
        using (Assert.Multiple())
{
            await Assert.That(overridden.Stage).IsEqualTo(InstallStage.Finalize);
            await Assert.That(overridden.Weight).IsEqualTo(7);
        }
    }

    [Test]
    public async Task When_Predicate_Defaults_To_Always_Run()
    {
        var spec = StepBuilder.Create("step")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("n/a")
            .Build();
        // We don't have an InstallContext here — verify by checking that with no When predicate,
        // ShouldRun returns true even with a null-ish context. Use a real one via TestContextBuilder.
        var ctx = new TestContextBuilder().Build();
        await Assert.That(spec.ShouldRun(ctx)).IsTrue();
    }

    [Test]
    public async Task When_Predicate_Skips_Step()
    {
        var spec = StepBuilder.Create("step")
            .Execute((ctx, p, ct) => Task.FromResult(StepResult.Ok))
            .NoRollbackNeeded("n/a")
            .When(_ => false)
            .Build();

        var ctx = new TestContextBuilder().Build();
        await Assert.That(spec.ShouldRun(ctx)).IsFalse();
    }
}
