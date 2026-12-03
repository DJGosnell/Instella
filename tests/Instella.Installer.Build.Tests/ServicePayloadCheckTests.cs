using System.Linq;
using Instella.Installer.Build.Tasks;

namespace Instella.Installer.Build.Tests;

/// <summary>INSTELLA0105: each declared Windows service's executable must be in the payload.</summary>
public sealed partial class AppendPayloadToSelfTaskTests
{
    private AppendPayloadToSelf ServiceTask(string manifestJson, StubBuildEngine engine, params string[] payload)
    {
        var (exe, manifest, archive) = Fixture(manifestJson);
        var task = NewTask(exe, manifest, archive, engine, names: ["A.exe"]);
        task.PayloadFiles = payload.Select(p => MakePayloadFile(p, p)).ToArray();
        return task;
    }

    [Test]
    public async Task Execute_aServiceExecutableMissingFromThePayload_failsWithINSTELLA0105()
    {
        var engine = new StubBuildEngine();
        var task = ServiceTask("""{"appName":"A","appId":"a","executableName":"A.exe","services":[{"name":"A.Worker","executable":"bin/A.Worker.exe"}]}""",
            engine, "A.exe", "bin/other.dll");

        await Assert.That(task.Execute()).IsFalse();
        var error = engine.Errors.Single(e => e.Code == "INSTELLA0105");
        await Assert.That(error.Message).Contains("A.Worker").And.Contains("bin/A.Worker.exe");
    }

    [Test]
    public async Task Execute_aServiceOnTheMainExecutable_failsWithINSTELLA0105_WhenThePayloadLacksIt()
    {
        var engine = new StubBuildEngine();
        var task = ServiceTask("""{"appName":"A","appId":"a","executableName":"A.exe","services":[{"name":"A.Svc"}]}""",
            engine, "lib/a.dll");

        await Assert.That(task.Execute()).IsFalse();
        await Assert.That(engine.Errors.Select(e => e.Code)).Contains("INSTELLA0105");
    }

    [Test]
    public async Task Execute_servicesWhoseExecutablesAreInThePayload_succeed()
    {
        var engine = new StubBuildEngine();
        var task = ServiceTask("""{"appName":"A","appId":"a","executableName":"A.exe","services":[{"name":"A.Svc"},{"name":"A.Worker","executable":"bin/A.Worker.exe"}]}""",
            engine, "A.exe", "bin/A.Worker.exe");

        await Assert.That(task.Execute()).IsTrue().Because(string.Join("; ", engine.Errors.Select(e => e.Message)));
    }

    [Test]
    public async Task Execute_aMainExeServiceWithAnExecutableNameWithoutExe_succeeds_WhenThePayloadHasTheExe()
    {
        var engine = new StubBuildEngine();
        var task = ServiceTask("""{"appName":"A","appId":"a","executableName":"A","services":[{"name":"A.Svc"}]}""",
            engine, "A.exe");

        await Assert.That(task.Execute()).IsTrue().Because(string.Join("; ", engine.Errors.Select(e => e.Code + ": " + e.Message)));
    }
}
