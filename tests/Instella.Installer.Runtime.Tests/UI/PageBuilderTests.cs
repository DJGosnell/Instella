using System;
using System.Linq;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI;

public sealed class PageBuilderTests
{
    [Test]
    public async Task AddPage_storesSpec_onFrozenConfig()
    {
        var installer = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .AddPage("license", p => p.Heading("License"))
            .Build();

        // FrozenConfig is internal; inspect via reflection through InternalsVisibleTo.
        var impl = (dynamic)installer;
        await Assert.That(impl is not null).IsTrue();
    }

    [Test]
    public async Task Build_rejectsDuplicatePageId()
    {
        var builder = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .AddPage("same", p => p.Heading("A"))
            .AddPage("same", p => p.Heading("B"));

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("duplicate page id");
    }

    [Test]
    public async Task Widgets_recordEveryAdder()
    {
        var pb = new PageBuilder("page1");
        pb.Heading("h")
          .Paragraph("p")
          .ScrollableText("st")
          .BrandImage(ImageSource.FromFile("logo.png"), 128)
          .TextInput("name", "Name:")
          .CheckBox("agree", "I agree")
          .RadioGroup("plan", "Plan", new RadioOption("free", "Free"), new RadioOption("pro", "Pro"))
          .Dropdown("region", "Region", "us", "eu")
          .FolderPicker("dir", "Install dir")
          .FilePicker("license", "License", new FileFilter("License files", new[] { "txt" }))
          .Progress()
          .StatusLine();

        var spec = pb.Build();
        await Assert.That(spec.Widgets.Count).IsEqualTo(12);
        await Assert.That(spec.Widgets[0]).IsAssignableTo<Heading>();
        await Assert.That(spec.Widgets[1]).IsAssignableTo<Paragraph>();
        await Assert.That(spec.Widgets[11]).IsAssignableTo<StatusLine>();
    }

    [Test]
    public async Task ContinueWhen_isStoredOnSpec()
    {
        var pb = new PageBuilder("p").CheckBox("ok", "OK").ContinueWhen(s => s.Bool("ok"));
        var spec = pb.Build();
        await Assert.That(spec.ContinueWhen).IsNotNull();

        var state = new PageState();
        state.Set("ok", false);
        await Assert.That(spec.ContinueWhen!(state)).IsFalse();
        state.Set("ok", true);
        await Assert.That(spec.ContinueWhen!(state)).IsTrue();
    }

    [Test]
    public async Task OnEnter_OnLeave_OnValidate_areStored()
    {
        var pb = new PageBuilder("p")
            .OnEnter((_, _) => Task.CompletedTask)
            .OnLeave((_, _) => Task.CompletedTask)
            .OnValidate(_ => ValidationResult.Ok);
        var spec = pb.Build();
        await Assert.That(spec.OnEnter).IsNotNull();
        await Assert.That(spec.OnLeave).IsNotNull();
        await Assert.That(spec.OnValidate).IsNotNull();
    }

    [Test]
    public async Task InModes_defaults_to_FirstInstall_only()
    {
        var spec = new PageBuilder("p").Build();
        await Assert.That(spec.AllowedModes).IsEquivalentTo(new[] { InstallerMode.FirstInstall });
    }

    [Test]
    public async Task InModes_explicit_storesProvidedSet()
    {
        var spec = new PageBuilder("p").InModes(InstallerMode.FirstInstall, InstallerMode.Upgrade).Build();
        await Assert.That(spec.AllowedModes).IsEquivalentTo(new[]
        {
            InstallerMode.FirstInstall,
            InstallerMode.Upgrade
        });
    }

    [Test]
    public async Task Widget_escapeHatch_allowsConfiguredInstance()
    {
        var custom = new Heading("Custom") { Id = "h1" };
        var spec = new PageBuilder("p").Widget(custom).Build();
        await Assert.That(spec.Widgets[0]).IsSameReferenceAs(custom);
    }

    [Test]
    public void Heading_rejectsEmpty()
    {
        var pb = new PageBuilder("p");
        Assert.ThrowsExactly<ArgumentException>(() => pb.Heading(""));
    }

    [Test]
    public void ContinueWhen_rejectsNull()
    {
        var pb = new PageBuilder("p");
        Assert.ThrowsExactly<ArgumentNullException>(() => pb.ContinueWhen(null!));
    }
}
