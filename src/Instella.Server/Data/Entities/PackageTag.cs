namespace Instella.Server.Data.Entities;

/// <summary>
/// A tag on a package (<c>windows-tools</c>, <c>partner-a</c>, ...). Download links select packages by
/// tag: a link serves every package that has any of its tags. Names follow the channel-name rule
/// (<see cref="Instella.Core.Wire.ChannelNames"/>): lowercase letters, digits and '-', 1-32 characters.
/// Deleted with the package.
/// </summary>
public class PackageTag
{
    public long Id { get; set; }

    public long PackageId { get; set; }

    public Package Package { get; set; } = null!;

    /// <summary>The normalised tag name (unique per package).</summary>
    public required string Name { get; set; }
}
