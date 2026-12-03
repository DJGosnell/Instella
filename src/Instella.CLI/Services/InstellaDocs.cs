using System.Reflection;

namespace Instella.CLI.Services;

/// <summary>
/// Where the Instella documentation lives: <c>InstellaDocsUrl</c> from Directory.Build.props,
/// compiled in as assembly metadata so a repository move changes one property.
/// </summary>
internal static class InstellaDocs
{
    /// <summary>The documentation site's URL, without a trailing slash.</summary>
    public static string Url { get; } =
        typeof(InstellaDocs).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "InstellaDocsUrl")?.Value?.TrimEnd('/') ?? "docs";

    /// <summary>
    /// The URL of one page, named by its source file in docs/, for example <c>publishing.md</c> or
    /// <c>windows-services.md#updating-a-service</c>. The site serves <c>x.md</c> as <c>x.html</c>.
    /// </summary>
    public static string Page(string page) => $"{Url}/{SitePage(page)}";

    /// <summary>
    /// Maps a docs/ file name to its site page: <c>x.md</c> to <c>x.html</c>, keeping any
    /// <c>#anchor</c>. Other names are returned unchanged.
    /// </summary>
    internal static string SitePage(string page)
    {
        var hash = page.IndexOf('#', StringComparison.Ordinal);
        var path = hash < 0 ? page : page[..hash];
        var anchor = hash < 0 ? "" : page[hash..];
        return path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
            ? $"{path[..^3]}.html{anchor}"
            : page;
    }
}
