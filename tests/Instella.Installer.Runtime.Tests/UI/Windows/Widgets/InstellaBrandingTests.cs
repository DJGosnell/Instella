using System;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Runners;
using Instella.Installer.Runtime.UI;
using Instella.Installer.Runtime.UI.Widgets;
using Instella.Installer.Runtime.UI.Windows;
using Instella.Installer.Runtime.UI.Windows.Widgets;
using TUnit.Core.Enums;
using TUnit.Core.Executors;

namespace Instella.Installer.Runtime.Tests.UI.Windows.Widgets;

/// <summary>The Instella logo: embedded resources, the fallback window icon and the Welcome brand image.</summary>
public sealed class InstellaBrandingTests
{
    [Test]
    public async Task TheIconAndLogo_AreEmbedded()
    {
        await Assert.That(InstellaBranding.ReadIcon()).IsNotNull().And.IsNotEmpty();
        using var logo = typeof(InstellaBranding).Assembly.GetManifestResourceStream(InstellaBranding.LogoResource);
        await Assert.That(logo).IsNotNull();
    }

    [Test]
    [Arguments(16, 16)]
    [Arguments(30, 32)]
    [Arguments(32, 32)]
    [Arguments(200, 256)]
    [Arguments(512, 256)]
    public async Task SelectImage_PicksTheSmallestAtLeastAsBig_ElseTheBiggest(int size, int expected)
    {
        var ico = InstellaBranding.ReadIcon()!;

        var image = Win32Branding.SelectImage(ico, size);

        await Assert.That(image).IsNotNull();
        var entry = Enumerable.Range(0, BitConverter.ToUInt16(ico, 4))
            .Select(i => (Width: ico[6 + (16 * i)] == 0 ? 256 : ico[6 + (16 * i)], Offset: BitConverter.ToInt32(ico, 6 + (16 * i) + 12)))
            .Single(e => e.Offset == image!.Value.Offset);
        await Assert.That(entry.Width).IsEqualTo(expected);
    }

    [Test]
    public async Task SelectImage_RefusesAMalformedFile()
    {
        await Assert.That(Win32Branding.SelectImage([], 32)).IsNull();
        await Assert.That(Win32Branding.SelectImage([0, 0, 2, 0, 1, 0], 32)).IsNull().Because("a cursor, not an icon");
        var truncated = InstellaBranding.ReadIcon()!.AsSpan(0, 200).ToArray();
        await Assert.That(Win32Branding.SelectImage(truncated, 32)).IsNull().Because("an image beyond the end of the file");
    }

    [Test]
    [RunOn(OS.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task FallbackIcon_IsCreated()
    {
        var icon = Win32Branding.CreateFallbackIcon(32);

        await Assert.That(icon).IsNotEqualTo((nint)0);
        Win32.DestroyIcon(icon);
    }

    [Test]
    [Arguments(256, 256, 64, 64, 64, 64)]
    [Arguments(200, 100, 64, 64, 64, 32)]
    [Arguments(32, 32, 64, 64, 32, 32)]
    [Arguments(256, 256, 0, 0, 256, 256)]
    public async Task FitWithin_ScalesDownOnly_KeepingTheAspectRatio(int w, int h, int maxW, int maxH, int expectedW, int expectedH)
    {
        await Assert.That(GdiPlusImageLoader.FitWithin(w, h, maxW, maxH)).IsEqualTo((expectedW, expectedH));
    }

    [Test]
    [RunOn(OS.Windows)]
    [STAThreadExecutor]
    [SupportedOSPlatform("windows")]
    public async Task Logo_LoadsScaledToTheSlot()
    {
        // A STATIC control crops an image bigger than its slot: the 256 px logo must be scaled.
        using var bitmap = GdiPlusImageLoader.Load(InstellaBranding.Logo, 500, 64, Win32Branding.DialogBackgroundArgb());

        await Assert.That(bitmap).IsNotNull();
        await Assert.That((bitmap!.Width, bitmap.Height)).IsEqualTo((64, 64));
    }

    [Test]
    public async Task WelcomePage_ShowsTheInstellaLogo_ByDefault()
    {
        var page = InteractivePages.BuildWelcomePage(Config(b => { }));

        var image = page.Widgets.OfType<BrandImage>().Single();
        await Assert.That(page.Widgets[0]).IsSameReferenceAs(image).Because("the logo is at the top");
        await Assert.That(image.Source).IsSameReferenceAs(InstellaBranding.Logo);
        await Assert.That(image.MaxHeight).IsEqualTo(InteractivePages.WelcomeBrandImageHeight);
    }

    [Test]
    public async Task WelcomePage_ShowsTheAuthorsImage_OrNone()
    {
        var own = ImageSource.FromBytes([1, 2, 3]);

        var custom = InteractivePages.BuildWelcomePage(Config(b => b.WithBrandImage(own)));
        var none = InteractivePages.BuildWelcomePage(Config(b => b.WithBrandImage(null)));

        await Assert.That(custom.Widgets.OfType<BrandImage>().Single().Source).IsSameReferenceAs(own);
        await Assert.That(none.Widgets.OfType<BrandImage>()).IsEmpty();
    }

    private static FrozenConfig Config(Action<InstallerBuilder> configure)
    {
        var b = new InstallerBuilder();
        b.WithApp("Brand Test", "com.example.brand", new Version(1, 0, 0));
        configure(b);
        return ((InstellaInstallerImpl)b.Build()).ConfigForTests;
    }
}
