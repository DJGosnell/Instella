namespace Instella.Server.Data.Entities;

/// <summary>
/// A key a regeneration replaced. Kept only so a hit on it is logged
/// (<see cref="SecurityEventType.DownloadLinkRetiredKeyUsed"/>); it never grants access, and the
/// visitor gets the same 404 as for an unknown key. Deleted with the link.
/// </summary>
public class RetiredDownloadLinkKey
{
    public long Id { get; set; }

    public long LinkId { get; set; }

    public DownloadLink Link { get; set; } = null!;

    /// <summary>Lowercase-hex SHA-256 of the retired key.</summary>
    public required string KeyHash { get; set; }

    public DateTime RetiredAt { get; set; } = DateTime.UtcNow;
}
