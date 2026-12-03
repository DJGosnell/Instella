using System.Threading;
using System.Threading.Tasks;
using Instella.Core.Installation;
using Instella.Core.Logging;
using Instella.Core.Manifest;
using Instella.Core.Platform;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.Installation;
using TUnit.Assertions.Enums;

namespace Instella.Installer.Testing.Tests;

public class InstellaTestHarnessTests
{
    [Test]
    public async Task Build_with_defaults_yields_populated_context()
    {
        var harness = InstellaTestHarness.Create().Build();

        await Assert.That(harness.Context.AppName).IsEqualTo("FakeApp");
        await Assert.That(harness.Context.AppId).IsEqualTo("com.instella.tests.fake");
        await Assert.That(harness.Context.AppVersion).IsEqualTo(new Version(1, 0, 0));
        await Assert.That(harness.Context.Mode).IsEqualTo(InstellaMode());
        await Assert.That(harness.Context.Scope).IsEqualTo(InstallationScope.PerUser);
        await Assert.That(harness.Context.FileSystem).IsSameReferenceAs(harness.FileSystem);
        await Assert.That(harness.Context.Platform).IsSameReferenceAs(harness.PlatformServices);
        await Assert.That(harness.Context.Log).IsSameReferenceAs(harness.Logger);
    }

    [Test]
    public async Task Builder_chain_sets_all_fields()
    {
        var sink = new RecordingSink();
        var harness = InstellaTestHarness.Create()
            .WithAppId("com.example")
            .WithAppName("Example")
            .WithVersion(new Version(2, 3, 4))
            .WithMode(InstallerMode.Update)
            .WithInstallPath("/opt/example")
            .WithCliArgs("--silent", "--path", "/opt/example")
            .WithScope(InstallationScope.SystemWide)
            .WithElevation(ElevationMode.SystemWide)
            .WithServerUrl("https://u.example.test")
            .WithLogSink(sink)
            .Build();

        await Assert.That(harness.Context.AppId).IsEqualTo("com.example");
        await Assert.That(harness.Context.AppName).IsEqualTo("Example");
        await Assert.That(harness.Context.AppVersion).IsEqualTo(new Version(2, 3, 4));
        await Assert.That(harness.Context.Mode).IsEqualTo(InstallerMode.Update);
        await Assert.That(harness.Context.InstallPath).IsEqualTo("/opt/example");
        await Assert.That(harness.Context.Scope).IsEqualTo(InstallationScope.SystemWide);
        await Assert.That(harness.Context.Options.Elevation).IsEqualTo(ElevationMode.SystemWide);
        await Assert.That(harness.Context.Manifest.ServerUrl).IsEqualTo("https://u.example.test");
        await Assert.That(harness.LogSink).IsSameReferenceAs(sink);
    }

