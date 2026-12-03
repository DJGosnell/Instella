using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Instella.Installer.Runtime.Migrations;
using TUnit.Core.Enums;

namespace Instella.Installer.Runtime.Tests.AppUpgrade;

/// <summary>
/// <see cref="ProcessProgramRunner.RunCapturedAsync"/> with real processes (<c>cmd.exe</c>): output
/// capture per stream, exit codes, closed stdin, the timeout and a program that cannot start.
/// </summary>
[RunOn(OS.Windows)]
internal class ProcessProgramRunnerTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    private static ProgramStart Start(string exe, params string[] args) =>
        new(exe, args, Path.GetTempPath(), new Dictionary<string, string> { ["INSTELLA_TEST_VALUE"] = "from-the-runner" });

    [Test]
    public async Task StdoutAndStderr_AreCapturedLineByLine_WithTheExitCode()
    {
        var lines = new List<(ProgramStream, string)>();
        var exit = await ProcessProgramRunner.Instance.RunCapturedAsync(
            Start(Cmd, "/c", "echo first& echo ##instella progress 50 half& echo oops 1>&2& echo %INSTELLA_TEST_VALUE%& exit /b 3"),
            (s, l) => lines.Add((s, l)), TimeSpan.FromMinutes(1), CancellationToken.None);

        await Assert.That(exit.ExitCode).IsEqualTo(3);
        await Assert.That(exit.Notes).IsEmpty().Because("the program was put in a job object");
        await Assert.That(lines).Contains((ProgramStream.Output, "first"));
        await Assert.That(lines).Contains((ProgramStream.Output, "##instella progress 50 half"));
        await Assert.That(lines).Contains((ProgramStream.Output, "from-the-runner")).Because("the environment is passed");
        await Assert.That(lines).Contains((ProgramStream.Error, "oops "));
    }

    [Test]
    [NotInParallel("Environment")]
    public async Task UnsetVariables_AreNotInherited()
    {
        const string name = "INSTELLA_TEST_INHERITED";
        var saved = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, "leaked");
        try
        {
            var lines = new List<string>();
            await ProcessProgramRunner.Instance.RunCapturedAsync(
                new ProgramStart(Cmd, ["/c", "echo [%INSTELLA_TEST_INHERITED%]"], Path.GetTempPath(), new Dictionary<string, string>(), Unset: [name]),
                (_, l) => lines.Add(l), TimeSpan.FromMinutes(1), CancellationToken.None);
            await Assert.That(lines).Contains("[%INSTELLA_TEST_INHERITED%]").Because("cmd leaves an undefined variable as written");
            await Assert.That(lines).DoesNotContain("[leaked]");
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, saved);
        }
    }

    [Test]
    public async Task TheWorkingDirectory_IsTheOneGiven()
    {
        var dir = Directory.CreateTempSubdirectory("instella-cwd-").FullName;
        try
        {
            var lines = new List<string>();
            await ProcessProgramRunner.Instance.RunCapturedAsync(
                new ProgramStart(Cmd, ["/c", "cd"], dir, new Dictionary<string, string>()),
                (_, l) => lines.Add(l), TimeSpan.FromMinutes(1), CancellationToken.None);
            await Assert.That(lines).Contains(dir);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Stdin_IsClosed_SoAProgramThatReadsItDoesNotWait()
    {
        var findstr = Path.Combine(Environment.SystemDirectory, "findstr.exe");
        var clock = Stopwatch.StartNew();
        var exit = await ProcessProgramRunner.Instance.RunCapturedAsync(
            Start(findstr, "x"), (_, _) => { }, TimeSpan.FromSeconds(30), CancellationToken.None);
        await Assert.That(exit.ExitCode).IsEqualTo(1).Because("findstr found nothing on an empty stdin");
        await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(20));
    }

    [Test]
    public async Task ATimeout_EndsTheProgram_AndThrows()
    {
        var clock = Stopwatch.StartNew();
        var ex = await Assert.ThrowsExactlyAsync<TimeoutException>(() => ProcessProgramRunner.Instance.RunCapturedAsync(
            Start(Cmd, "/c", "ping -n 60 127.0.0.1"), (_, _) => { }, TimeSpan.FromSeconds(1), CancellationToken.None));
        await Assert.That(ex!.Message).Contains("did not finish within 1 second(s)");
        await Assert.That(clock.Elapsed).IsLessThan(TimeSpan.FromSeconds(30)).Because("the tree was ended, not waited for");
    }

    [Test]
    public async Task AMissingProgram_CannotStart()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe");
        var ex = await Assert.ThrowsExactlyAsync<ProgramStartException>(() => ProcessProgramRunner.Instance.RunCapturedAsync(
            Start(missing), (_, _) => { }, TimeSpan.FromSeconds(10), CancellationToken.None));
        await Assert.That(ex!.Reason).Contains("does not exist");
    }

    [Test]
    public async Task AFileThatIsNotAProgram_CannotStart()
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe");
        // Empty, not text: Windows runs a text file named .exe as a 16-bit image and shows a modal
        // "Unsupported 16-Bit Application" box; an empty file fails with ERROR_BAD_EXE_FORMAT, no UI.
        File.WriteAllBytes(file, []);
        try
        {
            await Assert.ThrowsExactlyAsync<ProgramStartException>(() => ProcessProgramRunner.Instance.RunCapturedAsync(
                Start(file), (_, _) => { }, TimeSpan.FromSeconds(10), CancellationToken.None));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
