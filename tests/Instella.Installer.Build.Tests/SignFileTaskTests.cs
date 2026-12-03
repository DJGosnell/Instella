using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Instella.Installer.Build.Tasks;
using Microsoft.Build.Framework;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Build.Tests;

/// <summary>
/// The task that signs the online installer (<c>InstellaEnabled=false</c>). A fake sign
/// command writes a <c>.sig</c> file next to its target, as in the payload task's tests.
/// </summary>
public sealed class SignFileTaskTests
{
    private string _tempDir = null!;

    [Before(Test)]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"instella-sign-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [After(Test)]
    public void TearDown()
    {
        try { Directory.Delete(_tempDir, recursive: true); }
        catch { /* best effort */ }
    }

    [Test]
    public async Task Execute_withASignCommand_signsTheFile()
    {
        var exe = Exe();
        var task = new SignFile { BuildEngine = new Engine(), FilePath = exe, SignCommand = "echo signed> \"{0}.sig\"" };

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(File.Exists(exe + ".sig")).IsTrue();
    }

    [Test]
    public async Task Execute_withoutASignCommand_signsNothing()
    {
        var exe = Exe();
        var task = new SignFile { BuildEngine = new Engine(), FilePath = exe, SignCommand = "" };

        await Assert.That(task.Execute()).IsTrue();
        await Assert.That(Directory.GetFiles(_tempDir)).IsEquivalentTo(new[] { exe }, CollectionOrdering.Matching);
    }

    [Test]
    [Arguments("echo no placeholder")]
    [Arguments("exit 3 {0}")]
    public async Task Execute_aBadSignCommand_failsWithINSTELLA0204(string command)
    {
        var engine = new Engine();
        var task = new SignFile { BuildEngine = engine, FilePath = Exe(), SignCommand = command };

        await Assert.That(task.Execute()).IsFalse();
        await Assert.That(engine.Errors.Select(e => e.Code)).Contains("INSTELLA0204");
    }

    [Test]
    public async Task Execute_aMissingFile_fails()
    {
        var engine = new Engine();
        var task = new SignFile { BuildEngine = engine, FilePath = Path.Combine(_tempDir, "missing.exe"), SignCommand = "echo x> \"{0}.sig\"" };

        await Assert.That(task.Execute()).IsFalse();
        await Assert.That(engine.Errors).Count().IsEqualTo(1);
    }

    private string Exe()
    {
        var path = Path.Combine(_tempDir, "Installer.exe");
        File.WriteAllBytes(path, [0x4D, 0x5A, 0x90, 0x00]);
        return path;
    }

    private sealed class Engine : IBuildEngine
    {
        public List<BuildErrorEventArgs> Errors { get; } = new();
        public bool ContinueOnError => false;
        public int LineNumberOfTaskNode => 0;
        public int ColumnNumberOfTaskNode => 0;
        public string ProjectFileOfTaskNode => string.Empty;

        public bool BuildProjectFile(string projectFileName, string[] targetNames, System.Collections.IDictionary globalProperties, System.Collections.IDictionary targetOutputs) => true;
        public void LogCustomEvent(CustomBuildEventArgs e) { }
        public void LogErrorEvent(BuildErrorEventArgs e) => Errors.Add(e);
        public void LogMessageEvent(BuildMessageEventArgs e) { }
        public void LogWarningEvent(BuildWarningEventArgs e) { }
    }
}
