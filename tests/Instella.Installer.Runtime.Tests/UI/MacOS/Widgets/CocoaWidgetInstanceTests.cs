using Instella.Installer.Runtime.UI.MacOS.Widgets;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI.MacOS.Widgets;

public sealed class CocoaWidgetInstanceTests
{
    [Test]
    public async Task Properties_exposeConstructorArgs()
    {
        var widget = new FolderPicker("Install to") { Id = "path" };
        var bindings = new[] { new CocoaRadioBinding(100, "a") };

        var instance = new CocoaWidgetInstance(
            widget,
            primaryView: 1,
            rootView: 2,
            browseButtonView: 3,
            radioOptions: bindings,
            image: 4);

        await Assert.That(instance.Widget).IsSameReferenceAs(widget);
        await Assert.That(instance.PrimaryView).IsEqualTo((nint)1);
        await Assert.That(instance.RootView).IsEqualTo((nint)2);
        await Assert.That(instance.BrowseButtonView).IsEqualTo((nint)3);
        await Assert.That(instance.RadioOptions).IsEquivalentTo(bindings);
        await Assert.That(instance.Image).IsEqualTo((nint)4);
    }

    [Test]
    public async Task Dispose_isIdempotent_withEmptyLists()
    {
        var instance = new CocoaWidgetInstance(new Heading("Hi"), 0, 0);
        instance.Dispose();
        await Assert.That(() => instance.Dispose()).ThrowsNothing();
    }

    [Test]
    public async Task Default_radioOptions_isEmpty()
    {
        var instance = new CocoaWidgetInstance(new Paragraph("Body"), 0, 0);
        await Assert.That(instance.RadioOptions.Count).IsEqualTo(0);
        await Assert.That(instance.BrowseButtonView).IsEqualTo((nint)0);
        await Assert.That(instance.Image).IsEqualTo((nint)0);
    }

    [Test]
    public async Task DelegateTargets_startsEmpty_isMutable()
    {
        var instance = new CocoaWidgetInstance(new CheckBox("C") { Id = "c" }, 0, 0);
        await Assert.That(instance.DelegateTargets.Count).IsEqualTo(0);
        instance.DelegateTargets.Add(123);
        await Assert.That(instance.DelegateTargets.Count).IsEqualTo(1);
        instance.Dispose();
    }
}
