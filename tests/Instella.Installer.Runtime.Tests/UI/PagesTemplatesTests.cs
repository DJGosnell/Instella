using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI;

public sealed class PagesTemplatesTests
{
    [Test]
    public async Task License_producesHeadingScrollableTextCheckBox_withContinueWhen()
    {
        var pb = new PageBuilder("license");
        Pages.License("the license text")(pb);
        var spec = pb.Build();

        await Assert.That(spec.Widgets[0]).IsAssignableTo<Heading>();
        await Assert.That(spec.Widgets[1]).IsAssignableTo<ScrollableText>();
        await Assert.That(spec.Widgets[2]).IsAssignableTo<CheckBox>();
        await Assert.That(spec.ContinueWhen).IsNotNull();

        var state = new PageState();
        await Assert.That(spec.ContinueWhen!(state)).IsFalse();
        state.Set("accepted", true);
        await Assert.That(spec.ContinueWhen!(state)).IsTrue();
    }

    [Test]
    public async Task Destination_producesHeadingAndFolderPicker_withPathValidation()
    {
        var pb = new PageBuilder("destination");
        Pages.Destination("C:\\Apps\\Demo")(pb);
        var spec = pb.Build();

        await Assert.That(spec.Widgets[0]).IsAssignableTo<Heading>();
        await Assert.That(spec.Widgets[1]).IsAssignableTo<FolderPicker>();

        var state = new PageState();
        await Assert.That(spec.ContinueWhen!(state)).IsFalse();
        state.Set("path", "C:\\apps\\myapp");
        await Assert.That(spec.ContinueWhen!(state)).IsTrue();
    }

    [Test]
    public async Task ReleaseNotes_hasNoContinueWhen()
    {
        var pb = new PageBuilder("rn");
        Pages.ReleaseNotes("v1.0 — first release")(pb);
        var spec = pb.Build();

        await Assert.That(spec.Widgets[0]).IsAssignableTo<Heading>();
        await Assert.That(spec.Widgets[1]).IsAssignableTo<ScrollableText>();
        await Assert.That(spec.ContinueWhen).IsNull();
    }
}
