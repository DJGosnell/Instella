using System.Collections.Generic;
using Instella.Installer.Runtime.UI.Linux.Widgets;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Tests.UI.Linux.Widgets;

public sealed class GtkLayoutEngineTests
{
    [Test]
    public async Task DescribeLayout_preservesWidgetOrder()
    {
        var widgets = new List<Widget>
        {
            new Heading("First"),
            new Paragraph("Second"),
            new CheckBox("Third"),
        };

        var slots = GtkLayoutEngine.DescribeLayout(widgets, new PageState());

        await Assert.That(slots.Count).IsEqualTo(3);
        await Assert.That(slots[0].Widget).IsAssignableTo<Heading>();
        await Assert.That(slots[1].Widget).IsAssignableTo<Paragraph>();
        await Assert.That(slots[2].Widget).IsAssignableTo<CheckBox>();
        await Assert.That(slots[0].Index).IsEqualTo(0);
        await Assert.That(slots[2].Index).IsEqualTo(2);
    }

    [Test]
    public async Task DescribeLayout_flagsCompoundWidgets()
    {
        var widgets = new List<Widget>
        {
            new Heading("H"),
            new TextInput("Name"),
            new FolderPicker("Install to"),
            new RadioGroup("Flavour", new[] { new RadioOption("a", "A") }),
            new Dropdown("Lang", new[] { "en" }),
            new CheckBox("Accept"),
        };

        var slots = GtkLayoutEngine.DescribeLayout(widgets, new PageState());

        await Assert.That(slots[0].IsCompound).IsFalse();     // Heading
        await Assert.That(slots[1].IsCompound).IsTrue();      // TextInput
        await Assert.That(slots[2].IsCompound).IsTrue();      // FolderPicker
        await Assert.That(slots[3].IsCompound).IsTrue();      // RadioGroup
        await Assert.That(slots[4].IsCompound).IsTrue();      // Dropdown
        await Assert.That(slots[5].IsCompound).IsFalse();     // CheckBox
    }

    [Test]
    public async Task DescribeLayout_reportsVisibilityPerWidget()
    {
        var widgets = new List<Widget>
        {
            new Heading("Shown"),
            new Paragraph("Hidden") { Visible = _ => false },
            new CheckBox("Shown too"),
        };

        var slots = GtkLayoutEngine.DescribeLayout(widgets, new PageState());

        await Assert.That(slots[0].Visible).IsTrue();
        await Assert.That(slots[1].Visible).IsFalse();
        await Assert.That(slots[2].Visible).IsTrue();
        // Unlike Win32, hidden widgets still appear in the slot list
        // because GTK reflows automatically when set_visible toggles.
        await Assert.That(slots.Count).IsEqualTo(3);
    }

    [Test]
    public async Task LayoutConstants_matchDesignIntent()
    {
        // These numbers feed directly into gtk_widget_set_margin_* and
        // gtk_box_new(..., spacing). Changes are visible in rendered
        // output, so tests pin them.
        int contentPadding = GtkLayoutEngine.ContentPadding;
        int verticalSpacing = GtkLayoutEngine.VerticalSpacing;
        int labelToControlSpacing = GtkLayoutEngine.LabelToControlSpacing;
        int horizontalRowSpacing = GtkLayoutEngine.HorizontalRowSpacing;
        int scrollableTextMinHeight = GtkLayoutEngine.ScrollableTextMinHeight;
        await Assert.That(contentPadding).IsEqualTo(16);
        await Assert.That(verticalSpacing).IsEqualTo(10);
        await Assert.That(labelToControlSpacing).IsEqualTo(4);
        await Assert.That(horizontalRowSpacing).IsEqualTo(6);
        await Assert.That(scrollableTextMinHeight).IsEqualTo(160);
    }

    [Test]
    public async Task IsCompound_classifiesEveryConcreteWidget()
    {
        // Every widget record in the closed hierarchy must be classified
        // deterministically so the factory doesn't drop one silently.
        await Assert.That(GtkLayoutEngine.IsCompound(new Heading(""))).IsFalse();
        await Assert.That(GtkLayoutEngine.IsCompound(new Paragraph(""))).IsFalse();
        await Assert.That(GtkLayoutEngine.IsCompound(new ScrollableText(""))).IsFalse();
        await Assert.That(GtkLayoutEngine.IsCompound(new CheckBox(""))).IsFalse();
        await Assert.That(GtkLayoutEngine.IsCompound(new Progress())).IsFalse();
        await Assert.That(GtkLayoutEngine.IsCompound(new StatusLine())).IsFalse();
        await Assert.That(GtkLayoutEngine.IsCompound(new TextInput(""))).IsTrue();
        await Assert.That(GtkLayoutEngine.IsCompound(new Dropdown("", new[] { "x" }))).IsTrue();
        await Assert.That(GtkLayoutEngine.IsCompound(new FolderPicker(""))).IsTrue();
        await Assert.That(GtkLayoutEngine.IsCompound(new FilePicker("", new[] { new FileFilter("all", new[] { "*" }) }))).IsTrue();
        await Assert.That(GtkLayoutEngine.IsCompound(new RadioGroup("", new[] { new RadioOption("a", "A") }))).IsTrue();
    }
}
