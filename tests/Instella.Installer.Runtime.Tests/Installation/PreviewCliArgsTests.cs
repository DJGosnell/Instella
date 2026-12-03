using Instella.Core.Installation;
using Instella.Installer.Runtime.Builders;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// <see cref="PreviewCliArgsParser"/>: the argv parse
/// surface for all four <c>--preview*</c> flags.
/// </summary>
public sealed class PreviewCliArgsTests
{
    [Test]
    public async Task Parse_bareFlag_setsPresent()
    {
        var result = PreviewCliArgsParser.Parse(new[] { "--preview" });
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.Args!.Value.PreviewFlagPresent).IsTrue();
        await Assert.That(result.Args.Value.Mode).IsEqualTo(InstallerMode.FirstInstall);
        await Assert.That(result.Args.Value.Speed).IsEqualTo(PreviewSpeed.Normal);
        await Assert.That(result.Args.Value.FailAtStep).IsNull();
    }

    [Test]
    public async Task Parse_twoTokenMode_resolvesMode()
    {
        var result = PreviewCliArgsParser.Parse(new[] { "--preview", "--preview-mode", "uninstall" });
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.Args!.Value.Mode).IsEqualTo(InstallerMode.Uninstall);
    }

    [Test]
    public async Task Parse_equalsFormSpeed_resolvesSpeed()
    {
        var result = PreviewCliArgsParser.Parse(new[] { "--preview", "--preview-speed=slow" });
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.Args!.Value.Speed).IsEqualTo(PreviewSpeed.Slow);
    }

    [Test]
    public async Task Parse_caseInsensitiveMode_accepted()
    {
        var result = PreviewCliArgsParser.Parse(new[] { "--PREVIEW", "--Preview-Mode=UPGRADE" });
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.Args!.Value.PreviewFlagPresent).IsTrue();
        await Assert.That(result.Args.Value.Mode).IsEqualTo(InstallerMode.Upgrade);
    }

    [Test]
    public async Task Parse_unknownMode_fails()
    {
        var result = PreviewCliArgsParser.Parse(new[] { "--preview", "--preview-mode=bogus" });
        await Assert.That(result.IsSuccess).IsFalse();
        await Assert.That(result.Error).Contains("bogus");
        await Assert.That(result.Error).Contains("install");
    }

    [Test]
    public async Task Parse_unknownSpeed_fails()
    {
        var result = PreviewCliArgsParser.Parse(new[] { "--preview", "--preview-speed", "turbo" });
        await Assert.That(result.IsSuccess).IsFalse();
        await Assert.That(result.Error).Contains("turbo");
    }

    [Test]
    public async Task Parse_failAt_capturesStepName()
    {
        var result = PreviewCliArgsParser.Parse(new[] { "--preview", "--preview-fail", "extract-payload" });
        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.Args!.Value.FailAtStep).IsEqualTo("extract-payload");
    }

    [Test]
    public async Task Parse_failAt_missingValue_fails()
    {
        var result = PreviewCliArgsParser.Parse(new[] { "--preview", "--preview-fail" });
        await Assert.That(result.IsSuccess).IsFalse();
        await Assert.That(result.Error).Contains("step name");
    }

    [Test]
    public async Task ContainsPreviewFlag_detectsAnywhere()
    {
        await Assert.That(PreviewCliArgsParser.ContainsPreviewFlag(new[] { "--silent", "--preview", "--path", "x" })).IsTrue();
        await Assert.That(PreviewCliArgsParser.ContainsPreviewFlag(new[] { "--path", "x" })).IsFalse();
        await Assert.That(PreviewCliArgsParser.ContainsPreviewFlag(new[] { "--PREVIEW" })).IsTrue();
    }

    [Test]
    public async Task DelayFor_returnsExpectedBuckets()
    {
        await Assert.That(PreviewCliArgsParser.DelayFor(PreviewSpeed.Fast).TotalMilliseconds).IsEqualTo(50);
        await Assert.That(PreviewCliArgsParser.DelayFor(PreviewSpeed.Normal).TotalMilliseconds).IsEqualTo(300);
        await Assert.That(PreviewCliArgsParser.DelayFor(PreviewSpeed.Slow).TotalSeconds).IsEqualTo(1);
    }
}
