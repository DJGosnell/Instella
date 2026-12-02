using System;
using System.Collections.Generic;
using System.Linq;
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.UI.Widgets;

namespace Instella.Installer.Runtime.Runners;

/// <summary>One check box on the uninstall page.</summary>
/// <param name="Id">The check box's widget id; <see cref="UninstallPageAnswer.IsChecked"/> reads it.</param>
/// <param name="Label">The check box text.</param>
/// <param name="Checked">Whether it starts checked.</param>
internal sealed record UninstallChoice(string Id, string Label, bool Checked);

/// <summary>What the user answered on the uninstall page.</summary>
/// <param name="Confirmed">Uninstall was chosen; false means cancelled (exit 1, nothing changed).</param>
/// <param name="CheckedIds">The <see cref="UninstallChoice.Id"/>s checked when Uninstall was chosen; empty when cancelled.</param>
internal sealed record UninstallPageAnswer(bool Confirmed, IReadOnlySet<string> CheckedIds)
{
    /// <summary>Cancelled: nothing is checked.</summary>
    public static readonly UninstallPageAnswer Cancelled = new(false, new HashSet<string>(StringComparer.Ordinal));

    /// <summary>Whether the choice <paramref name="id"/> was checked when Uninstall was chosen.</summary>
    public bool IsChecked(string id) => Confirmed && CheckedIds.Contains(id);
}

/// <summary>
/// The interactive uninstall confirmation when the app offers choices: one wizard page (the
/// single-page host the install wizard uses) with the question, one check box per
/// <see cref="UninstallChoice"/>, and Uninstall / Cancel. Without choices the uninstall keeps the
/// plain Yes/No message box. Shown only by the process that runs the uninstall (the elevated child
/// for a machine-wide installation), so each choice is asked once.
/// </summary>
/// <remarks>
/// Extension point: <see cref="Choices"/> builds the rows. A new kind of choice adds its rows there,
/// with its own ids, and reads its answer from <see cref="UninstallPageAnswer.IsChecked"/>; the page,
/// the host and the cancel handling stay as they are.
/// </remarks>
internal static class UninstallPage
{
    /// <summary>The page id.</summary>
    public const string Id = "instella-uninstall";

    /// <summary>The check box id of the <c>WithUninstallDataChoice</c> row.</summary>
    public const string RemoveAppDataId = "remove-app-data";

    /// <summary>
    /// The rows for this uninstall, in display order: the app-data choice when the app offers it
    /// (pre-checked by <c>--remove-app-data</c>), then one row per external file the installation
    /// recorded (<see cref="UninstallExternalFile.Label"/>; checked unless the file is shared, or as
    /// <c>--keep-external-files</c> / <c>--remove-external-files</c> say). Empty means the page is not shown.
    /// </summary>
    public static IReadOnlyList<UninstallChoice> Choices(FrozenConfig config, DispatchResult dispatch,
        IReadOnlyList<UninstallExternalFile>? externalFiles = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        var rows = new List<UninstallChoice>();
        if (config.UninstallDataChoiceLabel is { } label)
            rows.Add(new UninstallChoice(RemoveAppDataId, label, dispatch.RemoveAppData));
        foreach (var file in externalFiles ?? [])
            rows.Add(new UninstallChoice(file.ChoiceId, file.Label, file.RemoveByDefault(dispatch)));
        return rows;
    }

    /// <summary>The page for <paramref name="appName"/> with <paramref name="choices"/>.</summary>
    public static PageSpec Build(string appName, IReadOnlyList<UninstallChoice> choices)
    {
        ArgumentException.ThrowIfNullOrEmpty(appName);
        ArgumentNullException.ThrowIfNull(choices);
        return InteractivePages.BuildPage(Id, p =>
        {
            p.Heading($"Uninstall {appName}");
            p.Paragraph($"Are you sure you want to uninstall {appName}?");
            foreach (var choice in choices)
                p.CheckBox(choice.Id, choice.Label, defaultValue: choice.Checked);
        }) with { ContinueLabel = "&Uninstall" };
    }

    /// <summary>Shows the page in a window from <paramref name="hostFactory"/> and returns the answer.</summary>
    public static UninstallPageAnswer Show(InteractiveHostFactory hostFactory, string appName, IReadOnlyList<UninstallChoice> choices)
    {
        ArgumentNullException.ThrowIfNull(hostFactory);
        var page = Build(appName, choices);
        var state = new PageState();
        PreviewModeRunner.SeedWidgetDefaults(page, state);
        using (var host = hostFactory($"Uninstall {appName}", [page], [state]))
        {
            if (host.Run() != InteractiveHostOutcome.Completed) return UninstallPageAnswer.Cancelled;
        }
        var checkedIds = choices.Where(c => state.Bool(c.Id)).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return new UninstallPageAnswer(true, checkedIds);
    }
}
