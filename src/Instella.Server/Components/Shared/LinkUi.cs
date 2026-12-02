using Instella.Core.Wire;
using Instella.Server.Data.Entities;
using Instella.Server.Services;

namespace Instella.Server.Components.Shared;

/// <summary>Text and parsing shared by the package pane's tag editor and the Links page.</summary>
internal static class LinkUi
{
    /// <summary>
    /// Splits a tag list typed by an admin (commas, semicolons or spaces) and checks every name, so
    /// the error names the tag that breaks the rule.
    /// </summary>
    /// <exception cref="ArgumentException">A tag breaks <see cref="PackageTagService.Rule"/>; the message names it.</exception>
    public static List<string> ParseTags(string? text)
    {
        var names = (text ?? "").Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var tags = new List<string>();
        foreach (var name in names)
        {
            if (!ChannelNames.TryNormalize(name, out var tag))
                throw new ArgumentException($"'{name}': {PackageTagService.Rule}");
            if (!tags.Contains(tag)) tags.Add(tag);
        }
        return tags;
    }

    /// <summary>An exception's message without the "(Parameter 'x')" suffix of an <see cref="ArgumentException"/>.</summary>
    public static string ErrorText(Exception ex) =>
        ex is ArgumentException { ParamName: { } param } arg
            ? arg.Message.Replace($" (Parameter '{param}')", "", StringComparison.Ordinal)
            : ex.Message;

    /// <summary>What updating an app installed from a link needs, for the link pane.</summary>
    public static string UpdateWarningText(LinkUpdateWarning warning) => warning switch
    {
        LinkUpdateWarning.NeedsDownloadToken =>
            "Package key required: an app installed from this link can update only if its installer was built with .WithDownloadToken(...).",
        LinkUpdateWarning.CannotUpdate =>
            "Master key required: an app installed from this link cannot update (update checks need an admin key).",
        _ => "Open: updates as usual.",
    };

    /// <summary>The link's state: Revoked, Expired or Active.</summary>
    public static string Status(DownloadLink link, DateTime utcNow) =>
        link.IsRevoked ? "Revoked" : link.ExpiresAt is { } at && at <= utcNow ? "Expired" : "Active";

    /// <summary>The absolute URL of a link page, from the site's base URI and a key or alias.</summary>
    public static string AbsoluteUrl(string baseUri, string keyOrAlias) =>
        baseUri.TrimEnd('/') + DownloadLinkService.PageUrl(keyOrAlias);
}
