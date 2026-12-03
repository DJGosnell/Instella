using System;
using Instella.Installer.Runtime.Builders;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Pins that the four <c>--preview*</c> reserved flags collide with user
/// <c>AddCliFlag&lt;T&gt;</c> attempts the same way <c>--silent</c> and
/// <c>--emit-manifest</c> do.
/// </summary>
public sealed class ReservedCliFlagsPreviewTests
{
    [Test]
    [Arguments("--preview")]
    [Arguments("--preview-mode")]
    [Arguments("--preview-speed")]
    [Arguments("--preview-fail")]
    public async Task AddCliFlag_rejectsReservedPreviewName(string name)
    {
        var builder = new InstallerBuilder();
        builder.WithApp("App", "com.example.app", new Version(1, 0, 0));
        builder.AddCliFlag<string>(name, defaultValue: "");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains(name);
        await Assert.That(ex.Message).Contains("reserved");
    }

    [Test]
    public async Task AddCliFlag_rejectsBareNameNormalizedToReserved()
    {
        // Flag names are normalized: a bare "preview" without leading "--" is
        // still checked against the reserved set.
        var builder = new InstallerBuilder();
        builder.WithApp("App", "com.example.app", new Version(1, 0, 0));
        builder.AddCliFlag<bool>("preview", defaultValue: false);

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => builder.Build());
        await Assert.That(ex!.Message).Contains("--preview");
    }
}
