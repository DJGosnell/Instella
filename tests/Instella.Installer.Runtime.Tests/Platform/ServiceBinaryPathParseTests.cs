using System;
using System.Collections.Generic;
using Instella.Core.Platform;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Runtime.Tests.Platform;

/// <summary>
/// <see cref="ServiceBinaryPath.Parse"/> splits an image path read back from the service manager
/// into what <see cref="ServiceBinaryPath.Build"/> was given, so a rollback can write a snapshot back.
/// </summary>
public sealed class ServiceBinaryPathParseTests
{
    public static IEnumerable<Func<(string Exe, string[] Args)>> RoundTrips()
    {
        yield return () => (@"C:\Program Files\App\App.exe", new string[0]);
        yield return () => (@"C:\App\App.exe", new[] { "--service" });
        yield return () => (@"C:\App\App.exe", new[] { "--port", "8080", "with space", "" });
        yield return () => (@"C:\App\App.exe", new[] { "quote\"inside", @"trailing\", @"C:\dir with space\" });
        yield return () => (@"C:\App\App.exe", new[] { @"a\\b", "tab\there" });
    }

    [Test]
    [MethodDataSource(nameof(RoundTrips))]
    public async Task Parse_InvertsBuild(string exe, string[] args)
    {
        var (parsedExe, parsedArgs) = ServiceBinaryPath.Parse(ServiceBinaryPath.Build(exe, args));

        await Assert.That(parsedExe).IsEqualTo(exe);
        await Assert.That(parsedArgs).IsEquivalentTo(args, CollectionOrdering.Matching);
    }

    [Test]
    public async Task AnUnquotedExecutable_EndsAtTheFirstSpace()
    {
        var (exe, args) = ServiceBinaryPath.Parse(@"C:\Windows\System32\svchost.exe -k netsvcs");

        await Assert.That(exe).IsEqualTo(@"C:\Windows\System32\svchost.exe");
        await Assert.That(args).IsEquivalentTo(new[] { "-k", "netsvcs" }, CollectionOrdering.Matching);
    }
}
