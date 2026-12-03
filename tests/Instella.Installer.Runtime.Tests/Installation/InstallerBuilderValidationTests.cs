using System;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Builders;

namespace Instella.Installer.Runtime.Tests.Installation;

public sealed class InstallerBuilderValidationTests
{
    [Test]
    public async Task Build_withoutWithApp_throws()
    {
        var builder = InstellaInstaller.Create();
        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("WithApp");
    }

    [Test]
    public async Task WithApp_AssemblyVersion_IsRecordedWithoutAZeroRevision()
    {
        var config = ((InstellaInstallerImpl)InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 2, 0, 0))
            .Build()).ConfigForTests;
        await Assert.That(config.AppVersion).IsEqualTo(new Version(1, 2, 0));
        await Assert.That(config.AppVersion.ToString()).IsEqualTo("1.2.0").Because("matches `instella upload --version 1.2.0`");
    }

    // ---- download tokens ----

    [Test]
    [Arguments("abc")]
    [Arguments("idt_short")]
    [Arguments("Bearer idt_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task WithDownloadToken_RefusesSomethingThatIsNotAToken(string token)
    {
        var ex = Assert.ThrowsExactly<ArgumentException>(() => new InstallerBuilder().WithDownloadToken(token));
        await Assert.That(ex!.Message).StartsWith("not a download token (idt_");
    }

    [Test]
    public async Task WithDownloadToken_NeedsWithServer()
    {
        var b = new InstallerBuilder().WithApp("App", "com.app", new Version(1, 0, 0)).WithDownloadToken("idt_" + new string('A', 43));

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => b.Build());
        await Assert.That(ex!.Message).Contains("WithDownloadToken(...) needs WithServer(...)");
    }

    [Test]
    public async Task Build_withOnlyWithApp_succeeds()
    {
        var installer = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .Build();
        await Assert.That(installer).IsNotNull();
    }

    [Test]
    public async Task Build_rejectsDuplicateStepNames()
    {
        var builder = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .AddStep("mine", sb => sb
                .InStage(InstallStage.Register)
                .Execute((_, _, _) => System.Threading.Tasks.Task.FromResult(StepResult.Ok))
                .NoRollbackNeeded("test"))
            .AddStep("mine", sb => sb
                .InStage(InstallStage.Register)
                .Execute((_, _, _) => System.Threading.Tasks.Task.FromResult(StepResult.Ok))
                .NoRollbackNeeded("test"));

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("duplicate step name");
    }

    [Test]
    public async Task Build_rejectsReservedCliFlag_silent()
    {
        var builder = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .AddCliFlag<bool>("--silent");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("reserved");
    }

    [Test]
    public async Task Build_rejectsReservedCliFlag_noHyphenPrefix()
    {
        // User may leave off the leading "--"; validator normalizes.
        var builder = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .AddCliFlag<string>("path", defaultValue: "");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("--path");
    }

    [Test]
    public async Task Build_allowsNonReservedCliFlag()
    {
        await Assert.That(() => InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .AddCliFlag<string>("--license-key")
            .Build()).ThrowsNothing();
    }

    [Test]
    public async Task Build_allowsMultipleDistinctSteps()
    {
        await Assert.That(() => InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .AddStep("step-a", sb => sb
                .Execute((_, _, _) => System.Threading.Tasks.Task.FromResult(StepResult.Ok))
                .NoRollbackNeeded("test"))
            .AddStep("step-b", sb => sb
                .Execute((_, _, _) => System.Threading.Tasks.Task.FromResult(StepResult.Ok))
                .NoRollbackNeeded("test"))
            .Build()).ThrowsNothing();
    }

    [Test]
    public async Task Create_yieldsIndependentBuilders()
    {
        var a = InstellaInstaller.Create();
        var b = InstellaInstaller.Create();
        await Assert.That(a).IsNotSameReferenceAs(b);
    }

    [Test]
    public void WithApp_rejectsEmptyName()
    {
        Assert.ThrowsExactly<ArgumentException>(() =>
            InstellaInstaller.Create().WithApp("", "id", new Version(1, 0)));
    }

    [Test]
    public void WithApp_rejectsNullVersion()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            InstellaInstaller.Create().WithApp("Name", "id", null!));
    }
}
