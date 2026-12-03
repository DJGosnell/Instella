using System;
using Instella.Installer.Runtime.UI.Widgets;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.UI;

public sealed class WidgetRecordTests
{
    [Test]
    public async Task Heading_equality_basedOnText()
    {
        var a = new Heading("Welcome");
        var b = new Heading("Welcome");
        await Assert.That(a).IsEqualTo(b);
    }

    [Test]
    public async Task Heading_inequality_whenTextDiffers()
    {
        var a = new Heading("Welcome");
        var b = new Heading("Hello");
        await Assert.That(a).IsNotEqualTo(b);
    }

    [Test]
    public async Task TextInput_withExpression_updatesLabel()
    {
        var original = new TextInput("Name") { Id = "full-name" };
        var updated = original with { Label = "Full name" };
        await Assert.That(updated.Label).IsEqualTo("Full name");
        await Assert.That(updated.Id).IsEqualTo("full-name");
        await Assert.That(original.Label).IsEqualTo("Name"); // records are immutable
    }

    [Test]
    public async Task Widget_Visible_isOptional()
    {
        var w = new Heading("Static");
        await Assert.That(w.Visible).IsNull();
        await Assert.That(w.Enabled).IsNull();
    }

    [Test]
    public async Task Widget_Visible_predicateRunsAgainstPageState()
    {
        var state = new PageState();
        state.Set("show", true);

        var w = new Paragraph("Body") { Visible = s => s.Bool("show") };
        await Assert.That(w.Visible!(state)).IsTrue();

        state.Set("show", false);
        await Assert.That(w.Visible!(state)).IsFalse();
    }

    [Test]
    public async Task BrandImage_defaultMaxHeight_is96()
    {
        var w = new BrandImage(ImageSource.FromFile("logo.png"));
        await Assert.That(w.MaxHeight).IsEqualTo(96);
    }

    [Test]
    public async Task BrandImage_customMaxHeight_isStored()
    {
        var w = new BrandImage(ImageSource.FromFile("logo.png"), MaxHeight: 128);
        await Assert.That(w.MaxHeight).IsEqualTo(128);
    }

    [Test]
    public async Task RadioGroup_carriesOptionsList()
    {
        var w = new RadioGroup("Edition", new[]
        {
            new RadioOption("free", "Free"),
            new RadioOption("pro", "Pro"),
        });
        await Assert.That(w.Options.Count).IsEqualTo(2);
        await Assert.That(w.Options[1].Label).IsEqualTo("Pro");
    }

    [Test]
    public async Task FileFilter_carriesExtensions()
    {
        var filter = new FileFilter("Images", new[] { "png", "jpg" });
        await Assert.That(filter.Extensions).IsEquivalentTo(new[] { "png", "jpg" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ProgressAndStatusLine_needNoConstructorArgs()
    {
        await Assert.That(() => { _ = new Progress(); _ = new StatusLine(); }).ThrowsNothing();
    }
}
