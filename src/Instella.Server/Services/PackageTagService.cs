using Instella.Core.Wire;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace Instella.Server.Services;

/// <summary>
/// Package tags (<see cref="PackageTag"/>): the labels download links select packages by. Names
/// are normalised with <see cref="ChannelNames.TryNormalize"/> (trimmed, lowercase, letters, digits
/// and '-', 1-32 characters). Not security-logged: a tag alone grants nothing until a link names it.
/// </summary>
public sealed class PackageTagService(AppDbContext db)
{
    /// <summary>The rule, as an error message.</summary>
    public const string Rule = "a tag is 1-32 characters: lowercase letters, digits and '-', starting and ending with a letter or digit";

    /// <summary>The normalised tag name.</summary>
    /// <exception cref="ArgumentException">The name breaks <see cref="Rule"/>.</exception>
    public static string Normalize(string name) =>
        ChannelNames.TryNormalize(name, out var tag) ? tag : throw new ArgumentException(Rule, nameof(name));

    /// <summary>The package's tags, by name.</summary>
    public async Task<List<string>> GetTagsAsync(long packageDbId, CancellationToken ct = default)
    {
        var tags = await db.PackageTags.AsNoTracking().Where(t => t.PackageId == packageDbId).Select(t => t.Name).ToListAsync(ct);
        return tags.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>Every tag name in use on any package, by name (for the link editor).</summary>
    public async Task<List<string>> GetAllTagNamesAsync(CancellationToken ct = default)
    {
        var tags = await db.PackageTags.AsNoTracking().Select(t => t.Name).Distinct().ToListAsync(ct);
        return tags.Order(StringComparer.Ordinal).ToList();
    }

    /// <summary>Adds a tag; returns the normalised name. Adding a tag the package already has changes nothing.</summary>
    /// <exception cref="ArgumentException">The name breaks <see cref="Rule"/>.</exception>
    /// <exception cref="InvalidOperationException">No such package.</exception>
    public async Task<string> AddTagAsync(long packageDbId, string name, CancellationToken ct = default)
    {
        var tag = Normalize(name);
        if (!await db.Packages.AnyAsync(p => p.Id == packageDbId, ct))
            throw new InvalidOperationException("Package not found");
        if (!await db.PackageTags.AnyAsync(t => t.PackageId == packageDbId && t.Name == tag, ct))
        {
            db.PackageTags.Add(new PackageTag { PackageId = packageDbId, Name = tag });
            await db.SaveChangesAsync(ct);
        }
        return tag;
    }

    /// <summary>Removes a tag (any spelling that normalises to it). False when the package does not have it.</summary>
    public async Task<bool> RemoveTagAsync(long packageDbId, string name, CancellationToken ct = default)
    {
        if (!ChannelNames.TryNormalize(name, out var tag)) return false;
        return await db.PackageTags.Where(t => t.PackageId == packageDbId && t.Name == tag).ExecuteDeleteAsync(ct) > 0;
    }

    /// <summary>Replaces the package's tags with <paramref name="names"/> (normalised, duplicates merged); returns the new set.</summary>
    /// <exception cref="ArgumentException">A name breaks <see cref="Rule"/>; nothing is changed.</exception>
    /// <exception cref="InvalidOperationException">No such package.</exception>
    public async Task<List<string>> SetTagsAsync(long packageDbId, IEnumerable<string> names, CancellationToken ct = default)
    {
        var wanted = names.Select(Normalize).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        if (!await db.Packages.AnyAsync(p => p.Id == packageDbId, ct))
            throw new InvalidOperationException("Package not found");
        var existing = await db.PackageTags.Where(t => t.PackageId == packageDbId).ToListAsync(ct);
        db.PackageTags.RemoveRange(existing.Where(t => !wanted.Contains(t.Name)));
        foreach (var name in wanted.Where(n => existing.All(t => t.Name != n)))
            db.PackageTags.Add(new PackageTag { PackageId = packageDbId, Name = name });
        await db.SaveChangesAsync(ct);
        return wanted;
    }
}
