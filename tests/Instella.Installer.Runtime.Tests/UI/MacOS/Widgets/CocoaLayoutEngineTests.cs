using System.Collections.Generic;
using Instella.Installer.Runtime.UI.MacOS.Widgets;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI.MacOS.Widgets;

public sealed class CocoaLayoutEngineTests
{
    [Test]
    public async Task Compute_singleHeading_producesOneSlotInsidePadding()
    {
        var widgets = new List<Widget> { new Heading("Welcome") };
        var slots = CocoaLayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 400);

        await Assert.That(slots.Count).IsEqualTo(1);
        await Assert.That(slots[0].Left).IsEqualTo(16);
        await Assert.That(slots[0].Y).IsEqualTo(16);
        await Assert.That(slots[0].Width).IsEqualTo(368);
        await Assert.That(slots[0].Height).IsEqualTo(40);
    }

    [Test]
    public async Task Compute_multipleWidgets_stackWithGap()
    {
        var widgets = new List<Widget>
        {
            new Heading("Hi"),
            new CheckBox("Accept"),
            new CheckBox("Also"),
        };
        var slots = CocoaLayoutEngine.Compute(widgets, new PageState(), 400);

        await Assert.That(slots.Count).IsEqualTo(3);
        await Assert.That(slots[1].Y).IsEqualTo(16 + 40 + 10); // padding + heading + gap
        await Assert.That(slots[2].Y).IsEqualTo(slots[1].Y + 22 + 10);
    }

    [Test]
    public async Task Compute_hiddenWidget_excludedFromLayout()
    {
        var widgets = new List<Widget>
        {
            new Heading("A"),
            new Paragraph("Hidden") { Visible = _ => false },
            new CheckBox("C"),
        };
        var slots = CocoaLayoutEngine.Compute(widgets, new PageState(), 400);

        await Assert.That(slots.Count).IsEqualTo(2);
    }

    [Test]
    public async Task ComputeIgnoringVisible_includesHiddenWidgets()
    {
        var widgets = new List<Widget>
        {
            new Heading("A"),
            new Paragraph("Hidden") { Visible = _ => false },
            new CheckBox("C"),
        };
        var slots = CocoaLayoutEngine.ComputeIgnoringVisible(widgets, 400);

        await Assert.That(slots.Count).IsEqualTo(3);
    }

    [Test]
    public async Task FlipY_invertsTopOriginToBottomOrigin()
    {
        // Top-origin Y=16, slot height 40, panel height 400.
        // Bottom-origin Y should be 400 - 16 - 40 = 344.
        await Assert.That(CocoaLayoutEngine.FlipY(16, 40, 400)).IsEqualTo(344);
    }

    [Test]
    public async Task FlipY_isInvolution()
    {
        const int panelHeight = 500;
        const int slotHeight = 22;

        for (int topY = 0; topY <= panelHeight - slotHeight; topY += 37)
        {
            var bottom = CocoaLayoutEngine.FlipY(topY, slotHeight, panelHeight);
            var flipped = CocoaLayoutEngine.FlipY(bottom, slotHeight, panelHeight);
            await Assert.That(flipped).IsEqualTo(topY);
        }
    }

    [Test]
    public async Task ComputeTotalHeight_addsPaddingAndGaps()
    {
        var widgets = new List<Widget> { new Heading("X"), new CheckBox("Y") };
        var total = CocoaLayoutEngine.ComputeTotalHeight(widgets, new PageState(), 400);

        // 16 + 40 + 10 + 22 + 16 = 104.
        await Assert.That(total).IsEqualTo(104);
    }
}
