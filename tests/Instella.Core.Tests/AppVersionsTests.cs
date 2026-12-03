using Instella.Core.Utilities;
using TUnit.Assertions.Enums;

namespace Instella.Core.Tests;

/// <summary>
/// One spelling per version. An installer often carries its assembly version (1.2.0.0) while
/// the release is uploaded as 1.2.0, and <see cref="Version"/> orders 1.3 below 1.3.0, so the
/// same release spelled two ways would pass the anti-downgrade check.
/// </summary>
public class AppVersionsTests
{
    [Test]
    [Arguments("1.2", "1.2.0", "0000000001.0000000002.0000000000.0000000000")]
    [Arguments("1.2.0", "1.2.0", "0000000001.0000000002.0000000000.0000000000")]
    [Arguments("1.2.0.0", "1.2.0", "0000000001.0000000002.0000000000.0000000000")]
    [Arguments("1.2.3.0", "1.2.3", "0000000001.0000000002.0000000003.0000000000")]
    [Arguments("1.2.3.4", "1.2.3.4", "0000000001.0000000002.0000000003.0000000004")]
    [Arguments("10.0.1", "10.0.1", "0000000010.0000000000.0000000001.0000000000")]
    [Arguments("2147483647.0.0", "2147483647.0.0", "2147483647.0000000000.0000000000.0000000000")]
    public async Task TryParse_GivesTheCanonicalFormAndSortKey(string input, string canonical, string sortKey)
    {
        await Assert.That(AppVersions.TryParse(input, out var v)).IsTrue();
        await Assert.That(v!.ToString()).IsEqualTo(canonical);
        await Assert.That(AppVersions.ToCanonicalString(Version.Parse(input))).IsEqualTo(canonical);
        await Assert.That(AppVersions.ToSortKey(v)).IsEqualTo(sortKey);
        await Assert.That(AppVersions.ToSortKey(v).Length).IsEqualTo(43);
    }

    [Test]
    [Arguments("1.2.0.0", "1.2.0")]
    [Arguments("1.2.3.4", "1.2.3.4")]
    [Arguments("1.2", "1.2.0")]
    public async Task Normalize(string input, string expected) =>
        await Assert.That(AppVersions.Normalize(Version.Parse(input))).IsEqualTo(Version.Parse(expected));

    [Test]
    [Arguments("1.3", "1.3.0", 0)]
    [Arguments("1.3.0.0", "1.3", 0)]
    [Arguments("1.3.0.1", "1.3", 1)]
    [Arguments("1.2.9", "1.3", -1)]
    public async Task Compare_UsesCanonicalForms(string a, string b, int sign)
    {
        await Assert.That(Math.Sign(AppVersions.Compare(Version.Parse(a), Version.Parse(b)))).IsEqualTo(sign);
        await Assert.That(AppVersions.Equal(Version.Parse(a), Version.Parse(b))).IsEqualTo(sign == 0);
    }

    [Test]
    [Arguments("v1.0")]
    [Arguments("1.0.0-rc.1")]
    [Arguments("latest")]
    [Arguments(" 1.0")]
    [Arguments("1.0 ")]
    [Arguments("1.2.3.4.5")]
    [Arguments("1")]
    [Arguments("+1.0")]
    [Arguments("1.-1")]
    [Arguments("")]
    [Arguments(null)]
    public async Task TryParse_Refuses(string? input) =>
        await Assert.That(AppVersions.TryParse(input, out _)).IsFalse();

    [Test]
    public async Task SortKeys_OrderLikeVersions()
    {
        string[] versions = ["1.10.0", "1.2.0", "1.2.0.1", "0.9", "2.0", "1.2.1"];
        var byKey = versions.OrderBy(v => AppVersions.ToSortKey(Version.Parse(v)), StringComparer.Ordinal).ToArray();
        var byVersion = versions.OrderBy(v => AppVersions.Normalize(Version.Parse(v))).ToArray();
        await Assert.That(byKey).IsEquivalentTo(byVersion, CollectionOrdering.Matching);
    }
}
