using Instella.Core.Platform;

namespace Instella.Installer.Testing.Tests;

public class InMemoryRegistryTests
{
    [Test]
    public async Task Set_then_Get_roundtrips_string()
    {
        var reg = new InMemoryRegistry();
        reg.Set(RegistryHive.CurrentUser, "Software\\Example", "Name", InstellaRegistryValueKind.String, "hello");

        await Assert.That(reg.Get(RegistryHive.CurrentUser, "Software\\Example", "Name")).IsEqualTo("hello");
    }

    [Test]
    public async Task Set_overwrites_existing_value()
    {
        var reg = new InMemoryRegistry();
        reg.Set(RegistryHive.CurrentUser, "K", "V", InstellaRegistryValueKind.String, "one");
        reg.Set(RegistryHive.CurrentUser, "K", "V", InstellaRegistryValueKind.String, "two");

        await Assert.That(reg.Get(RegistryHive.CurrentUser, "K", "V")).IsEqualTo("two");
        await Assert.That(reg.Snapshot().Count).IsEqualTo(1);
    }

    [Test]
    public async Task Hives_are_isolated()
    {
        var reg = new InMemoryRegistry();
        reg.Set(RegistryHive.CurrentUser, "K", "V", InstellaRegistryValueKind.String, "user");
        reg.Set(RegistryHive.LocalMachine, "K", "V", InstellaRegistryValueKind.String, "machine");

        await Assert.That(reg.Get(RegistryHive.CurrentUser, "K", "V")).IsEqualTo("user");
        await Assert.That(reg.Get(RegistryHive.LocalMachine, "K", "V")).IsEqualTo("machine");
        await Assert.That(reg.Snapshot().Count).IsEqualTo(2);
    }

    [Test]
    public async Task Key_paths_match_case_insensitively()
    {
        var reg = new InMemoryRegistry();
        reg.Set(RegistryHive.CurrentUser, "Software\\Example", "Name", InstellaRegistryValueKind.String, "x");

        await Assert.That(reg.Get(RegistryHive.CurrentUser, "SOFTWARE\\EXAMPLE", "Name")).IsEqualTo("x");
        await Assert.That(reg.Contains(RegistryHive.CurrentUser, "software\\example")).IsTrue();
    }

    [Test]
    public async Task Delete_removes_named_value()
    {
        var reg = new InMemoryRegistry();
        reg.Set(RegistryHive.CurrentUser, "K", "V", InstellaRegistryValueKind.String, "x");

        await Assert.That(reg.Delete(RegistryHive.CurrentUser, "K", "V")).IsTrue();
        await Assert.That(reg.Get(RegistryHive.CurrentUser, "K", "V")).IsNull();
        await Assert.That(reg.Contains(RegistryHive.CurrentUser, "K")).IsFalse();
    }

    [Test]
    public async Task Delete_returns_false_when_value_absent()
    {
        var reg = new InMemoryRegistry();
        await Assert.That(reg.Delete(RegistryHive.CurrentUser, "K", "V")).IsFalse();
    }

    [Test]
    public async Task DeleteKey_removes_every_value()
    {
        var reg = new InMemoryRegistry();
        reg.Set(RegistryHive.CurrentUser, "K", "V1", InstellaRegistryValueKind.String, "a");
        reg.Set(RegistryHive.CurrentUser, "K", "V2", InstellaRegistryValueKind.DWord, 42);
        reg.Set(RegistryHive.CurrentUser, "Other", "V", InstellaRegistryValueKind.String, "keep");

        await Assert.That(reg.DeleteKey(RegistryHive.CurrentUser, "K")).IsTrue();
        await Assert.That(reg.Contains(RegistryHive.CurrentUser, "K")).IsFalse();
        await Assert.That(reg.Get(RegistryHive.CurrentUser, "Other", "V")).IsEqualTo("keep");
    }

    [Test]
    public async Task Snapshot_surfaces_full_entries()
    {
        var reg = new InMemoryRegistry();
        reg.Set(RegistryHive.CurrentUser, "K", "A", InstellaRegistryValueKind.DWord, 1);
        reg.Set(RegistryHive.LocalMachine, "L", "B", InstellaRegistryValueKind.String, "s");

        var snapshot = reg.Snapshot();
        await Assert.That(snapshot.Count).IsEqualTo(2);
        await Assert.That(snapshot.Any(r => r.Hive == RegistryHive.CurrentUser && r.Kind == InstellaRegistryValueKind.DWord)).IsTrue();
        await Assert.That(snapshot.Any(r => r.Hive == RegistryHive.LocalMachine && r.Value is string s && s == "s")).IsTrue();
    }
}
