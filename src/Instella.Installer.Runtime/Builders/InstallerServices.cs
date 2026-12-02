using System.Net.Http;
using Instella.Core.FileSystem;
using Instella.Core.Platform;

namespace Instella.Installer.Runtime.Builders;

/// <summary>
/// Everything the installer touches outside its own process: platform integration, the
/// file system, and HTTP. <c>RunAsync</c> builds the real set; the test harness passes fakes
/// so a full run never reaches the host.
/// </summary>
/// <param name="Platform">Shortcuts, registry, PATH, processes, …</param>
/// <param name="FileSystem">Every file read and write.</param>
/// <param name="HttpHandler">Handler for server downloads; null uses a default client.</param>
/// <param name="Elevation">UAC detection and relaunch; null uses the host's.</param>
/// <param name="Payload">Opens the payload archive instead of the one appended to this exe (tests).</param>
/// <param name="Messages">Errors and questions shown outside a wizard window. Null: message boxes for the
/// real services, stderr only for injected ones (a test run must never open a window).</param>
/// <param name="HostFactory">Creates wizard and update windows; null uses Win32 windows.</param>
/// <param name="ProcessFinder">Finds programs using the app's files; null uses Restart Manager.</param>
/// <param name="AppLauncher">Starts the app after an install or update; null starts a real process.</param>
/// <param name="ScopePrompt">Asks "for me or for everyone"; null shows the scope window.</param>
/// <param name="StubDirectory">The folder the running stub is in; null uses the process's own folder.</param>
/// <param name="ManagerUi">The Modify / Repair / Uninstall window; null shows the Win32 one.</param>
/// <param name="KnownFolders">Where install migrations find the known folders; null uses the host's.</param>
/// <param name="ProcessCloser">Closes programs for install migrations; null asks them through the platform.</param>
/// <param name="Programs">Starts the app's upgrade program and the programs install migrations run; null starts real processes.</param>
/// <param name="Log">Where the run logs; null uses the configured log files (the harness records into its sink).</param>
/// <param name="ServiceManager">Creates, starts, stops and deletes Windows services; null uses the host's SCM.</param>
/// <param name="FolderAcl">Tells whether non-administrators can write the install folder of a service install; null reads the real DACL.</param>
/// <param name="LogonRights">Grants and revokes "Log on as a service" for custom service accounts; null uses the host's LSA.</param>
/// <param name="Credentials">Checks a service account's user name and password; null tries a real logon.</param>
internal sealed record InstallerServices(
    IPlatformServices Platform,
    IFileSystem FileSystem,
    HttpMessageHandler? HttpHandler = null,
    Core.Elevation.IElevationService? Elevation = null,
    System.Func<System.IO.Stream?>? Payload = null,
    Runners.IUserMessages? Messages = null,
    Runners.InteractiveHostFactory? HostFactory = null,
    Core.Processes.ILockingProcessFinder? ProcessFinder = null,
    Core.Processes.IAppLauncher? AppLauncher = null,
    Runners.ScopePrompt? ScopePrompt = null,
    System.Func<string?>? StubDirectory = null,
    Runners.ManagerUiLauncher? ManagerUi = null,
    Migrations.KnownFolderResolver? KnownFolders = null,
    Core.Processes.IProcessCloser? ProcessCloser = null,
    Migrations.IProgramRunner? Programs = null,
    Instella.Core.Logging.IInstellaLogger? Log = null,
    IServiceManager? ServiceManager = null,
    Core.Security.IInstallFolderAcl? FolderAcl = null,
    IServiceLogonRights? LogonRights = null,
    ICredentialChecker? Credentials = null)
{
    /// <summary>
    /// How long uninstall waits for a deleted service to leave the service manager; null is 30 s.
    /// The harness sets zero: a fake service lingers only while a test holds it open.
    /// </summary>
    public System.TimeSpan? ServiceDeletionWait { get; init; }

    /// <summary>
    /// Fetches external files (<c>instella-external.json</c>); null uses plain HTTP without the update
    /// server's token. The harness answers from memory, so a test run never reaches the network.
    /// </summary>
    public Installation.ExternalFiles.IExternalFileDownloader? ExternalDownloads { get; init; }

    /// <summary>How long an external-file download may receive nothing before it fails; null is 2 minutes.</summary>
    public System.TimeSpan? ExternalDownloadStallTimeout { get; init; }

    /// <summary>Gives <paramref name="context"/> the external-file download seam of these services.</summary>
    internal void ApplyExternalDownloads(Installation.InstallContext context)
    {
        context.ExternalDownloader = ExternalDownloads;
        if (ExternalDownloadStallTimeout is { } stall) context.ExternalStallTimeout = stall;
    }

    /// <summary><see cref="StubDirectory"/>, or the folder of the running process.</summary>
    public string? StubDirectoryOrDefault() => (StubDirectory ?? Runners.InstallPaths.StubDirectory)();

    /// <summary><see cref="Elevation"/>, or the host's real service.</summary>
    public Core.Elevation.IElevationService ElevationOrDefault =>
        Elevation ?? (System.OperatingSystem.IsWindows()
            ? new Core.Elevation.WindowsElevationService()
            : new Core.Elevation.NoElevationService());

    /// <summary><see cref="ServiceManager"/>, or the host's (unsupported off Windows).</summary>
    public IServiceManager ServiceManagerOrDefault => ServiceManager ?? ServiceManagerFactory.Create();

    /// <summary><see cref="LogonRights"/>, or the host's (unsupported off Windows).</summary>
    public IServiceLogonRights LogonRightsOrDefault => LogonRights ?? ServiceLogonRightsFactory.Create();

    /// <summary><see cref="Credentials"/>, or the host's (unsupported off Windows).</summary>
    public ICredentialChecker CredentialsOrDefault => Credentials ?? CredentialCheckerFactory.Create();

    /// <summary><see cref="FolderAcl"/>, or the host's DACL check.</summary>
    public Core.Security.IInstallFolderAcl FolderAclOrDefault => FolderAcl ?? Core.Security.InstallFolderAcl.Host;

    /// <summary>
    /// A client for the update server (<see cref="Instella.Core.Wire.ServerHttp.Create"/>): over
    /// <see cref="HttpHandler"/> when set, sending <paramref name="downloadToken"/> to that server only.
    /// </summary>
    public HttpClient CreateServerClient(string serverUrl, string? downloadToken, string userAgent) =>
        Instella.Core.Wire.ServerHttp.Create(new System.Uri(serverUrl, System.UriKind.Absolute), downloadToken, userAgent,
            System.TimeSpan.FromMinutes(30), HttpHandler);
}
