using Instella.CLI.Services;

namespace Instella.CLI.Tests;

/// <summary>
/// The CLI's documentation links: callers name docs/ files, the site serves them as .html pages.
/// </summary>
public class InstellaDocsTests
{
    [Test]
    [Arguments("publishing.md", "publishing.html")]
    [Arguments("windows-services.md#updating-a-service", "windows-services.html#updating-a-service")]
    [Arguments("guides/builder.md", "guides/builder.html")]
    [Arguments("publishing.html", "publishing.html")]
    [Arguments("releases/", "releases/")]
    [Arguments("notes.mdx", "notes.mdx")]
    public async Task SitePage_mapsMarkdownToHtml(string page, string expected) =>
        await Assert.That(InstellaDocs.SitePage(page)).IsEqualTo(expected);

    [Test]
    public async Task Page_isUnderTheDocsUrl()
    {
        await Assert.That(InstellaDocs.Page("publishing.md")).IsEqualTo($"{InstellaDocs.Url}/publishing.html");
        await Assert.That(InstellaDocs.Page("distribution-and-signing.md#signing"))
            .IsEqualTo($"{InstellaDocs.Url}/distribution-and-signing.html#signing");
    }
}
