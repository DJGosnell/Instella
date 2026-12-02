using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Instella.Core.Wire;
using Instella.Server.Data;
using Instella.Server.Data.Entities;
using Instella.Server.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Instella.Server.Services;

/// <summary>The rate-limiter policy on download links (<c>/get/...</c>, config <c>Links:PermitsPerMinute</c>, default 60).</summary>
public static class LinkRateLimit
{
    public const string Policy = "links";
}

/// <summary>What an app installed from a download link can do about updates, by the package's access mode.</summary>
public enum LinkUpdateWarning
{
    /// <summary>An open package: the installed app updates as usual.</summary>
    None,

    /// <summary>
    /// <see cref="DownloadAccessMode.PackageKeyRequired"/>: the installer must be built with
    /// <c>WithDownloadToken</c>, or the installed app cannot check for updates.
    /// </summary>
    NeedsDownloadToken,

    /// <summary>
    /// <see cref="DownloadAccessMode.MasterKeyRequired"/>: an app installed from the link cannot update
    /// (update checks need an admin key, which is never compiled into an installer).
    /// </summary>
    CannotUpdate,
}

/// <summary>A package a link serves, for the admin link pane.</summary>
/// <param name="PackageDbId">Package row id.</param>
/// <param name="PackageId">Package id.</param>
/// <param name="DisplayName">Display name.</param>
/// <param name="Access">The package's download access mode (the link ignores it).</param>
/// <param name="UpdateWarning">What updating an app installed from the link needs.</param>
public sealed record DownloadLinkPackage(long PackageDbId, string PackageId, string DisplayName, DownloadAccessMode Access,
    LinkUpdateWarning UpdateWarning);

/// <summary>Settings of a new download link.</summary>
/// <param name="Name">Admin label (1-100 characters); not shown on the public page.</param>
/// <param name="Tags">Tags the link serves (a package matches with any of them).</param>
/// <param name="Channel">Channel served (default stable).</param>
/// <param name="DisplayMode">What the page lists.</param>
/// <param name="Alias">Optional alias (channel-name rule).</param>
/// <param name="Password">Optional password.</param>
/// <param name="ExpiresAt">Optional expiry (UTC).</param>
public sealed record DownloadLinkOptions(
    string Name,
    IReadOnlyCollection<string> Tags,
    string Channel = ChannelNames.Stable,
    DownloadLinkDisplayMode DisplayMode = DownloadLinkDisplayMode.LatestOnly,
    string? Alias = null,
    string? Password = null,
    DateTime? ExpiresAt = null);

/// <summary>What a link's public page shows.</summary>
/// <param name="Channel">The link's channel.</param>
/// <param name="DisplayMode">The link's display mode.</param>
/// <param name="Packages">The matched packages by display name.</param>
public sealed record DownloadLinkPage(string Channel, DownloadLinkDisplayMode DisplayMode, IReadOnlyList<DownloadLinkPagePackage> Packages);

/// <summary>One package on a link's page.</summary>
/// <param name="PackageId">Package id.</param>
/// <param name="DisplayName">Display name.</param>
/// <param name="Description">Description.</param>
/// <param name="Versions">Versions with installers, newest first (LatestOnly: only the newest per platform).</param>
public sealed record DownloadLinkPagePackage(string PackageId, string DisplayName, string Description, IReadOnlyList<DownloadPageVersion> Versions);

