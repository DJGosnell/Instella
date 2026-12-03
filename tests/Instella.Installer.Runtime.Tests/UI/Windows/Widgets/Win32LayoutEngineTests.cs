using System.Collections.Generic;
using Instella.Installer.Runtime.UI.Widgets;
using Instella.Installer.Runtime.UI.Windows.Widgets;

namespace Instella.Installer.Runtime.Tests.UI.Windows.Widgets;

public sealed class Win32LayoutEngineTests
{
    [Test]
    public async Task Compute_singleHeading_producesOneSlotInsidePadding()
    {
        var widgets = new List<Widget> { new Heading("Welcome") };
        var slots = Win32LayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 400, dpi: 96);

        await Assert.That(slots.Count).IsEqualTo(1);
        await Assert.That(slots[0].Widget).IsAssignableTo<Heading>();
        await Assert.That(slots[0].Left).IsEqualTo(16); // content padding at 96 DPI
        await Assert.That(slots[0].Top).IsEqualTo(16);
        await Assert.That(slots[0].Width).IsEqualTo(400 - 32);
        await Assert.That(slots[0].Height).IsEqualTo(40);
    }

    [Test]
    public async Task Compute_multipleWidgets_stacksVerticallyWithGap()
    {
        var widgets = new List<Widget>
        {
            new Heading("Hi"),
            new Paragraph("Short body"),
            new CheckBox("Accept"),
        };
        var slots = Win32LayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 400, dpi: 96);

        await Assert.That(slots.Count).IsEqualTo(3);
        // Heading at y=16, height=40 → next starts at 16 + 40 + 10 = 66
        await Assert.That(slots[1].Top).IsEqualTo(66);
        // Paragraph height is line-based (~20 px for short text), next at 66 + 20 + 10 = 96
        await Assert.That(slots[2].Top).IsEqualTo(96);
    }

    [Test]
    public async Task Compute_withPageHeight_scrollableTextFillsTheSpareHeight()
    {
        // Hand test: the licence box stayed 160 px tall with half the page empty below it.
        var widgets = new List<Widget> { new Heading("Licence"), new ScrollableText("MIT"), new CheckBox("I accept") };

        var fixedSize = Win32LayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 400, dpi: 96);
        var filled = Win32LayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 400, dpi: 96, pageHeightPx: 400);

        await Assert.That(fixedSize[1].Height).IsEqualTo(160).Because("no page height: the design height");
        // 400 - padding 2*16 - gaps 2*10 - heading 40 - checkbox 22 = 286
        await Assert.That(filled[1].Height).IsEqualTo(286);
        await Assert.That(filled[2].Top).IsEqualTo(filled[1].Top + 286 + 10).Because("the checkbox follows the box");
        await Assert.That(filled[2].Top + filled[2].Height).IsEqualTo(400 - 16).Because("the stack ends at the bottom padding");
    }

    [Test]
    public async Task Compute_withPageHeight_leavesPagesWithoutScrollableTextAlone()
    {
        var widgets = new List<Widget> { new Heading("Hi"), new CheckBox("Accept") };

        var slots = Win32LayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 400, dpi: 96, pageHeightPx: 400);

        await Assert.That(slots[1].Top).IsEqualTo(66);
        await Assert.That(slots[1].Height).IsEqualTo(22);
    }

    [Test]
    public async Task Compute_at192Dpi_approximatelyDoublesCoordinates()
    {
        var widgets = new List<Widget> { new Heading("Title") };
        var at96 = Win32LayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 800, dpi: 96);
        var at192 = Win32LayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 800, dpi: 192);

        // At 2x DPI, padding and height double.
        await Assert.That(at192[0].Left).IsEqualTo(at96[0].Left * 2);
        await Assert.That(at192[0].Top).IsEqualTo(at96[0].Top * 2);
        await Assert.That(at192[0].Height).IsEqualTo(at96[0].Height * 2);
    }

    [Test]
    public async Task Compute_hiddenWidget_excludedFromLayout()
    {
        var widgets = new List<Widget>
        {
            new Heading("Visible"),
            new Paragraph("Hidden") { Visible = _ => false },
            new CheckBox("Also visible"),
        };
        var slots = Win32LayoutEngine.Compute(widgets, new PageState(), pageWidthPx: 400, dpi: 96);

        await Assert.That(slots.Count).IsEqualTo(2);
        await Assert.That(slots[0].Widget).IsAssignableTo<Heading>();
        await Assert.That(slots[1].Widget).IsAssignableTo<CheckBox>();
    }

    [Test]
    public async Task ComputeIgnoringVisible_includesHiddenWidgets()
    {
        var widgets = new List<Widget>
        {
            new Heading("A"),
            new Paragraph("B") { Visible = _ => false },
            new CheckBox("C"),
        };
        var slots = Win32LayoutEngine.ComputeIgnoringVisible(widgets, pageWidthPx: 400, dpi: 96);

        await Assert.That(slots.Count).IsEqualTo(3);
        await Assert.That(slots[1].Widget).IsAssignableTo<Paragraph>();
    }

    [Test]
    public async Task Compute_radioGroup_heightScalesWithOptionCount()
    {
        var oneOption = Win32LayoutEngine.Compute(
            new List<Widget> { new RadioGroup("Pick", new[] { new RadioOption("a", "A") }) },
            new PageState(), pageWidthPx: 400, dpi: 96);
        var fourOptions = Win32LayoutEngine.Compute(
            new List<Widget>
            {
                new RadioGroup("Pick", new[]
                {
                    new RadioOption("a", "A"),
                    new RadioOption("b", "B"),
                    new RadioOption("c", "C"),
                    new RadioOption("d", "D"),
                }),
            },
            new PageState(), pageWidthPx: 400, dpi: 96);

        await Assert.That(fourOptions[0].Height).IsGreaterThan(oneOption[0].Height);
    }

    [Test]
    public async Task ComputeTotalHeight_addsTopAndBottomPadding()
    {
        var widgets = new List<Widget> { new Heading("X") };
        var total = Win32LayoutEngine.ComputeTotalHeight(widgets, new PageState(), contentWidthPx: 400, dpi: 96);

        // Two paddings (top + bottom, 16 each) + heading height (40) = 72.
        await Assert.That(total).IsEqualTo(72);
    }

    [Test]
    public async Task Scale_neverReturnsZero_forNonZeroInput()
    {
        // Below 96 DPI, 1 px would round to 0; guard against this to keep
        // borders visible. 10 DPI is absurd but exercises the floor.
        await Assert.That(Win32DpiAware.Scale(1, 10)).IsEqualTo(1);
        await Assert.That(Win32DpiAware.Scale(1, 96)).IsEqualTo(1);
    }

    [Test]
    public async Task Scale_zeroInput_returnsZero()
    {
        await Assert.That(Win32DpiAware.Scale(0, 192)).IsEqualTo(0);
    }

    [Test]
    public async Task Scale_at144Dpi_scalesBy1Point5()
    {
        await Assert.That(Win32DpiAware.Scale(10, 144)).IsEqualTo(15);
        await Assert.That(Win32DpiAware.Scale(20, 144)).IsEqualTo(30);
    }
}
