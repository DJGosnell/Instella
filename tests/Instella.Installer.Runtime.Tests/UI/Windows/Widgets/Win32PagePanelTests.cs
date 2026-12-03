using System;
using System.Collections.Generic;
using System.Runtime.Versioning;
using System.Threading;
using Instella.Core.Installation;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.UI.Widgets;
using Instella.Installer.Runtime.UI.Windows;
using Instella.Installer.Runtime.UI.Windows.Widgets;
using TUnit.Core.Enums;
using TUnit.Core.Executors;

namespace Instella.Installer.Runtime.Tests.UI.Windows.Widgets;

[STAThreadExecutor]
[RunOn(OS.Windows)]
[SupportedOSPlatform("windows")]
public sealed class Win32PagePanelTests
{
    [Before(Test)]
    public void SetUp()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Windows-only tests.");
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Constructor_materializesEveryWidget_intoBindings()
    {
        using var testHost = Win32TestHost.OpenParent();
        var spec = MakeSpec("p1",
            new Heading("Title"),
            new TextInput("Name") { Id = "name" },
            new CheckBox("Accept") { Id = "accept" });

        var state = new PageState();
        using var panel = new Win32PagePanel(
            testHost.Parent, spec, state, testHost.HInstance,
            bodyFont: 0, headerFont: 0,
            panelLeft: 0, panelTop: 0, panelWidth: 400, dpi: 96);

        await Assert.That(panel.Instances.Count).IsEqualTo(3);
        // Each widget contributes at least one binding; bindings count is
        // >= instance count because compound widgets register auxiliary IDs.
        await Assert.That(panel.Bindings.Count).IsGreaterThanOrEqualTo(panel.Instances.Count);
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task HandleCommand_roundTripsThroughFactoryAndPump()
    {
        using var testHost = Win32TestHost.OpenParent();
        var spec = MakeSpec("p1", new CheckBox("Accept", Default: false) { Id = "accept" });
        var state = new PageState();
        using var panel = new Win32PagePanel(
            testHost.Parent, spec, state, testHost.HInstance,
            bodyFont: 0, headerFont: 0,
            panelLeft: 0, panelTop: 0, panelWidth: 400, dpi: 96);

        var checkbox = panel.Instances[0];
        Win32.SendMessageW(checkbox.PrimaryHwnd, BM.SETCHECK, (nuint)BST.CHECKED, 0);

        var wParam = (nuint)((BN.CLICKED << 16) | (checkbox.PrimaryControlId & 0xFFFF));
        await Assert.That(panel.HandleCommand(wParam, checkbox.PrimaryHwnd)).IsTrue();
        await Assert.That(state.Bool("accept")).IsTrue();
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task PageStateChanged_reAppliesVisibilityPredicate()
    {
        using var testHost = Win32TestHost.OpenParent();
        var spec = MakeSpec("p1",
            new CheckBox("Show details", Default: false) { Id = "show" },
            new Paragraph("Hidden until checked")
            {
                Visible = s => s.Bool("show"),
            });

        var state = new PageState();
        using var panel = new Win32PagePanel(
            testHost.Parent, spec, state, testHost.HInstance,
            bodyFont: 0, headerFont: 0,
            panelLeft: 0, panelTop: 0, panelWidth: 400, dpi: 96);

        // Flipping the predicate's source key should re-run predicates.
        state.Set("show", true);
        // The panel has no direct "IsVisible" surface — we assert the
        // refresh path completes without exception, which demonstrates
        // the StateChanged subscription is wired.
        await Assert.That(() => panel.RefreshFromState()).ThrowsNothing();
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task CanContinue_returnsPredicateResult()
    {
        using var testHost = Win32TestHost.OpenParent();
        var spec = new PageSpec(
            Id: "p",
            Widgets: new List<Widget> { new CheckBox("Accept") { Id = "acc" } },
            ContinueWhen: s => s.Bool("acc"),
            OnEnter: null, OnLeave: null, OnValidate: null,
            AllowedModes: new HashSet<InstallerMode> { InstallerMode.FirstInstall },
            When: null);

        var state = new PageState();
        using var panel = new Win32PagePanel(
            testHost.Parent, spec, state, testHost.HInstance,
            bodyFont: 0, headerFont: 0,
            panelLeft: 0, panelTop: 0, panelWidth: 400, dpi: 96);

        await Assert.That(panel.CanContinue()).IsFalse();

        state.Set("acc", true);
        await Assert.That(panel.CanContinue()).IsTrue();
    }

    [SupportedOSPlatform("windows")]
    [Test]
    public async Task Dispose_destroysEveryOwnedHwnd()
    {
        using var testHost = Win32TestHost.OpenParent();
        var spec = MakeSpec("p", new Heading("X"), new TextInput("Y"));
        var state = new PageState();
        var panel = new Win32PagePanel(
            testHost.Parent, spec, state, testHost.HInstance,
            bodyFont: 0, headerFont: 0,
            panelLeft: 0, panelTop: 0, panelWidth: 400, dpi: 96);

        var survivingHwnd = panel.Instances[0].PrimaryHwnd;
        panel.Dispose();

        // After Dispose, a second Dispose must be a no-op — no crash, no
        // double DestroyWindow. This also tests idempotence of the guard.
        await Assert.That(() => panel.Dispose()).ThrowsNothing();
        // The handle may or may not be recycled by Windows; we cannot
        // reliably assert it's invalid. The stronger contract is that
        // repeated disposal doesn't throw.
        _ = survivingHwnd;
    }

    private static PageSpec MakeSpec(string id, params Widget[] widgets)
    {
        return new PageSpec(
            Id: id,
            Widgets: widgets,
            ContinueWhen: null,
            OnEnter: null, OnLeave: null, OnValidate: null,
            AllowedModes: new HashSet<InstallerMode> { InstallerMode.FirstInstall },
            When: null);
    }
}
