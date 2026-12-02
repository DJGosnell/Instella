namespace Instella.Server.Data.Entities;

/// <summary>What a download link's page lists.</summary>
public enum DownloadLinkDisplayMode
{
    /// <summary>Only the newest installer per platform (the same "latest" as check-update, pin respected).</summary>
    LatestOnly = 0,

    /// <summary>The newest installers plus every older non-deprecated version on the link's channel.</summary>
    FullHistory = 1,
}

/// <summary>
/// A shareable download page, <c>/get/{key-or-alias}</c>. The link is the credential: it serves the
/// packages that carry any of its <see cref="Tags"/> whatever their <see cref="Package.DownloadAccessMode"/>.
/// The key is 32 random bytes in base64url (43 characters); only its SHA-256 (<see cref="KeyHash"/>)
/// is used for lookup, and a <see cref="Services.SecretProtector"/> copy (<see cref="KeyProtected"/>)
/// lets the admin copy the URL again.
/// </summary>
public class DownloadLink
{
    public long Id { get; set; }

    /// <summary>What the admin called it; not shown on the public page.</summary>
    public required string Name { get; set; }

    /// <summary>Lowercase-hex SHA-256 of the key (unique).</summary>
    public required string KeyHash { get; set; }

    /// <summary>The key, protected with <see cref="Services.SecretProtector"/>.</summary>
    public required string KeyProtected { get; set; }

    /// <summary>
    /// Bumped by every key regeneration; password unlock cookies carry it, so a regeneration
    /// invalidates them.
    /// </summary>
    public int KeyGeneration { get; set; } = 1;

    /// <summary>
    /// Optional second address, <c>/get/{alias}</c> (unique, channel-name rule, so at most 32 characters
    /// and never the length of a key). A rename or removal does not keep the old alias.
    /// </summary>
    public string? Alias { get; set; }

    /// <summary>The channel the link serves (default <c>stable</c>).</summary>
    public string Channel { get; set; } = Instella.Core.Wire.ChannelNames.Stable;

    /// <summary>What the page lists.</summary>
    public DownloadLinkDisplayMode DisplayMode { get; set; } = DownloadLinkDisplayMode.LatestOnly;

    /// <summary>
    /// Bumped by every password change or removal; unlock cookies carry it, so changing the password
    /// ends cookies already issued.
    /// </summary>
    public int PasswordGeneration { get; set; } = 1;

    /// <summary>Optional password (<c>PasswordHasher</c>); null when the link has none.</summary>
    public string? PasswordHash { get; set; }

    /// <summary>After this time the link is dead; null means never.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>A revoked link is dead for good.</summary>
    public bool IsRevoked { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>The tags the link serves (a package matches when it has any of them).</summary>
    public ICollection<DownloadLinkTag> Tags { get; set; } = [];
}

/// <summary>One tag of a <see cref="DownloadLink"/> (normalised like <see cref="PackageTag.Name"/>).</summary>
public class DownloadLinkTag
{
    public long Id { get; set; }

    public long LinkId { get; set; }

    public DownloadLink Link { get; set; } = null!;

    /// <summary>The normalised tag name (unique per link).</summary>
    public required string Name { get; set; }
}
