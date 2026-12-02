using System.Text.Json;
using System.Text.Json.Serialization;
using Instella.Core.FileSystem;
using Instella.Core.Platform;
using Instella.Core.Logging;
using Instella.Core.Trust;

namespace Instella.Core.Installation;

/// <summary>
/// Manifest written to installation directory tracking what was installed.
/// Used by uninstaller, updater, and update detection.
/// </summary>
public sealed record InstalledManifest
{
    /// <summary>
    /// Manifest schema version: <c>4</c>. Readers accept 4 through their own current version and
    /// upgrade older ones in memory; anything lower than 4 is refused.
    /// </summary>
    public int ManifestVersion { get; init; } = InstallManifestWriter.CurrentVersion;

    /// <summary>Application display name.</summary>
    public required string AppName { get; init; }

    /// <summary>Application unique identifier.</summary>
    public required string AppId { get; init; }

    /// <summary>Installed version.</summary>
    public required Version Version { get; init; }

    /// <summary>Installation directory path.</summary>
    public required string InstallDirectory { get; init; }

    /// <summary>Main executable name.</summary>
    public required string ExecutableName { get; init; }

    /// <summary>When the application was installed.</summary>
    public required DateTime InstalledAt { get; init; }

    /// <summary>Whether a desktop shortcut was created.</summary>
    public bool HasDesktopShortcut { get; init; }

    /// <summary>Whether a start menu shortcut was created.</summary>
    public bool HasStartMenuShortcut { get; init; }

    /// <summary>Whether the app was added to PATH.</summary>
    public bool AddedToPath { get; init; }

    /// <summary>Whether auto-start was configured.</summary>
    public bool HasAutoStart { get; init; }

    /// <summary>Whether an OS "Installed Apps" / Add-Remove Programs entry was registered.</summary>
    public bool HasUninstallEntry { get; init; }

    /// <summary>Whether the install was scoped to the current user (true) or machine-wide (false). Controls HKCU vs HKLM for registry-based cleanup.</summary>
    public bool InstalledPerUser { get; init; }

    /// <summary>List of registered file extensions.</summary>
    public IReadOnlyList<string>? FileAssociations { get; init; }

    /// <summary>Target platform.</summary>
    public TargetPlatform Platform { get; init; }

    /// <summary>
    /// Architecture the build was installed as. Update requests use this, not the OS
    /// architecture, so an x64 build running under emulation on ARM64 stays x64.
    /// </summary>
    public Architecture? Architecture { get; init; }

    /// <summary>Server URL for updates.</summary>
    public string? ServerUrl { get; init; }

    /// <summary>Release channel the installation follows.</summary>
    public string? Channel { get; init; }

    /// <summary>
    /// Publisher keys this installation trusts. Updates are verified against these, never
    /// against anything passed on a command line; a verified release may rotate them.
    /// </summary>
    public IReadOnlyList<PublisherKey>? TrustedKeys { get; init; }

    /// <summary>The installer was built with <c>AllowUnsignedUpdates()</c>.</summary>
    public bool AllowUnsignedUpdates { get; init; }

    /// <summary>
    /// The installer was built with <c>AllowInsecureServer()</c>: <see cref="ServerUrl"/> may be
    /// plain http to a non-loopback host. The SDK and updater re-check the URL against
    /// <see cref="Wire.ServerUrlPolicy"/> with this flag before every request.
    /// </summary>
    public bool AllowInsecureServer { get; init; }

    /// <summary>
    /// The download token the installer was built with (<c>downloadToken</c>; optional). The
    /// updater and the SDK send it to <see cref="ServerUrl"/>; updates never change it.
    /// </summary>
    public string? DownloadToken { get; init; }

    /// <summary>All installed files with their hashes.</summary>
    public required IReadOnlyList<InstalledFile> Files { get; init; }

    /// <summary>
    /// Windows registry entries written by the install. The uninstaller
    /// reverses each via <see cref="IPlatformServices.DeleteRegistryValueAsync"/>.
    /// Empty on non-Windows or when the installer declared no registry
    /// writes.
    /// </summary>
    public IReadOnlyList<ManifestRegistryEntry>? Registry { get; init; }

    /// <summary>
    /// Mutations custom steps recorded with <c>ctx.Track*</c> (files, directories, registry
    /// values and keys, PATH entries). Uninstall reverses them in reverse order.
    /// </summary>
    public IReadOnlyList<ManifestTrackedItem>? TrackedItems { get; init; }

    /// <summary>User-declared CLI flags. Informational only; the installer binary itself is authoritative.</summary>
    public IReadOnlyList<ManifestCliFlag>? DeclaredCliFlags { get; init; }

    /// <summary>Logging configuration captured at install time.</summary>
    public ManifestLoggingConfig? Logging { get; init; }

    /// <summary>
    /// Ids of the run-once install migrations that have succeeded for this installation, sorted
    /// ordinally. A migration listed here never runs again for it; upgrades and repairs keep the list.
    /// </summary>
    public IReadOnlyList<string>? CompletedMigrations { get; init; }