    [Test]
    public async Task RunStepAsync_executes_a_single_step_and_returns_result()
    {
        var harness = InstellaTestHarness.Create().Build();

        var result = await harness.RunStepAsync(new PassingStep());

        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.Steps.Count).IsEqualTo(1);
        await Assert.That(result.Steps[0].Name).IsEqualTo("passing");
        await Assert.That(result.Steps[0].Outcome).IsEqualTo(StepOutcome.Succeeded);
    }

    [Test]
    public async Task RunStepAsync_captures_step_log_output()
    {
        var harness = InstellaTestHarness.Create().Build();
        await harness.RunStepAsync(new LoggingStep());

        var messages = harness.LogSink.Entries.Select(e => e.Message).ToArray();
        await Assert.That(messages.Any(m => m.Contains("[step:logging] inside step"))).IsTrue().Because($"expected a scoped 'inside step' message. actual: {string.Join(" | ", messages)}");
    }

    [Test]
    public async Task RunStepAsync_step_reads_seeded_page_state()
    {
        var harness = InstellaTestHarness.Create()
            .WithPageState("welcome", s => s.Set("agree", true))
            .WithPageState("options", s => s.Set("name", "test"))
            .Build();
        var step = new PageReadingStep();

        var result = await harness.RunStepAsync(step);

        await Assert.That(result.Success).IsTrue().Because(result.Error ?? "");
        await Assert.That(step.Agree).IsTrue();
        await Assert.That(step.EnteredName).IsEqualTo("test");
        await Assert.That(harness.Context.Pages["welcome"]).IsSameReferenceAs(harness.PageStates["welcome"]);
    }

    [Test]
    public async Task RunStepAsync_failing_step_returns_failed_result_with_error()
    {
        var harness = InstellaTestHarness.Create().Build();

        var result = await harness.RunStepAsync(new FailingStep("boom"));

        await Assert.That(result.Success).IsFalse();
        await Assert.That(result.Error).IsEqualTo("boom");
    }

    [Test]
    public async Task RunStepAsync_routes_registry_writes_through_fake_registry()
    {
        var harness = InstellaTestHarness.Create().Build();

        await harness.RunStepAsync(new RegistryStep(
            RegistryHive.CurrentUser, "Software\\Harness", "Enabled",
            InstellaRegistryValueKind.DWord, 1));

        await Assert.That(harness.Registry.Get(RegistryHive.CurrentUser, "Software\\Harness", "Enabled")).IsEqualTo(1);
        await Assert.That(harness.Registry.Snapshot().Count).IsEqualTo(1);
    }

    [Test]
    public async Task RunInstallAsync_executes_all_supplied_steps()
    {
        var harness = InstellaTestHarness.Create().Build();

        var result = await harness.RunInstallAsync(new IInstallStepExecution[]
        {
            new PassingStep("a"),
            new PassingStep("b"),
            new PassingStep("c"),
        });

        await Assert.That(result.Success).IsTrue();
        await Assert.That(result.Steps.Count).IsEqualTo(3);
        await Assert.That(result.Steps.Select(s => s.Name).ToArray()).IsEquivalentTo(new[] { "a", "b", "c" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task RunFullAsync_without_installer_throws()
    {
        var harness = InstellaTestHarness.Create().Build();
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => harness.RunFullAsync());
    }

    [Test]
    public async Task RunFullAsync_invokes_installer_with_cli_args()
    {
        var installer = new CapturingInstaller();
        var harness = InstellaTestHarness.Create()
            .WithCliArgs("--silent", "--path", "C:\\install")
            .WithInstaller(installer)
            .Build();

        var exit = await harness.RunFullAsync();

        await Assert.That(exit).IsEqualTo(42);
        await Assert.That(installer.CapturedArgs).IsEquivalentTo(new[] { "--silent", "--path", "C:\\install" }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task WithPageState_exposes_seeded_values_through_PageStates()
    {
        var harness = InstellaTestHarness.Create()
            .WithPageState("welcome", state =>
            {
                state.Set("agree", true);
                state.Set("userName", "Alice");
            })
            .Build();

        await Assert.That(harness.PageStates.ContainsKey("welcome")).IsTrue();
        await Assert.That(harness.PageStates["welcome"].Bool("agree")).IsTrue();
        await Assert.That(harness.PageStates["welcome"].Text("userName")).IsEqualTo("Alice");
    }

    [Test]
    public async Task DisposeAsync_releases_payload_archive()
    {
        var harness = InstellaTestHarness.Create().Build();
        var stream = new MemoryStream(new byte[] { 1, 2, 3 });
        harness.Context.PayloadArchive = stream;

        await harness.DisposeAsync();

        await Assert.That(harness.Context.PayloadArchive).IsNull();
        Assert.ThrowsExactly<ObjectDisposedException>(() => _ = stream.Length);
    }

    private static InstallerMode InstellaMode() => InstallerMode.FirstInstall;

    private sealed class PassingStep : IInstallStepExecution
    {
        public PassingStep(string name = "passing") => Name = name;
        public string Name { get; }
        public InstallStage Stage => InstallStage.Register;
        public Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken)
            => Task.FromResult(StepResult.Ok);
    }

    private sealed class LoggingStep : IInstallStepExecution
    {
        public string Name => "logging";
        public InstallStage Stage => InstallStage.Register;
        public Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken)
        {
            context.Log.Info("inside step");
            return Task.FromResult(StepResult.Ok);
        }
    }

    private sealed class PageReadingStep : IInstallStepExecution
    {
        public string Name => "page-reading";
        public InstallStage Stage => InstallStage.Register;
        public bool Agree { get; private set; }
        public string? EnteredName { get; private set; }
        public Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken)
        {
            Agree = context.Pages["welcome"].Bool("agree");
            EnteredName = context.Pages["options"].Text("name");
            return Task.FromResult(StepResult.Ok);
        }
    }

    private sealed class FailingStep : IInstallStepExecution
    {
        private readonly string _reason;
        public FailingStep(string reason) => _reason = reason;
        public string Name => "failing";
        public InstallStage Stage => InstallStage.Register;
        public Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken)
            => Task.FromResult(StepResult.Fail(_reason));
    }

    private sealed class RegistryStep : IInstallStepExecution
    {
        private readonly RegistryHive _hive;
        private readonly string _key;
        private readonly string _valueName;
        private readonly InstellaRegistryValueKind _kind;
        private readonly object _value;

        public RegistryStep(RegistryHive hive, string key, string valueName, InstellaRegistryValueKind kind, object value)
        {
            _hive = hive;
            _key = key;
            _valueName = valueName;
            _kind = kind;
            _value = value;
        }

        public string Name => "registry";
        public InstallStage Stage => InstallStage.Register;

        public async Task<StepResult> ExecuteAsync(InstallContext context, IStepProgress progress, CancellationToken cancellationToken)
        {
            var ok = await context.Platform.WriteRegistryValueAsync(
                _hive, _key, _valueName, _kind, _value,
                perUser: context.Scope == InstallationScope.PerUser, cancellationToken);
            return ok.Success ? StepResult.Ok : StepResult.Fail($"registry write failed: {ok.Error}");
        }
    }

    private sealed class CapturingInstaller : IInstellaInstaller
    {
        public string[]? CapturedArgs { get; private set; }

        public Task<int> RunAsync(string[] args, CancellationToken ct = default)
        {
            CapturedArgs = args;
            return Task.FromResult(42);
        }
    }
}
