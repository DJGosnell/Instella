using Instella.Core.Wire;

namespace Instella.Core.Tests;

public class ChannelNamesTests
{
    // Read through a call so the value is checked at run time; asserting a constant directly is refused by the analyzer.
    private static T Frozen<T>(T value) => value;

    [Test]
    [Arguments("stable", "stable")]
    [Arguments("Beta", "beta")]
    [Arguments(" rc-2 ", "rc-2")]
    [Arguments("a", "a")]
    [Arguments("abcdefghijklmnopqrstuvwxyz012345", "abcdefghijklmnopqrstuvwxyz012345")]
    public async Task Accepted(string input, string expected)
    {
        await Assert.That(ChannelNames.TryNormalize(input, out var channel)).IsTrue();
        await Assert.That(channel).IsEqualTo(expected);
        await Assert.That(ChannelNames.IsValid(input)).IsTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("-beta")]
    [Arguments("beta-")]
    [Arguments("be_ta")]
    [Arguments("bêta")]
    [Arguments("be ta")]
    [Arguments("abcdefghijklmnopqrstuvwxyz0123456")]
    [Arguments(null)]
    public async Task Rejected(string? input)
    {
        await Assert.That(ChannelNames.TryNormalize(input, out var channel)).IsFalse();
        await Assert.That(channel).IsNull();
    }

    [Test]
    public async Task Constants()
    {
        await Assert.That(ChannelNames.Stable).IsEqualTo("stable");
        await Assert.That(ChannelNames.IsValid(ChannelNames.Stable)).IsTrue();
        await Assert.That(Frozen(ChannelNames.MaxLength)).IsEqualTo(32);
    }
}
