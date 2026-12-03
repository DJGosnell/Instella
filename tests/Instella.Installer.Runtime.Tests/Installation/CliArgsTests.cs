using System;
using System.IO;
using System.Reflection;
using Instella.Installer.Runtime.Builders;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>
/// Covers the author-defined command line: typed AddCliFlag declaration, CliArgParser
/// coercion, MapsTo binding, reserved-flag rejection, unsupported-type
/// rejection.
/// </summary>
public sealed class CliArgsTests
{
    private static readonly Assembly RuntimeAsm = typeof(CliArgs).Assembly;
    private static readonly Type ParserType = RuntimeAsm.GetType("Instella.Installer.Runtime.Builders.CliArgParser", throwOnError: true)!;
    private static readonly Type SpecType = RuntimeAsm.GetType("Instella.Installer.Runtime.Builders.CliFlagSpec", throwOnError: true)!;

    private static object NewSpec(string name, Type valueType, object? defaultValue = null, string? mapsTo = null)
    {
        return Activator.CreateInstance(SpecType, name, valueType, defaultValue, (object?)null, mapsTo)!;
    }

    private static CliArgs Parse(string[] args, params object[] specs)
    {
        var list = typeof(System.Collections.Generic.List<>).MakeGenericType(SpecType);
        var listInstance = Activator.CreateInstance(list)!;
        var add = list.GetMethod("Add")!;
        foreach (var s in specs) add.Invoke(listInstance, new[] { s });

        var parse = ParserType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Single(m => m.Name == "Parse" && m.GetParameters().Length == 2);
        return (CliArgs)parse.Invoke(null, new object[] { args, listInstance })!;
    }

    [Test]
    public async Task Parser_parsesStringFlag_spaceSeparated()
    {
        var args = Parse(new[] { "--license-key", "ABC-123" }, NewSpec("--license-key", typeof(string)));
        await Assert.That(args.Get<string>("license-key")).IsEqualTo("ABC-123");
        await Assert.That(args.WasProvided("license-key")).IsTrue();
    }

    [Test]
    public async Task Parser_parsesStringFlag_equalsSeparated()
    {
        var args = Parse(new[] { "--license-key=ABC-123" }, NewSpec("--license-key", typeof(string)));
        await Assert.That(args.Get<string>("license-key")).IsEqualTo("ABC-123");
    }

    [Test]
    public async Task Parser_boolFlag_bareIsTrue()
    {
        var args = Parse(new[] { "--accept" }, NewSpec("--accept", typeof(bool), defaultValue: false));
        await Assert.That(args.Get<bool>("accept")).IsTrue();
    }

    [Test]
    public async Task Parser_boolFlag_noNegatesToFalse()
    {
        var args = Parse(new[] { "--no-accept" }, NewSpec("--accept", typeof(bool), defaultValue: true));
        await Assert.That(args.Get<bool>("accept")).IsFalse();
    }

    [Test]
    public async Task Parser_intFlag_coerces()
    {
        var args = Parse(new[] { "--retries=5" }, NewSpec("--retries", typeof(int), defaultValue: 0));
        await Assert.That(args.Get<int>("retries")).IsEqualTo(5);
    }

    [Test]
    public async Task Parser_stringArray_commaSeparated()
    {
        var args = Parse(new[] { "--features=a,b,c" }, NewSpec("--features", typeof(string[]), defaultValue: Array.Empty<string>()));
        await Assert.That(args.Get<string[]>("features")).IsEquivalentTo(new[] { "a", "b", "c" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task Parser_DirectoryInfo_coerces()
    {
        var args = Parse(new[] { "--dir", "C:\\temp" }, NewSpec("--dir", typeof(DirectoryInfo)));
        await Assert.That(args.Get<DirectoryInfo>("dir")!.FullName).Contains("temp");
    }

    [Test]
    public async Task Parser_silent_isDetected()
    {
        var args = Parse(new[] { "--silent" });
        await Assert.That(args.IsSilent).IsTrue();
    }

    [Test]
    public async Task Parser_defaultValue_usedWhenMissing()
    {
        var args = Parse(System.Array.Empty<string>(), NewSpec("--retries", typeof(int), defaultValue: 3));
        await Assert.That(args.Get<int>("retries")).IsEqualTo(3);
        await Assert.That(args.WasProvided("retries")).IsFalse();
    }

    [Test]
    public async Task Parser_unknownFlag_isIgnored()
    {
        var args = Parse(new[] { "--unknown", "value" }, NewSpec("--known", typeof(string)));
        await Assert.That(args.WasProvided("unknown")).IsFalse();
    }

    [Test]
    public void Build_rejects_unsupportedFlagType()
    {
        var builder = InstellaInstaller.Create()
            .WithApp("Test", "com.test", new Version(1, 0, 0));
        Assert.ThrowsExactly<InvalidOperationException>(() => builder.AddCliFlag<System.Version>("ver"));
    }

    [Test]
    public async Task MapCliFlag_storesMappingOnSpec()
    {
        var installer = InstellaInstaller.Create()
            .WithApp("Test", "com.test", new Version(1, 0, 0))
            .AddCliFlag<string>("--license-key", "")
            .MapCliFlag("--license-key", "license.key")
            .AddPage("license", p => p.TextInput("key", "Licence key"))
            .Build();

        // Inspect FrozenConfig.DeclaredCliFlags via reflection.
        var impl = typeof(InstellaInstaller).Assembly.GetType("Instella.Installer.Runtime.Builders.InstellaInstallerImpl")!;
        var config = impl.GetField("_config", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(installer)!;
        var flags = (System.Collections.IList)config.GetType().GetProperty("DeclaredCliFlags")!.GetValue(config)!;
        await Assert.That(flags.Count).IsEqualTo(1);
        var flag = flags[0]!;
        var mapsTo = flag.GetType().GetProperty("MapsTo")!.GetValue(flag);
        await Assert.That(mapsTo).IsEqualTo("license.key");
    }
}