    /// <summary>
    /// Things Instella did not create but removes on uninstall: Run values a migration adopted, or
    /// that the app manages itself (<c>WithAppManagedAutoStart</c>). Upgrades and repairs keep the list.
    /// </summary>
    public IReadOnlyList<ManifestAdoptedItem>? AdoptedItems { get; init; }

    /// <summary>
    /// Windows services the installation registered or found already registered, with
    /// <see cref="ManifestService.CreatedByInstella"/> telling them apart; null when it has none.
    /// </summary>
    public IReadOnlyList<ManifestService>? Services { get; init; }

    /// <summary>
    /// The service accounts Instella granted "Log on as a service" (<c>SeServiceLogonRight</c>),
    /// so uninstall revokes only those; null or empty when it granted none. An account that already
    /// had the right is never listed.
    /// </summary>
    public IReadOnlyList<string>? GrantedLogonRights { get; init; }

    /// <summary>
    /// Files the installation downloaded and placed outside its folder, from the app's
    /// <c>instella-external.json</c>; null or empty when it has none. Additive: the manifest version stays 4.
    /// </summary>
    public IReadOnlyList<ManifestExternalFile>? ExternalFiles { get; init; }

    /// <summary>
    /// Properties this version does not know, kept so a read–modify–write (the updater's
    /// manifest refresh) never drops a field a newer installer wrote: a stub is never replaced,
    /// so it meets manifests from later 1.x installers (docs/compatibility.md).
    /// </summary>
    /// <remarks>A setter, not <c>init</c>: the source generator binds init-only members through
    /// its constructor delegate, which extension data cannot use. <c>with</c> still copies it.</remarks>
    [JsonExtensionData, JsonInclude]
    internal Dictionary<string, JsonElement>? UnknownFields { get; set; }
}

/// <summary>
/// Registry write descriptor persisted inside <c>.instella-manifest.json</c>. With
/// <paramref name="IsKey"/> it records a key the install created (uninstall deletes it,
/// after its values, only when it is empty); otherwise a value the install wrote.
/// </summary>
public sealed record ManifestRegistryEntry(
    RegistryHive Hive,
    string KeyPath,
    string ValueName,
    InstellaRegistryValueKind Kind,
    bool PerUser,
    bool IsKey = false);

/// <summary>
/// Something uninstall removes although Instella did not create it. A <c>run-value</c> is deleted
/// only while it points into the installation being removed.
/// </summary>
/// <param name="Kind"><see cref="RunValue"/>; readers skip kinds they do not know.</param>
/// <param name="Name">The Run value's name.</param>
/// <param name="PerUser">True for the current user's Run key (HKCU), false for the machine's (HKLM).</param>
/// <param name="Source">The id of the migration that adopted it, or <see cref="AppManaged"/>.</param>
public sealed record ManifestAdoptedItem(string Kind, string Name, bool PerUser, string Source)
{
    /// <summary>The kind of a Windows Run value (<c>Software\Microsoft\Windows\CurrentVersion\Run</c>).</summary>
    public const string RunValue = "run-value";

    /// <summary>The source of a value declared with <c>WithAppManagedAutoStart</c>.</summary>
    public const string AppManaged = "app-managed";
}

/// <summary>A Windows service an installation registered, persisted inside <c>.instella-manifest.json</c>.</summary>
/// <param name="Name">The service (key) name.</param>
/// <param name="ExecutablePath">The service executable, relative to the install directory.</param>
/// <param name="AccountName">The account it runs as; null for LocalSystem.</param>
/// <param name="StartType"><see cref="Automatic"/>, <see cref="AutomaticDelayed"/>, <see cref="Manual"/> or
/// <see cref="Disabled"/>; readers skip values they do not know.</param>
/// <param name="CreatedByInstella">True when the install created the service (uninstall deletes it);
/// false when it already existed.</param>
public sealed record ManifestService(string Name, string ExecutablePath, string? AccountName, string StartType, bool CreatedByInstella)
{
    /// <summary>Starts at boot.</summary>
    public const string Automatic = "automatic";

    /// <summary>Starts shortly after boot.</summary>
    public const string AutomaticDelayed = "automatic-delayed";

    /// <summary>Starts on demand.</summary>
    public const string Manual = "manual";

    /// <summary>Never starts.</summary>
    public const string Disabled = "disabled";
}

