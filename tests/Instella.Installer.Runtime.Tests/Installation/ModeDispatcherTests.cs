using System.Reflection;
using Instella.Core.Installation;
using TUnit.Core.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Validates the arg-string → <see cref="InstallerMode"/> dispatch table. The
/// dispatcher type is internal; access via reflection through the
/// <c>InternalsVisibleTo</c> declared in <c>Instella.Installer.Runtime.csproj</c>.
/// </summary>
public sealed class ModeDispatcherTests
{
    private static readonly Assembly RuntimeAsm = typeof(Instella.Installer.Runtime.Builders.InstellaInstaller).Assembly;
    private static readonly System.Type DispatcherType =
        RuntimeAsm.GetType("Instella.Installer.Runtime.Runners.ModeDispatcher", throwOnError: true)!;
    private static readonly System.Type ResultType =
        RuntimeAsm.GetType("Instella.Installer.Runtime.Runners.DispatchResult", throwOnError: true)!;
    private static readonly System.Type KindType =
        RuntimeAsm.GetType("Instella.Installer.Runtime.Runners.DispatchKind", throwOnError: true)!;

    private static object Resolve(string[] args, bool? siblingManifestProbe = null)
    {
        var method = DispatcherType.GetMethod("Resolve", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;
        return method.Invoke(null, new object?[] { args, siblingManifestProbe })!;
    }

    private static InstallerMode ModeOf(object result) => (InstallerMode)ResultType.GetProperty("Mode")!.GetValue(result)!;
    private static string? PathOf(object result) => (string?)ResultType.GetProperty("InstallPath")!.GetValue(result);
    private static bool SilentOf(object result) => (bool)ResultType.GetProperty("IsSilent")!.GetValue(result)!;
    private static object KindOf(object result) => ResultType.GetProperty("Kind")!.GetValue(result)!;

    [Test]
    public async Task ServiceUpdate_IsAlwaysSilent()
    {
        // Session 0 has no desktop: an updater started by a service never shows a window or a
        // message box, even when --silent is missing.
        var r = Resolve(new[] { "--update", "--app-path", @"C:\App", "--app-exe", "App.exe", "--from-version", "1.0",
            "--to-version", "1.1", "--service-update" });
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.Update);
        await Assert.That(SilentOf(r)).IsTrue();
    }

    [Test]
    public async Task Help_short_circuits()
    {
        var r = Resolve(new[] { "--help" });
        await Assert.That(KindOf(r).ToString()).IsEqualTo("Help");
    }

    [Test]
    public async Task Help_alternateForms()
    {
        foreach (var arg in new[] { "-h", "-?", "/?" })
        {
            var r = Resolve(new[] { arg });
            await Assert.That(KindOf(r).ToString()).IsEqualTo("Help").Because($"form: {arg}");
        }
    }

    [Test]
    public async Task Uninstall_flag_setsMode()
    {
        var r = Resolve(new[] { "--uninstall", "--path", "C:\\app" });
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.Uninstall);
        await Assert.That(PathOf(r)).IsEqualTo("C:\\app");
    }

    [Test]
    [RunOn(OS.Windows)]
    public async Task Path_TrailingBackslash_IsStripped()
    {
        var r = Resolve(new[] { "--uninstall", "--path", @"D:\Apps\QN\" });
        await Assert.That(PathOf(r)).IsEqualTo(@"D:\Apps\QN");
    }

    [Test]
    public async Task Path_Relative_IsRootedAgainstTheCurrentDirectory()
    {
        var r = Resolve(new[] { "--install", "--path", "apps" });
        await Assert.That(PathOf(r)).IsEqualTo(System.IO.Path.Combine(System.Environment.CurrentDirectory, "apps"));
    }

    [Test]
    public async Task Path_DevicePath_IsInvalid()
    {
        var r = Resolve(new[] { "--install", "--path", @"\\?\C:\x" });
        await Assert.That(KindOf(r).ToString()).IsEqualTo("Invalid");
        await Assert.That((string?)ResultType.GetProperty("Problem")!.GetValue(r)).Contains("device path");
    }

    [Test]
    public async Task ExtraArgs_AreTheAppsAndNeverChangeTheMode()
    {
        var r = Resolve(new[] { "--update", "--app-path", "X", "--extra-args", "--uninstall", "--path", "Y", "--help" });
        await Assert.That(KindOf(r).ToString()).IsEqualTo("Mode");
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.Update);
        await Assert.That(PathOf(r)).IsNull();
        await Assert.That(SilentOf(r)).IsFalse();
    }

    [Test]
    public async Task Silent_flag_is_recorded()
    {
        var r = Resolve(new[] { "--silent" }, siblingManifestProbe: false);
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.FirstInstall);
        await Assert.That(SilentOf(r)).IsTrue();
    }

    [Test]
    public async Task NoArgs_noSibling_defaultsFirstInstall()
    {
        var r = Resolve(System.Array.Empty<string>(), siblingManifestProbe: false);
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.FirstInstall);
    }

    [Test]
    public async Task NoArgs_withSibling_defaultsManage()
    {
        var r = Resolve(System.Array.Empty<string>(), siblingManifestProbe: true);
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.Manage);
    }

    [Test]
    public async Task Manage_flag_is_explicit()
    {
        var r = Resolve(new[] { "--manage" });
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.Manage);
    }

    [Test]
    public async Task Cleanup_flag_is_explicit()
    {
        var r = Resolve(new[] { "--cleanup", "--path", "C:\\app" });
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.Cleanup);
        await Assert.That(PathOf(r)).IsEqualTo("C:\\app");
    }

    [Test]
    public async Task Update_flag_is_explicit()
    {
        var r = Resolve(new[] { "--update" });
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.Update);
    }

    [Test]
    public async Task Install_flag_is_explicit()
    {
        var r = Resolve(new[] { "--install" });
        await Assert.That(ModeOf(r)).IsEqualTo(InstallerMode.FirstInstall);
    }

    [Test]
    public async Task Path_equals_form_is_parsed()
    {
        var r = Resolve(new[] { "--manage", "--path=D:\\apps\\MyApp" });
        await Assert.That(PathOf(r)).IsEqualTo("D:\\apps\\MyApp");
    }
}
