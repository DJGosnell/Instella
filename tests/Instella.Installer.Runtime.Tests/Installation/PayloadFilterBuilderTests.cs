using System;
using Instella.Core.Manifest;
using Instella.Installer.Runtime.Builders;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Exercises <c>.WithPayloadFilter(...)</c> on the fluent
/// builder, the <see cref="PayloadFilterBuilder"/> API, and the preset
/// expansion. Checks that filter state flows through to the frozen
/// config and projects into the emitted manifest.
/// </summary>
public sealed class PayloadFilterBuilderTests
{
    private static InstallerBuilder MinimalBuilder()
    {
        var impl = new InstallerBuilder();
        impl.WithApp("PayloadFilterTest", "com.example.filter", new Version(1, 0, 0));
        return impl;
    }

    [Test]
    public async Task WithoutCall_payloadFilterIsNull()
    {
        var installer = MinimalBuilder().Build();
        var config = InstallerBuilderProbeAccess.FrozenConfig(installer);
        await Assert.That(config.PayloadFilter).IsNull().Because("No filter authored → FrozenConfig.PayloadFilter is null so the task takes the fast path.");
    }

    [Test]
    public async Task WithPayloadFilter_onlyIncludes_flowsToFrozenConfig()
    {
        var installer = MinimalBuilder()
            .WithPayloadFilter(f => f.Include("**/*.dll", "**/*.exe"))
            .Build();
        var config = InstallerBuilderProbeAccess.FrozenConfig(installer);
        await Assert.That(config.PayloadFilter).IsNotNull();
        await Assert.That(config.PayloadFilter!.Include).IsEquivalentTo(new[] { "**/*.dll", "**/*.exe" }, CollectionOrdering.Matching);
        await Assert.That(config.PayloadFilter.Exclude).IsEmpty();
    }

    [Test]
    public async Task WithPayloadFilter_onlyExcludes_flowsToFrozenConfig()
    {
        var installer = MinimalBuilder()
            .WithPayloadFilter(f => f.Exclude("**/*.pdb"))
            .Build();
        var config = InstallerBuilderProbeAccess.FrozenConfig(installer);
        await Assert.That(config.PayloadFilter).IsNotNull();
        await Assert.That(config.PayloadFilter!.Include).IsEmpty();
        await Assert.That(config.PayloadFilter.Exclude).IsEquivalentTo(new[] { "**/*.pdb" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task WithPayloadFilter_chainedCalls_append()
    {
        var installer = MinimalBuilder()
            .WithPayloadFilter(f => f.Exclude("**/*.pdb"))
            .WithPayloadFilter(f => f.Exclude("**/*.xml"))
            .Build();
        var config = InstallerBuilderProbeAccess.FrozenConfig(installer);
        await Assert.That(config.PayloadFilter!.Exclude).IsEquivalentTo(new[] { "**/*.pdb", "**/*.xml" }, CollectionOrdering.Matching).Because("Second WithPayloadFilter call appends to the same list instead of replacing.");
    }

    [Test]
    public async Task ExcludeDefaults_debugArtifacts_expandsToKnownGlobs()
    {
        var installer = MinimalBuilder()
            .WithPayloadFilter(f => f.ExcludeDefaults(PayloadFilterPreset.DebugArtifacts))
            .Build();
        var config = InstallerBuilderProbeAccess.FrozenConfig(installer);
        await Assert.That(config.PayloadFilter!.Exclude).IsEquivalentTo(new[]
        {
            "**/*.pdb",
            "**/*.xml",
            "**/*.deps.json",
            "**/*.runtimeconfig.dev.json",
        }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ExcludeDefaults_plusCustom_concatenates()
    {
        var installer = MinimalBuilder()
            .WithPayloadFilter(f => f
                .ExcludeDefaults(PayloadFilterPreset.DebugArtifacts)
                .Exclude("**/*.map"))
            .Build();
        var config = InstallerBuilderProbeAccess.FrozenConfig(installer);
        await Assert.That(config.PayloadFilter!.Exclude).Contains("**/*.pdb");
        await Assert.That(config.PayloadFilter.Exclude).Contains("**/*.map");
        await Assert.That(config.PayloadFilter.Exclude).Count().IsEqualTo(5);
    }

    [Test]
    public void Include_withEmptyGlob_throws()
    {
        var impl = MinimalBuilder();
        Assert.ThrowsExactly<ArgumentException>(() =>
            impl.WithPayloadFilter(f => f.Include(" ")));
    }

    [Test]
    public void Exclude_withNullArray_throws()
    {
        var impl = MinimalBuilder();
        Assert.ThrowsExactly<ArgumentNullException>(() =>
            impl.WithPayloadFilter(f => f.Exclude(null!)));
    }

    [Test]
    public void ExpandPreset_unknownValue_throws()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            PayloadFilterBuilder.ExpandPreset((PayloadFilterPreset)999));
    }

    [Test]
    public async Task ToManifest_projectsPayloadFilter()
    {
        var installer = MinimalBuilder()
            .WithPayloadFilter(f => f.Exclude("**/*.pdb"))
            .Build();
        var config = InstallerBuilderProbeAccess.FrozenConfig(installer);
        var manifest = FrozenConfigExtensions.ToManifest(config);
        await Assert.That(manifest.PayloadFilter).IsNotNull();
        await Assert.That(manifest.PayloadFilter!.Exclude).IsEquivalentTo(new[] { "**/*.pdb" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task ToManifest_withoutFilter_leavesNull()
    {
        var installer = MinimalBuilder().Build();
        var config = InstellerBuilderProbeAccess_Null(installer);
        var manifest = FrozenConfigExtensions.ToManifest(config);
        await Assert.That(manifest.PayloadFilter).IsNull();
    }

    // Local helper so test name parses cleanly; wraps the same reach-in used elsewhere.
    private static FrozenConfig InstellerBuilderProbeAccess_Null(IInstellaInstaller installer) =>
        InstallerBuilderProbeAccess.FrozenConfig(installer);
}