/// <summary>
/// A file an installation placed outside its folder (an external file of <c>instella-external.json</c>),
/// persisted inside <c>.instella-manifest.json</c>. Its identity across versions is
/// <paramref name="Folder"/> and <paramref name="Path"/>, compared without case.
/// </summary>
/// <param name="Name">The display name.</param>
/// <param name="Folder"><see cref="LocalAppData"/>, <see cref="RoamingAppData"/> or <see cref="ProgramData"/>.</param>
/// <param name="Path">The file under the folder, with forward slashes.</param>
/// <param name="Sha256">The file's SHA-256, 64 lower-case hex characters.</param>
/// <param name="Size">The file's size in bytes.</param>
/// <param name="Shared">Other apps may use the file: it is never deleted when a later version drops it.</param>
public sealed record ManifestExternalFile(string Name, string Folder, string Path, string Sha256, long Size, bool Shared)
{
    /// <summary>The current user's local application data folder.</summary>
    public const string LocalAppData = "LocalAppData";

    /// <summary>The current user's roaming application data folder.</summary>
    public const string RoamingAppData = "RoamingAppData";

    /// <summary>The machine's application data folder (ProgramData).</summary>
    public const string ProgramData = "ProgramData";
}

/// <summary>A mutation a custom step tracked, replayed in reverse by uninstall.</summary>
/// <param name="Kind">file, directory, registry-value, registry-key or path-entry.</param>
/// <param name="Path">The file, directory or PATH entry, or the registry key path.</param>
/// <param name="Recursive">For a directory: delete its contents too.</param>
/// <param name="Hive">For a registry item: the hive.</param>
/// <param name="ValueName">For a registry value: its name.</param>
public sealed record ManifestTrackedItem(
    string Kind,
    string Path,
    bool Recursive = false,
    RegistryHive Hive = RegistryHive.AutoFromScope,
    string? ValueName = null);

/// <summary>Declared-CLI-flag descriptor persisted inside <c>.instella-manifest.json</c>.</summary>
public sealed record ManifestCliFlag(string Name, string TypeName, string? MapsTo);

/// <summary>Logging snapshot persisted inside <c>.instella-manifest.json</c>.</summary>
public sealed record ManifestLoggingConfig(
    InstellaLogLevel DefaultLevel,
    string? FileSinkPath,
    int RetainCount);

/// <summary>
/// Information about an installed file.
/// </summary>
public sealed record InstalledFile(string RelativePath, string Sha256, long Size);

/// <summary>
/// Reads and writes installation manifests.
/// </summary>
internal sealed class InstallManifestWriter
{
    private const string ManifestFileName = ".instella-manifest.json";
    private readonly IFileSystem _fs;

    public InstallManifestWriter(IFileSystem fs)
    {
        _fs = fs;
    }

    /// <summary>
    /// Writes the installed manifest to the installation directory.
    /// </summary>
    public async Task WriteAsync(string installPath, InstalledManifest manifest, CancellationToken ct)
    {
        var path = Path.Combine(installPath, ManifestFileName);
        var json = JsonSerializer.Serialize(manifest, InstalledManifestJsonContext.Default.InstalledManifest);
        await _fs.WriteAllBytesAsync(path, System.Text.Encoding.UTF8.GetBytes(json), ct);
    }

    /// <summary>Current installed-manifest schema version.</summary>
    public const int CurrentVersion = 4;

    /// <summary>
    /// Reads the installed manifest from the installation directory.
    /// Returns null if the manifest is missing, unreadable, or its
    /// <see cref="InstalledManifest.ManifestVersion"/> is not
    /// <see cref="CurrentVersion"/>. The uninstall runner treats a null
    /// return as <c>UninstallManifestMissing</c>; a manifest below version 4 is not adopted.
    /// </summary>
    public async Task<InstalledManifest?> ReadAsync(string installPath, CancellationToken ct)
    {
        var path = Path.Combine(installPath, ManifestFileName);
        if (!_fs.Exists(path))
            return null;

        var result = await _fs.ReadAllBytesAsync(path, ct);
        if (!result.Success || result.Value == null)
            return null;

        var json = System.Text.Encoding.UTF8.GetString(result.Value);
        try
        {
            var manifest = JsonSerializer.Deserialize(json, InstalledManifestJsonContext.Default.InstalledManifest);
            if (manifest is null) return null;
            if (manifest.ManifestVersion != CurrentVersion) return null;
            return manifest;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Checks if an installation manifest exists at the given path.
    /// </summary>
    public bool Exists(string installPath)
    {
        var path = Path.Combine(installPath, ManifestFileName);
        return _fs.Exists(path);
    }
}

/// <summary>
/// JSON serialization context for installed manifest.
/// </summary>
[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(InstalledManifest))]
[JsonSerializable(typeof(InstalledFile))]
[JsonSerializable(typeof(ManifestRegistryEntry))]
[JsonSerializable(typeof(ManifestTrackedItem))]
[JsonSerializable(typeof(ManifestAdoptedItem))]
[JsonSerializable(typeof(ManifestService))]
[JsonSerializable(typeof(ManifestExternalFile))]
[JsonSerializable(typeof(ManifestCliFlag))]
[JsonSerializable(typeof(ManifestLoggingConfig))]
[JsonSerializable(typeof(PublisherKey))]
internal partial class InstalledManifestJsonContext : JsonSerializerContext;
