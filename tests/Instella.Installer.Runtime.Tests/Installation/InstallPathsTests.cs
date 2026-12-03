using System;
using System.IO;
using Instella.Installer.Runtime.Runners;
using TUnit.Core.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// The one normalisation of install paths (the uninstall string, target binding and the
/// re-install probe all compare folders): <c>D:\Apps\QN\</c> once became <c>D:\Apps\QN"</c>
/// on the uninstall command line.
/// </summary>
public class InstallPathsTests
{
    [Test]
    [Arguments(@"D:\Apps\QN\", @"D:\Apps\QN")]
    [Arguments(@"D:\Apps\QN\\", @"D:\Apps\QN")]
    [Arguments(@"D:\Apps\QN", @"D:\Apps\QN")]
    [Arguments(@"C:\", @"C:\")]
    [Arguments(@"C:\a\..\b", @"C:\b")]
    [Arguments(@"C:/Apps/QN/", @"C:\Apps\QN")]
    [RunOn(OS.Windows)]
    public async Task Normalizes(string raw, string expected)
    {
        await Assert.That(InstallPaths.TryNormalize(raw, requireRooted: true, out var path, out var problem)).IsTrue().Because(problem ?? "");
        await Assert.That(path).IsEqualTo(expected);
    }

    [Test]
    public async Task RelativePath_IsRootedAgainstTheCurrentDirectory_WhenAllowed()
    {
        await Assert.That(InstallPaths.TryNormalize("apps" + Path.DirectorySeparatorChar + "qn", requireRooted: false, out var path, out _)).IsTrue();
        await Assert.That(path).IsEqualTo(Path.Combine(Environment.CurrentDirectory, "apps", "qn"));
    }

    [Test]
    public async Task RelativePath_IsRefused_WhenARootIsRequired()
    {
        await Assert.That(InstallPaths.TryNormalize("apps", requireRooted: true, out _, out var problem)).IsFalse();
        await Assert.That(problem).Contains("not a full folder path");
    }

    [Test]
    [Arguments(@"\\?\C:\x")]
    [Arguments(@"\\.\C:\x")]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments(null)]
    public async Task Refused(string? raw)
    {
        await Assert.That(InstallPaths.TryNormalize(raw, requireRooted: false, out var path, out var problem)).IsFalse();
        await Assert.That(path).IsNull();
        await Assert.That(problem).IsNotEmpty();
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task SameFolder_IgnoresCaseOnWindows() =>
        await Assert.That(InstallPaths.SameFolder(@"C:\Apps\QN", @"c:\apps\qn")).IsTrue();

    [Test]
    [ExcludeOn(OS.Windows)]
    public async Task SameFolder_IsCaseSensitiveElsewhere() =>
        await Assert.That(InstallPaths.SameFolder("/opt/QN", "/opt/qn")).IsFalse();
}
