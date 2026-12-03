# API reference

Reference for the public types of the four library packages. Installer projects use
`Instella.Installer.Runtime` (and `Instella.Installer.Testing` in their tests); applications use
`Instella.Sdk`. `Instella.Core` holds the types the other packages share.

| Package | Namespaces |
|---|---|
| Instella.Core | [Instella.Core.FileSystem](Instella.Core.FileSystem.yml), [Instella.Core.Installation](Instella.Core.Installation.yml), [Instella.Core.Logging](Instella.Core.Logging.yml), [Instella.Core.Manifest](Instella.Core.Manifest.yml), [Instella.Core.Platform](Instella.Core.Platform.yml), [Instella.Core.Trust](Instella.Core.Trust.yml), [Instella.Core.Update](Instella.Core.Update.yml) |
| Instella.Sdk | [Instella.Sdk](Instella.Sdk.yml) |
| Instella.Installer.Runtime | [Instella.Installer.Runtime.Builders](Instella.Installer.Runtime.Builders.yml), [Instella.Installer.Runtime.Installation](Instella.Installer.Runtime.Installation.yml), [Instella.Installer.Runtime.Installation.Builders](Instella.Installer.Runtime.Installation.Builders.yml), [Instella.Installer.Runtime.Migrations](Instella.Installer.Runtime.Migrations.yml), [Instella.Installer.Runtime.UI.Widgets](Instella.Installer.Runtime.UI.Widgets.yml) |
| Instella.Installer.Testing | [Instella.Installer.Testing](Instella.Installer.Testing.yml) |

Type homes that are easy to miss:

- `UpdateInfo`, `UpdateCheckResult` and `UpdateCheckStatus` live in `Instella.Core.Update`; the SDK
  returns them.
- `InstalledManifest` lives in `Instella.Core.Installation`, so the SDK reads it without the runtime.
- `InstellaInstaller`, the entry point of an installer project, lives in `Instella.Installer.Runtime.Builders`.

`Instella.Installer.Build` (MSBuild targets for the two-stage publish) and the `instella` CLI are not
part of the API reference.
