using Instella.CLI.Services;
using NUnit.Framework;

namespace Instella.CLI.Tests;

/// <summary>
/// The CLI's documentation links: callers name docs/ files, the site serves them as .html pages.
/// </summary>
[TestFixture]
public class InstellaDocsTests
{
    [TestCase("publishing.md", "publishing.html")]
    [TestCase("windows-services.md#updating-a-service", "windows-services.html#updating-a-service")]
    [TestCase("guides/builder.md", "guides/builder.html")]
    [TestCase("publishing.html", "publishing.html")]
    [TestCase("releases/", "releases/")]
    [TestCase("notes.mdx", "notes.mdx")]
    public void SitePage_mapsMarkdownToHtml(string page, string expected) =>
        Assert.That(InstellaDocs.SitePage(page), Is.EqualTo(expected));

    [Test]
    public void Page_isUnderTheDocsUrl()
    {
        Assert.That(InstellaDocs.Page("publishing.md"), Is.EqualTo($"{InstellaDocs.Url}/publishing.html"));
        Assert.That(InstellaDocs.Page("distribution-and-signing.md#signing"),
            Is.EqualTo($"{InstellaDocs.Url}/distribution-and-signing.html#signing"));
    }
}
