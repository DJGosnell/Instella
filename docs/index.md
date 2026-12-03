---
_layout: landing
---

<div style="text-align: center; padding: 0.75rem 0 0.5rem;">
  <img src="../assets/logo/instella-icon.svg" alt="Instella" style="height: 64px; margin-bottom: 0.5rem;" />
  <h1 style="margin-bottom: 0.25rem; font-size: 2rem;">Instella</h1>
  <p style="font-size: 1.1rem; color: #666; max-width: 640px; margin: 0 auto;">
    An installer and update system for .NET applications. You describe the installer in C#, and
    <code>dotnet publish</code> produces one self-contained executable that installs, updates, repairs
    and uninstalls your app.
  </p>
</div>

---

## Documentation

<div class="row" style="margin-top: 0.5rem;">
<div class="col-md-6">

### [Getting started](guides/getting-started.md)
Install the CLI, create an installer project, publish a release and update an installed app.

### [Installer builder](guides/builder.md)
The fluent builder: identity, shortcuts, file associations, wizard pages and custom install steps.

### [Install migrations](migrations.md)
Classes that deal with what came before: a copy installed without Instella, old settings, leftovers.

### [App upgrade programs](app-upgrade.md)
The app's own data upgrades, run by the installer and the in-app updater on every version change.

### [Windows services](windows-services.md)
Declaring services, the install steps that manage them, and rollback.

### [Testing installers](guides/testing.md)
Run installers against an in-memory file system and registry with fake platform services.

</div>
<div class="col-md-6">

### [Publishing releases](publishing.md)
Upload signed releases and installers by hand or from GitHub or Gitea Actions.

### [Signing and keys](signing-and-keys.md)
Publisher keys: generation, storage, rotation, loss and KMS signing.

### [Distribution and signing](distribution-and-signing.md)
Authenticode signing of the installer and the stub it installs.

### [Server](guides/server.md)
The update server: packages, API keys, publisher keys, release approval and storage.

### [CLI](guides/cli.md)
The `instella` tool: `init`, `keys`, `upload`, `publish`, `list`, `delete` and `ci`.

### [In-app updates: SDK](guides/sdk.md)
`InstellaClient` in your app: update checks, launching the updater, post-update detection.

</div>
</div>

---

## Your installer is a C# program

The installer is a small `*.Installer` project next to your app. Its `Program.cs` describes the
installer:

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

`dotnet publish -r win-x64 -c Release` builds it into one executable that carries the app. The
[getting started](guides/getting-started.md) guide walks through the whole lifecycle, from the first
publisher key to an installed app that updates itself.
