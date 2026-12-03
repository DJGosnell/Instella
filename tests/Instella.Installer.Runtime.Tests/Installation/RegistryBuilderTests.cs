using System;
using System.Linq;
using System.Reflection;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Builders;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Validates the registry fluent surface: OnWindows lambda runs only on
/// Windows, AddRegistryKey + RegistryKeyBuilder setters accumulate
/// RegistryWriteSpec entries on the FrozenConfig (inspected via reflection
/// through InternalsVisibleTo), and non-Windows platforms skip the block.
/// </summary>
public sealed class RegistryBuilderTests
{
    private static readonly Assembly RuntimeAsm = typeof(InstallerBuilder).Assembly;
    private static readonly Type FrozenConfigType = RuntimeAsm.GetType("Instella.Installer.Runtime.Builders.FrozenConfig", throwOnError: true)!;
    private static readonly Type ImplType = RuntimeAsm.GetType("Instella.Installer.Runtime.Builders.InstellaInstallerImpl", throwOnError: true)!;

    private static object GetConfig(IInstellaInstaller installer)
    {
        var configField = ImplType.GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!;
        return configField.GetValue(installer)!;
    }

    private static System.Collections.IList GetWrites(IInstellaInstaller installer)
    {
        var config = GetConfig(installer);
        var prop = FrozenConfigType.GetProperty("RegistryWrites")!;
        return (System.Collections.IList)prop.GetValue(config)!;
    }

    [Test]
    public async Task OnWindows_onWindowsPlatform_appliesRegistryWrites()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Test only meaningful on Windows");
            return;
        }

        var installer = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .OnWindows(w => w.AddRegistryKey(RegistryHive.CurrentUser, "Software\\TestApp", k => k
                .SetString("InstallDir", "C:\\apps\\test")
                .SetDWord("Version", 100)))
            .Build();

        var writes = GetWrites(installer);
        await Assert.That(writes.Count).IsEqualTo(2);
    }

    [Test]
    public async Task OnLinux_onNonLinuxPlatform_skipsDelegate()
    {
        if (OperatingSystem.IsLinux())
        {
            Skip.Test("Test only meaningful off Linux");
            return;
        }

        var wasInvoked = false;
        InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .OnLinux(_ => { wasInvoked = true; })
            .Build();

        await Assert.That(wasInvoked).IsFalse();
    }

    [Test]
    public async Task RegistryKeyBuilder_staticOverloads_storeInstellaRegistryValueKind()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Test only meaningful on Windows");
            return;
        }

        var installer = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .OnWindows(w => w.AddRegistryKey(RegistryHive.CurrentUser, "Software\\TestApp", k => k
                .SetString("A", "x")
                .SetExpandString("B", "%PATH%")
                .SetDWord("C", 1)
                .SetQWord("D", 2L)
                .SetMultiString("E", new[] { "one", "two" })
                .SetBinary("F", new byte[] { 1, 2 })))
            .Build();

        var writes = GetWrites(installer);
        await Assert.That(writes.Count).IsEqualTo(6);

        // Inspect kinds using reflection on RegistryWriteSpec.Kind.
        var specType = RuntimeAsm.GetType("Instella.Installer.Runtime.Builders.RegistryWriteSpec", throwOnError: true)!;
        var kindProp = specType.GetProperty("Kind")!;
        var kinds = writes.Cast<object>().Select(s => kindProp.GetValue(s)!.ToString()).ToArray();
        await Assert.That(kinds).IsEquivalentTo(new string?[] { "String", "ExpandString", "DWord", "QWord", "MultiString", "Binary" }, CollectionOrdering.Matching);
    }

    [Test]
    public void AddRegistryKey_rejectsEmptyKeyPath()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip.Test("Test only meaningful on Windows");
            return;
        }

        var builder = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0));

        Assert.ThrowsExactly<ArgumentException>(() => builder.OnWindows(w =>
            w.AddRegistryKey(RegistryHive.CurrentUser, "", k => k.SetString("x", "y"))));
    }

    [Test]
    public async Task NoOnWindowsCall_yieldsEmptyRegistryWrites()
    {
        var installer = InstellaInstaller.Create()
            .WithApp("TestApp", "com.test.app", new Version(1, 0, 0))
            .Build();

        var writes = GetWrites(installer);
        await Assert.That(writes.Count).IsEqualTo(0);
    }
}