/// <summary>
/// Download links (<see cref="DownloadLink"/>): admin management (S2b's Links page) and the public
/// side (<c>/get/{key-or-alias}</c> and its installer route). A link serves the packages carrying any
/// of its tags on its channel, regardless of their download access mode. Unknown, revoked, expired
/// and retired keys all resolve to null, so every one of them gets the same 404.
/// </summary>
public sealed class DownloadLinkService(
    AppDbContext db,
    SecretProtector secrets,
    IDataProtectionProvider dataProtection,
    PackageService packages,
    ISecurityLogService securityLog)
{
    /// <summary>Length of a key: base64url of 32 random bytes.</summary>
    public const int KeyLength = 43;

    /// <summary>The password unlock cookie (path <c>/get/{key-or-alias}</c>, one per link address).</summary>
    public const string UnlockCookieName = "instella-link";

    /// <summary>Wrong passwords per link and address before the backoff starts.</summary>
    public const int FreePasswordFailures = 3;

    private static readonly PasswordHasher<DownloadLink> Hasher = new();
    private readonly IDataProtector _unlock = dataProtection.CreateProtector("Instella.DownloadLink.Unlock.v1");

    /// <summary>Test seam: the current time.</summary>
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    // ---- Keys -----------------------------------------------------------------------------------

    /// <summary>A new random key (43 characters of base64url).</summary>
    public static string NewKey() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Whether <paramref name="value"/> has a key's shape (not whether it exists).</summary>
    public static bool LooksLikeKey(string? value) =>
        value is { Length: KeyLength } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>The stored form of a key: lowercase-hex SHA-256.</summary>
    public static string HashKey(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>The link's key, decrypted (to show or copy the URL again).</summary>
    public string GetKey(DownloadLink link) => secrets.Unprotect(link.KeyProtected);

    /// <summary>The site-relative page URL for <paramref name="keyOrAlias"/>.</summary>
    public static string PageUrl(string keyOrAlias) => "/get/" + Uri.EscapeDataString(keyOrAlias);

    /// <summary>The site-relative installer URL under a link; <paramref name="version"/> may be <c>latest</c>.</summary>
    public static string InstallerUrl(string keyOrAlias, string packageId, string version, TargetOS os, Architecture arch, string kind) =>
        $"{PageUrl(keyOrAlias)}/installer/{Uri.EscapeDataString(packageId)}/{Uri.EscapeDataString(version)}/{PlatformMapping.ToWire(os)}/{PlatformMapping.ToWire(arch)}/{Uri.EscapeDataString(kind)}";

    // ---- Admin ----------------------------------------------------------------------------------

    /// <summary>
    /// Creates a link; returns it with its key. Logged as <see cref="SecurityEventType.DownloadLinkCreated"/>.
    /// </summary>
    /// <exception cref="ArgumentException">Invalid name, tag, channel, alias or empty password.</exception>
    /// <exception cref="InvalidOperationException">The alias is taken.</exception>
    public async Task<(DownloadLink Link, string Key)> CreateAsync(DownloadLinkOptions options, string? actor = null, CancellationToken ct = default)
    {
        var name = CheckName(options.Name);
        var tags = NormalizeTags(options.Tags);
        var channel = NormalizeChannel(options.Channel);
        var alias = options.Alias is null ? null : NormalizeAlias(options.Alias);
        if (alias is not null && await db.DownloadLinks.AnyAsync(l => l.Alias == alias, ct))
            throw new InvalidOperationException($"The alias '{alias}' is taken");

        var key = NewKey();
        var link = new DownloadLink
        {
            Name = name,
            KeyHash = HashKey(key),
            KeyProtected = secrets.Protect(key),
            Alias = alias,
            Channel = channel,
            DisplayMode = options.DisplayMode,
            ExpiresAt = options.ExpiresAt,
            CreatedAt = UtcNow(),
            Tags = tags.Select(t => new DownloadLinkTag { Name = t }).ToList(),
        };
        if (options.Password is not null)
            link.PasswordHash = HashPassword(link, options.Password);
        db.DownloadLinks.Add(link);
        AddEvent(SecurityEventType.DownloadLinkCreated, actor,
            $"{Describe(link)}: tags {string.Join(", ", tags)}, channel {channel}, {link.DisplayMode}"
            + (alias is null ? "" : $", alias '{alias}'") + (link.PasswordHash is null ? "" : ", password")
            + $", expires {(link.ExpiresAt is { } e ? e.ToString("u", CultureInfo.InvariantCulture) : "never")}");
        await db.SaveChangesAsync(ct);
        return (link, key);
    }

    /// <summary>Every link with its tags, newest first.</summary>
    public Task<List<DownloadLink>> ListAsync(CancellationToken ct = default) =>
        db.DownloadLinks.AsNoTracking().Include(l => l.Tags).OrderByDescending(l => l.CreatedAt).ThenByDescending(l => l.Id).ToListAsync(ct);

    /// <summary>One link with its tags, or null.</summary>
    public Task<DownloadLink?> GetAsync(long id, CancellationToken ct = default) =>
        db.DownloadLinks.AsNoTracking().Include(l => l.Tags).FirstOrDefaultAsync(l => l.Id == id, ct);

    /// <summary>
    /// Changes the label, tags, channel or display mode (null leaves a value as it is). False when
    /// there is no such link.
    /// </summary>
    /// <exception cref="ArgumentException">Invalid name, tag or channel.</exception>
    public async Task<bool> UpdateAsync(long id, string? name = null, IReadOnlyCollection<string>? tags = null, string? channel = null,
        DownloadLinkDisplayMode? displayMode = null, CancellationToken ct = default)
    {
        var newName = name is null ? null : CheckName(name);
        var newTags = tags is null ? null : NormalizeTags(tags);
        var newChannel = channel is null ? null : NormalizeChannel(channel);
        var link = await db.DownloadLinks.Include(l => l.Tags).FirstOrDefaultAsync(l => l.Id == id, ct);
        if (link is null) return false;
        if (newName is not null) link.Name = newName;
        if (newChannel is not null) link.Channel = newChannel;
        if (displayMode is { } mode) link.DisplayMode = mode;
        if (newTags is not null)
        {
            foreach (var tag in link.Tags.Where(t => !newTags.Contains(t.Name)).ToList())
                link.Tags.Remove(tag);
            foreach (var tag in newTags.Where(n => link.Tags.All(t => t.Name != n)))
                link.Tags.Add(new DownloadLinkTag { Name = tag });
        }
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Sets or clears (null) the expiry. False when there is no such link.</summary>
    public async Task<bool> SetExpiryAsync(long id, DateTime? expiresAt, CancellationToken ct = default) =>
        await db.DownloadLinks.Where(l => l.Id == id).ExecuteUpdateAsync(u => u.SetProperty(l => l.ExpiresAt, expiresAt), ct) > 0;

    /// <summary>
    /// Sets or clears (null) the password. False when there is no such link. Bumps
    /// <see cref="DownloadLink.PasswordGeneration"/>, which ends every unlock cookie already issued.
    /// </summary>
    /// <exception cref="ArgumentException">An empty or whitespace password.</exception>
    public async Task<bool> SetPasswordAsync(long id, string? password, CancellationToken ct = default)
    {
        var link = await db.DownloadLinks.FirstOrDefaultAsync(l => l.Id == id, ct);
        if (link is null) return false;
        link.PasswordHash = password is null ? null : HashPassword(link, password);
        link.PasswordGeneration++;
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>Revokes the link for good. Logged as <see cref="SecurityEventType.DownloadLinkRevoked"/>. False when there is no such link.</summary>
    public async Task<bool> RevokeAsync(long id, string? actor = null, CancellationToken ct = default)
    {
        var link = await db.DownloadLinks.FirstOrDefaultAsync(l => l.Id == id, ct);
        if (link is null) return false;
        if (link.IsRevoked) return true;
        link.IsRevoked = true;
        AddEvent(SecurityEventType.DownloadLinkRevoked, actor, Describe(link));
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// Replaces the key: the old one stops working at once (no grace period) and is kept only in
    /// <see cref="RetiredDownloadLinkKey"/> to log hits; <see cref="DownloadLink.KeyGeneration"/> goes up,
    /// which ends every unlock cookie. The alias is untouched. Returns the new key, or null when there is
    /// no such link. Logged as <see cref="SecurityEventType.DownloadLinkKeyRegenerated"/>.
    /// </summary>
    public async Task<string?> RegenerateKeyAsync(long id, string? actor = null, CancellationToken ct = default)
    {
        var link = await db.DownloadLinks.FirstOrDefaultAsync(l => l.Id == id, ct);
        if (link is null) return null;
        var key = NewKey();
        db.RetiredDownloadLinkKeys.Add(new RetiredDownloadLinkKey { LinkId = link.Id, KeyHash = link.KeyHash, RetiredAt = UtcNow() });
        link.KeyHash = HashKey(key);
        link.KeyProtected = secrets.Protect(key);
        link.KeyGeneration++;
        AddEvent(SecurityEventType.DownloadLinkKeyRegenerated, actor, $"{Describe(link)}: generation {link.KeyGeneration}");
        await db.SaveChangesAsync(ct);
        return key;
    }

    /// <summary>
    /// Sets, renames or removes (null) the alias; the old alias is not kept or forwarded. False when
    /// there is no such link. Logged as <see cref="SecurityEventType.DownloadLinkAliasChanged"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The alias breaks the channel-name rule.</exception>
    /// <exception cref="InvalidOperationException">Another link has the alias.</exception>
    public async Task<bool> SetAliasAsync(long id, string? alias, string? actor = null, CancellationToken ct = default)
    {
        var normalized = alias is null ? null : NormalizeAlias(alias);
        var link = await db.DownloadLinks.FirstOrDefaultAsync(l => l.Id == id, ct);
        if (link is null) return false;
        if (link.Alias == normalized) return true;
        if (normalized is not null && await db.DownloadLinks.AnyAsync(l => l.Alias == normalized && l.Id != id, ct))
            throw new InvalidOperationException($"The alias '{normalized}' is taken");
        var old = link.Alias;
        link.Alias = normalized;
        AddEvent(SecurityEventType.DownloadLinkAliasChanged, actor,
            $"{Describe(link)}: alias {(old is null ? "(none)" : $"'{old}'")} -> {(normalized is null ? "(none)" : $"'{normalized}'")}");
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>
    /// The packages the link serves (any of its tags), by display name, each with what updating an
    /// app installed from the link needs.
    /// </summary>
    public async Task<List<DownloadLinkPackage>> GetMatchedPackagesAsync(long linkId, CancellationToken ct = default)
    {
        var tags = await db.DownloadLinkTags.Where(t => t.LinkId == linkId).Select(t => t.Name).ToListAsync(ct);
        var matched = await MatchedPackages(tags).AsNoTracking()
            .Select(p => new { p.Id, p.PackageId, p.DisplayName, p.DownloadAccessMode })
            .ToListAsync(ct);
        return matched
            .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.PackageId, StringComparer.Ordinal)
            .Select(p => new DownloadLinkPackage(p.Id, p.PackageId, p.DisplayName, p.DownloadAccessMode, UpdateWarningFor(p.DownloadAccessMode)))
            .ToList();
    }

    /// <summary>What updating an app installed from a link needs, by the package's access mode.</summary>
    public static LinkUpdateWarning UpdateWarningFor(DownloadAccessMode access) => access switch
    {
        DownloadAccessMode.PackageKeyRequired => LinkUpdateWarning.NeedsDownloadToken,
        DownloadAccessMode.MasterKeyRequired => LinkUpdateWarning.CannotUpdate,
        _ => LinkUpdateWarning.None,
    };

    /// <summary>Whether the link works now: not revoked and not expired.</summary>
    public bool IsActive(DownloadLink link) => !link.IsRevoked && (link.ExpiresAt is null || link.ExpiresAt > UtcNow());

    // ---- Public side ----------------------------------------------------------------------------

    /// <summary>
    /// The active link for a key or alias (with its tags), or null: unknown, revoked, expired and
    /// retired all look the same. A retired key's hit is logged as
    /// <see cref="SecurityEventType.DownloadLinkRetiredKeyUsed"/> (throttled like other events).
    /// </summary>
    public async Task<DownloadLink?> ResolveAsync(string keyOrAlias, string ipAddress, CancellationToken ct = default)
    {
        DownloadLink? link = null;
        if (LooksLikeKey(keyOrAlias))
        {
            var hash = HashKey(keyOrAlias);
            link = await db.DownloadLinks.AsNoTracking().Include(l => l.Tags).FirstOrDefaultAsync(l => l.KeyHash == hash, ct);
            if (link is null)
            {
                var retired = await db.RetiredDownloadLinkKeys.AsNoTracking()
                    .Where(r => r.KeyHash == hash)
                    .Select(r => new { r.LinkId, r.Link.Name, r.RetiredAt })
                    .FirstOrDefaultAsync(ct);
                if (retired is not null)
                    await securityLog.LogEventAsync(SecurityEventType.DownloadLinkRetiredKeyUsed, ipAddress,
                        details: $"link #{retired.LinkId} '{retired.Name}', key retired {retired.RetiredAt.ToString("u", CultureInfo.InvariantCulture)}",
                        ct: ct);
            }
        }
        else if (ChannelNames.TryNormalize(keyOrAlias, out var alias))
        {
            link = await db.DownloadLinks.AsNoTracking().Include(l => l.Tags).FirstOrDefaultAsync(l => l.Alias == alias, ct);
        }
        return link is not null && IsActive(link) ? link : null;
    }

    /// <summary>Whether the link has a password.</summary>
    public static bool HasPassword(DownloadLink link) => link.PasswordHash is not null;

    /// <summary>Whether <paramref name="password"/> is the link's password (false when it has none).</summary>
    public static bool VerifyPassword(DownloadLink link, string? password) =>
        link.PasswordHash is not null && !string.IsNullOrEmpty(password)
        && Hasher.VerifyHashedPassword(link, link.PasswordHash, password) != PasswordVerificationResult.Failed;

    /// <summary>The backoff key for wrong passwords (<see cref="IRateLimitService"/>).</summary>
    public static string PasswordBackoffKey(DownloadLink link, string ipAddress) => $"link:{link.Id}@{ipAddress}";

    /// <summary>The unlock cookie value: Data-Protection-protected link id, key generation and password generation.</summary>
    public string CreateUnlockValue(DownloadLink link) => _unlock.Protect(UnlockPayload(link));

    private static string UnlockPayload(DownloadLink link) =>
        string.Create(CultureInfo.InvariantCulture, $"{link.Id}:{link.KeyGeneration}:{link.PasswordGeneration}");

    /// <summary>
    /// Whether the request may use the link: always without a password; with one, only with an
    /// unlock cookie for this link, its current key generation and its current password generation.
    /// </summary>
    public bool IsUnlocked(DownloadLink link, string? cookieValue)
    {
        if (!HasPassword(link)) return true;
        if (string.IsNullOrEmpty(cookieValue)) return false;
        try
        {
            return _unlock.Unprotect(cookieValue) == UnlockPayload(link);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>The unlock cookie's options: session cookie, Secure, HttpOnly, SameSite=Lax, path <c>/get/{keyOrAlias}</c>.</summary>
    public static Microsoft.AspNetCore.Http.CookieOptions UnlockCookieOptions(string keyOrAlias) => new()
    {
        Path = PageUrl(keyOrAlias),
        Secure = true,
        HttpOnly = true,
        SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
        IsEssential = true,
    };

    /// <summary>
    /// The page: every matched package on the link's channel. Installer URLs go through
    /// <paramref name="keyOrAlias"/> (the address the visitor used); the newest per platform uses
    /// <c>latest</c>. FullHistory adds older non-deprecated versions by version.
    /// </summary>
    public async Task<DownloadLinkPage> GetPageAsync(DownloadLink link, string keyOrAlias, CancellationToken ct = default)
    {
        var tags = link.Tags.Select(t => t.Name).ToList();
        var matched = await MatchedPackages(tags).AsNoTracking().ToListAsync(ct);
        var result = new List<DownloadLinkPagePackage>();
        foreach (var package in matched.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.PackageId, StringComparer.Ordinal))
        {
            var versions = await db.PackageVersions.AsNoTracking()
                .Include(v => v.Builds).ThenInclude(b => b.Installers)
                .Where(v => v.PackageId == package.Id && !v.IsDeprecated && v.Channel == link.Channel)
                .OrderByDescending(v => v.VersionKey)
                .ToListAsync(ct);
            var ceiling = await packages.PinCeilingAsync(package.Id, link.Channel, ct);

            // "latest" per platform: the highest version at or below the pin with a published build for it.
            var newestPerPlatform = new HashSet<(TargetOS, Architecture)>();
            var listed = new List<DownloadPageVersion>();
            foreach (var version in versions)
            {
                var installers = new List<DownloadPageInstaller>();
                foreach (var build in version.Builds.Where(b => b.State == BuildState.Published).OrderBy(b => b.OS).ThenBy(b => b.Architecture))
                {
                    var isNewest = (ceiling is null || string.CompareOrdinal(version.VersionKey, ceiling) <= 0)
                                   && newestPerPlatform.Add((build.OS, build.Architecture));
                    if (!isNewest && link.DisplayMode == DownloadLinkDisplayMode.LatestOnly) continue;
                    foreach (var installer in build.Installers.OrderBy(i => i.Kind, StringComparer.Ordinal))
                    {
                        var url = InstallerUrl(keyOrAlias, package.PackageId, isNewest ? ApiRoutes.LatestVersion : version.VersionString,
                            build.OS, build.Architecture, installer.Kind);
                        installers.Add(new DownloadPageInstaller(PlatformMapping.ToWire(build.OS), PlatformMapping.ToWire(build.Architecture),
                            installer.Kind, installer.FileName, installer.Size, url));
                    }
                }
                if (installers.Count > 0)
                    listed.Add(new DownloadPageVersion(version.VersionString, version.ReleasedAt, version.Changelog, installers));
            }
            result.Add(new DownloadLinkPagePackage(package.PackageId, package.DisplayName, package.Description, listed));
        }
        return new DownloadLinkPage(link.Channel, link.DisplayMode, result);
    }

    /// <summary>
    /// The installer a link serves, or null: the package must carry one of the link's tags (its
    /// access mode is ignored); <c>latest</c> is check-update's latest on the link's channel (pin
    /// respected); a specific version must be on the link's channel, not deprecated, and the link
    /// must be <see cref="DownloadLinkDisplayMode.FullHistory"/>.
    /// </summary>
    public async Task<BuildInstaller?> GetInstallerAsync(DownloadLink link, string packageId, string version,
        TargetOS os, Architecture arch, string kind, CancellationToken ct = default)
    {
        var tags = link.Tags.Select(t => t.Name).ToList();
        if (!await MatchedPackages(tags).AnyAsync(p => p.PackageId == packageId, ct)) return null;
        var latest = version == ApiRoutes.LatestVersion;
        if (!latest && link.DisplayMode != DownloadLinkDisplayMode.FullHistory) return null;
        var installer = await packages.GetInstallerAsync(packageId, version, os, arch, kind, link.Channel, ct);
        if (installer is null) return null;
        if (!latest && (installer.Build.Version.Channel != link.Channel || installer.Build.Version.IsDeprecated)) return null;
        return installer;
    }

    // ---- Helpers --------------------------------------------------------------------------------

    private IQueryable<Package> MatchedPackages(List<string> tags) =>
        db.Packages.Where(p => p.Tags.Any(t => tags.Contains(t.Name)));

    private static string CheckName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        name = name.Trim();
        if (name.Length > 100) throw new ArgumentException("A link name has at most 100 characters", nameof(name));
        return name;
    }

    private static List<string> NormalizeTags(IEnumerable<string> tags) =>
        tags.Select(PackageTagService.Normalize).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    private static string NormalizeChannel(string channel) =>
        ChannelNames.TryNormalize(channel, out var name) ? name : throw new ArgumentException(ChannelNames.Rule, nameof(channel));

    private static string NormalizeAlias(string alias) =>
        ChannelNames.TryNormalize(alias, out var name)
            ? name
            : throw new ArgumentException("an alias is 1-32 characters: lowercase letters, digits and '-', starting and ending with a letter or digit", nameof(alias));

    private static string HashPassword(DownloadLink link, string password)
    {
        if (string.IsNullOrWhiteSpace(password)) throw new ArgumentException("The password is empty", nameof(password));
        return Hasher.HashPassword(link, password);
    }

    private static string Describe(DownloadLink link) => link.Id == 0 ? $"'{link.Name}'" : $"link #{link.Id} '{link.Name}'";

    private void AddEvent(SecurityEventType type, string? actor, string details) =>
        db.SecurityEvents.Add(new SecurityEvent
        {
            EventType = type,
            IpAddress = "admin UI",
            Username = actor,
            Details = details.Length > 1000 ? details[..1000] : details,
            Timestamp = UtcNow(),
        });
}
