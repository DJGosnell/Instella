# Getting started

Instella is an installer and update system for .NET applications. You describe the installer in
C#, in a small `*.Installer` project next to your app, and `dotnet publish` produces one
self-contained executable that carries your app. The same executable, installed next to your app as
`instella.exe`, later updates, repairs and uninstalls it.

This page covers the supported platforms, the whole lifecycle from a first publisher key to an
installed app that updates itself, and the packages you reference.

## Support

| Platform | Status |
|---|---|
| Windows 10 / 11, x64, arm64, x86 | **Supported**: interactive wizard, silent installs, per-user and machine-wide (UAC) installs |
| Linux | Experimental: silent installs only |
| macOS | Experimental: silent installs only |

On Linux and macOS the runtime prints an "experimental" banner, a non-silent run exits 40 with a
hint to use `--silent`, and publishing for a non-Windows RID warns `INSTELLA0001` (add it to
`<NoWarn>` to acknowledge). Experimental platforms are not covered by the compatibility
guarantees; the [roadmap](../roadmap.md) lists what is planned for them. Any RID can be
published from any build host.

Instella needs the .NET 10 SDK. A NativeAOT installer (recommended: one small native exe) also
needs the MSVC build tools on Windows, see [below](#aot-prerequisite-windows).

## Quick start

This walks through the whole lifecycle: create an installer, sign a release, run a server,
publish, and update. It assumes an app project `QuickNotes/QuickNotes.csproj`.

**1. Install the CLI and create a publisher key.** Keep the private key out of the repository
(a password manager or your CI secret store), and make a second, offline backup key now:

```bash
dotnet tool install --global instella-cli
instella keys generate --out ~/keys/quicknotes.key.pem --password-env QN_KEY_PASSWORD
instella keys generate --out ~/keys/quicknotes-backup.key.pem --password-env QN_KEY_PASSWORD
```

Each command prints the public key. Both go into the installer; see
[signing-and-keys.md](../signing-and-keys.md). Every command is described in [The Instella CLI](cli.md).

**2. Create the installer project** next to the app:

```bash
instella init --name QuickNotes --server https://updates.example.com --publisher-key <public key>
```

`QuickNotes.Installer/Program.cs` is where the installer is described
([The Installer Builder](builder.md) covers every option):

```csharp
using Instella.Core.Manifest;                 // ElevationMode
using Instella.Installer.Runtime.Builders;
using Instella.Installer.Runtime.UI.Widgets;  // ImageSource

return await InstellaInstaller.Create()
    .WithApp("QuickNotes", "com.example.quicknotes", new Version(1, 0, 0))
    .WithServer("https://updates.example.com")
    .WithPublisherKey("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE...")   // primary key
    .WithPublisherKey("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE...")   // offline backup key
    .WithPublisher("Example Corp")
    .WithIcon(ImageSource.FromFile("../QuickNotes/Assets/icon.ico"))
    .WithShortcuts(s => s.Desktop().StartMenu())
    .WithElevation(ElevationMode.UserChoice)
    .AddPage("license", p => p
        .Heading("Licence")
        .ScrollableText("...")
        .CheckBox("agree", "I accept the licence")
        .ContinueWhen(s => s.Bool("agree")))
    .AddCliFlag<bool>("accept-license")
    .MapCliFlag("accept-license", "license.agree")   // silent installs pass --accept-license
    .Build()
    .RunAsync(args);
```

The app is attached as the payload by a project reference in `QuickNotes.Installer.csproj`
(`instella init` writes it):

```xml
<ProjectReference Include="..\QuickNotes\QuickNotes.csproj">
  <InstellaPayload>true</InstellaPayload>
  <ReferenceOutputAssembly>false</ReferenceOutputAssembly>
  <Private>false</Private>
</ProjectReference>
```

**3. Let the app update itself.** Reference `Instella.Sdk` from the app
([In-App Updates](sdk.md)):

```csharp
using Instella.Sdk;

// At startup.
if (InstellaClient.GetInstallationHealth() == InstallationHealth.InterruptedUpdate)
{
    await InstellaClient.StartRecoveryAsync();   // puts the previous version back
    return;
}
if (InstellaClient.PostUpdate is { } update)     // the first start after an update, once per user
    MigrateUserData(update.FromVersion);

// From a "Check for updates" command.
var result = await InstellaClient.CheckForUpdateAsync();
if (result.UpdateAvailable)
    await InstellaClient.LaunchUpdaterAndExitAsync(result.Update!);
```

**4. Build the installer.**

```bash
cd QuickNotes.Installer
dotnet publish -r win-x64 -c Release
# -> bin/Release/net10.0/win-x64/publish/QuickNotes.Installer.exe
```

Set `InstellaSignCommand` to Authenticode-sign the installer and the stub it installs
([distribution-and-signing.md](../distribution-and-signing.md)). `dotnet run` gives a quick
JIT build of the installer without payload work, for iterating on pages and steps.

**5. Run the server.** Build the image (`scripts/build.ps1`) and start it with the repository's
`deploy/docker-compose.yml`, behind a reverse proxy that terminates TLS:

```bash
docker compose up -d
cat config/setup-token        # enter it at https://updates.example.com/setup
```

In the admin UI, create the package `com.example.quicknotes`, create an API key for it, and
register both publisher public keys on the package. See
[server-deployment.md](../server-deployment.md) for TLS, `KnownProxies`, backups and upgrades.

**6. Publish a release.** Upload the app's publish output, signed with the publisher key:

```bash
dotnet publish QuickNotes -c Release -r win-x64 -o out/1.0.0
export INSTELLA_API_KEY=...  INSTELLA_SIGNING_KEY_PASSWORD=...
instella upload --server https://updates.example.com --package com.example.quicknotes \
    --version 1.0.0 --path out/1.0.0 --os windows --arch x64 \
    --signing-key ~/keys/quicknotes.key.pem
```

Ship `QuickNotes.Installer.exe` to users. For an update, bump the app version, publish, and
upload 1.1.0 the same way. The server builds a binary patch in the background; installed copies
find the update on their next check, verify it, and apply it.

A complete, buildable example is in [`samples/`](https://github.com/DJGosnell/Instella/tree/master/samples).

## Packages

| Package | Reference it from | Purpose |
|---|---|---|
| `Instella.Installer.Runtime` | your **installer** | Fluent builder, wizard UI, install/update/uninstall pipeline |
| `Instella.Installer.Build` | your **installer** | MSBuild targets that append the payload during `dotnet publish` |
| `Instella.Sdk` | your **application** | `InstellaClient`: update checks, launching the updater, post-update detection |
| `Instella.Installer.Testing` | your **tests** | In-memory file system and registry, fake platform services |
| `Instella.Core` | (transitive) | Shared types: manifests, platform abstractions, exit codes |
| `instella-cli` | `dotnet tool` | `instella init \| keys \| upload \| publish \| list \| delete \| ci` |

`Instella.Server` is not a NuGet package; it ships as a container image.

## AOT prerequisite (Windows)

Publishing an installer with `PublishAot` needs the **MSVC toolchain**, which the .NET SDK does
not install. Without it `dotnet publish -r win-x64 -c Release` fails with
`MSB3073 ... link.exe ... exited with code 123`.

Install "Desktop development with C++" (or the standalone C++ Build Tools) from the Visual
Studio Installer. If `vswhere.exe` is not on `PATH`, add it; it usually lives in
`C:\Program Files (x86)\Microsoft Visual Studio\Installer\`.

> Switching `PublishAot` on or off **without wiping `bin/` and `obj/` first** silently reuses
> the previous publish directory, producing an apphost plus loose DLLs instead of a single
> native binary. Always clean when you change it.
