using Instella.Installer.Runtime.UI;

namespace Instella.Installer.Runtime.Tests.UI;

/// <summary>
/// Platform-free tests for the shared preview-marker constants.
/// Platform-specific host banner tests live under <c>UI/Windows/</c>,
/// <c>UI/Linux/</c>, and <c>UI/MacOS/</c>.
/// </summary>
public sealed class PreviewMarkerTests
{
    [Test]
    public async Task DecorateTitle_appendsSuffix_whenPreview()
        => await Assert.That(PreviewMarker.DecorateTitle("Installer", isPreview: true)).IsEqualTo("Installer" + PreviewMarker.TitleSuffix);

    [Test]
    public async Task DecorateTitle_returnsInput_whenNotPreview()
        => await Assert.That(PreviewMarker.DecorateTitle("Installer", isPreview: false)).IsEqualTo("Installer");

    [Test]
    public async Task BannerText_isHumanReadable()
    {
        await Assert.That(PreviewMarker.BannerText).Contains("Preview");
        await Assert.That(PreviewMarker.BannerText).Contains("no changes");
    }

    [Test]
    public async Task BannerHeight_isSmallEnough_toNotObscureContent()
    {
        int bannerHeight = PreviewMarker.BannerHeight;
        await Assert.That(bannerHeight).IsGreaterThan(0);
        await Assert.That(bannerHeight).IsLessThanOrEqualTo(48);
    }
}
