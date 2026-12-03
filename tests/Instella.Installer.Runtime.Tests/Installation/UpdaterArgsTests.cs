using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Instella.Core.Platform.Windows;
using Instella.Core.Update;

namespace Instella.Installer.Runtime.Tests.Installation;

/// <summary>The updater's command line round-trips, including across the process boundary.</summary>
public partial class UpdaterArgsTests
{
    private static readonly string[] Tricky =
    [
        "plain", "with space", @"C:\Program Files\Acme\", "quote\"inside", @"trailing\\", "--looks-like-a-flag",
        "--extra-args", "", "tab\there", @"\\server\share\", "ünïcödé", "a=b", "-x",
    ];

    [Test]
    [MatrixDataSource]
    public async Task Parse_OfToArgumentList_IsIdentity([MatrixRange<int>(0, 199)] int seed)
    {
        var original = RandomWithServiceUpdate(seed);
        var parsed = UpdaterArgs.Parse(original.ToArgumentList());
        await Assert.That(parsed).IsEqualTo(original).Because($"seed {seed}");
    }

    [Test]
    [MatrixDataSource]
    public async Task RoundTrip_AcrossTheWindowsProcessBoundary([MatrixRange<int>(0, 49)] int seed)
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("CommandLineToArgvW is Windows-only");
        var original = RandomWithServiceUpdate(seed);

        var commandLine = "instella.exe " + WindowsCommandLine.Join(original.ToArgumentList());
        var parsed = UpdaterArgs.Parse(SplitWithShell32(commandLine).Skip(1).ToArray());

        await Assert.That(parsed).IsEqualTo(original).Because($"seed {seed}");
    }

    [Test]
    public async Task ToArgumentList_StartsWithUpdate_AndCarriesNoServerOrPackage()
    {
        var args = Random(1).ToArgumentList();
        await Assert.That(args[0]).IsEqualTo("--update");
        await Assert.That(args).DoesNotContain("--server-url").And.DoesNotContain("--package-id");
        await Assert.That(args).Contains("--restart").Or.Contains("--no-restart").Because("restart is always explicit");
    }

    [Test]
    public async Task Parse_IgnoresOptionsItDoesNotKnow()
    {
        // A newer SDK may add options; a 1.0 stub must still run the update (compatibility.md).
        var args = Random(3) with { ExtraArgs = ["--app-path", "not-this"] };
        var list = args.ToArgumentList().ToList();
        var extra = list.IndexOf("--extra-args");
        list.InsertRange(extra, ["--future-flag", "3", "--another", "--x=y"]);

        await Assert.That(UpdaterArgs.Parse(list)).IsEqualTo(args);
    }

    [Test]
    public async Task Parse_ServiceUpdateFlag_RoundTrips()
    {
        // The SDK's StartServiceUpdateAsync sends --service-update (docs/compatibility.md): the
        // shared parser must read it and the emitter write it back, before --extra-args.
        var list = Random(5).ToArgumentList().ToList();
        var extra = list.IndexOf("--extra-args");
        list.Insert(extra < 0 ? list.Count : extra, "--service-update");

        var parsed = UpdaterArgs.Parse(list);

        await Assert.That(parsed).IsNotNull();
        var emitted = parsed!.ToArgumentList().ToList();
        await Assert.That(emitted).Contains("--service-update").Because("the flag survives Parse -> ToArgumentList");
        var emittedExtra = emitted.IndexOf("--extra-args");
        if (emittedExtra >= 0)
            await Assert.That(emitted.IndexOf("--service-update")).IsLessThan(emittedExtra).Because("the flag is the updater's, not the app's");
        await Assert.That(UpdaterArgs.Parse(emitted)).IsEqualTo(parsed);
        await Assert.That(Random(5).ToArgumentList()).DoesNotContain("--service-update").Because("absent unless set");
    }

    [Test]
    public async Task Parse_RejectsMissingOrMalformedRequiredValues()
    {
        await Assert.That(UpdaterArgs.Parse(["--update", "--app-path", "x", "--app-exe", "a.exe", "--from-version", "1.0"])).IsNull();
        await Assert.That(UpdaterArgs.Parse(["--app-path", "x", "--app-exe", "a", "--from-version", "one", "--to-version", "2.0"])).IsNull();
    }

    /// <summary>
    /// <see cref="Random"/> with <see cref="UpdaterArgs.ServiceUpdate"/> varied too; <see cref="Random"/>
    /// itself leaves it unset, which <see cref="Parse_ServiceUpdateFlag_RoundTrips"/> relies on.
    /// </summary>
    private static UpdaterArgs RandomWithServiceUpdate(int seed) => Random(seed) with { ServiceUpdate = seed % 2 == 0 };

    private static UpdaterArgs Random(int seed)
    {
        var rng = new Random(seed);
        string Pick() => Tricky[rng.Next(Tricky.Length)] + (rng.Next(2) == 0 ? "" : rng.Next(1000).ToString());
        return new UpdaterArgs
        {
            AppPath = Pick(),
            AppExecutable = Pick(),
            FromVersion = new Version(rng.Next(10), rng.Next(10), rng.Next(10)),
            ToVersion = new Version(rng.Next(10), rng.Next(10), rng.Next(10), rng.Next(10)),
            Channel = rng.Next(2) == 0 ? "stable" : Pick(),
            UsePatch = rng.Next(2) == 0,
            PatchSha256 = rng.Next(2) == 0 ? null : new string('a', 64),
            AllowForceClose = rng.Next(2) == 0,
            GracefulTimeout = TimeSpan.FromSeconds(rng.Next(0, 300)),
            Restart = rng.Next(2) == 0,
            RestartCountdown = TimeSpan.FromSeconds(rng.Next(0, 60)),
            Silent = rng.Next(2) == 0,
            Repair = rng.Next(2) == 0,
            ParentPid = rng.Next(2) == 0 ? null : rng.Next(1, 100_000),
            ExtraArgs = Enumerable.Range(0, rng.Next(0, 5)).Select(_ => Pick()).ToList(),
        };
    }

    private static string[] SplitWithShell32(string commandLine)
    {
        var argv = CommandLineToArgvW(commandLine, out var argc);
        try
        {
            var result = new string[argc];
            for (var i = 0; i < argc; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial IntPtr CommandLineToArgvW(string lpCmdLine, out int pNumArgs);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr hMem);
}
