# <img src="assets/logo/instella-icon.svg" height="48" alt="Instella logo"> Instella [![release](https://github.com/DJGosnell/Instella/actions/workflows/release.yml/badge.svg)](https://github.com/DJGosnell/Instella/actions/workflows/release.yml)

Installer and update system for .NET applications. The installer is a C# program, `dotnet publish` turns it into one self-contained executable, and every update is signed and applied in a way that cannot half-apply.

**[Documentation](https://djgosnell.github.io/Instella/)** | **[Getting Started](https://djgosnell.github.io/Instella/guides/getting-started.html)** | **[API Reference](https://djgosnell.github.io/Instella/api/)** | **[Release Notes](https://djgosnell.github.io/Instella/releases/)**

---

## Packages

| Name | NuGet | Description |
|------|-------|-------------|
| [`Instella.Installer.Runtime`](https://www.nuget.org/packages/Instella.Installer.Runtime) | [![Instella.Installer.Runtime](https://img.shields.io/nuget/v/Instella.Installer.Runtime.svg?maxAge=60)](https://www.nuget.org/packages/Instella.Installer.Runtime) | Referenced by your installer. Fluent builder, wizard UI, install/update/uninstall pipeline. |
| [`Instella.Installer.Build`](https://www.nuget.org/packages/Instella.Installer.Build) | [![Instella.Installer.Build](https://img.shields.io/nuget/v/Instella.Installer.Build.svg?maxAge=60)](https://www.nuget.org/packages/Instella.Installer.Build) | Referenced by your installer. MSBuild targets that append the payload during `dotnet publish`. |
| [`Instella.Sdk`](https://www.nuget.org/packages/Instella.Sdk) | [![Instella.Sdk](https://img.shields.io/nuget/v/Instella.Sdk.svg?maxAge=60)](https://www.nuget.org/packages/Instella.Sdk) | Referenced by your application. `InstellaClient`: update checks, launching the updater, post-update detection. |
| [`Instella.Installer.Testing`](https://www.nuget.org/packages/Instella.Installer.Testing) | [![Instella.Installer.Testing](https://img.shields.io/nuget/v/Instella.Installer.Testing.svg?maxAge=60)](https://www.nuget.org/packages/Instella.Installer.Testing) | Referenced by your tests. In-memory file system and registry, fake platform services. |
| [`Instella.Core`](https://www.nuget.org/packages/Instella.Core) | [![Instella.Core](https://img.shields.io/nuget/v/Instella.Core.svg?maxAge=60)](https://www.nuget.org/packages/Instella.Core) | Transitive. Shared types: manifests, platform abstractions, exit codes. |
| [`instella-cli`](https://www.nuget.org/packages/instella-cli) | [![instella-cli](https://img.shields.io/nuget/v/instella-cli.svg?maxAge=60)](https://www.nuget.org/packages/instella-cli) | `dotnet tool`. `instella init \| keys \| upload \| publish \| list \| delete \| ci`. |

`Instella.Server` is not a NuGet package; it ships as a container image, `ghcr.io/djgosnell/instella-server` ([deployment](https://djgosnell.github.io/Instella/server-deployment.html)).

---

## Why Instella

Instella is an installer and update system for .NET applications. You describe the installer in
C#, in a small `*.Installer` project next to your app, and `dotnet publish` produces **one
self-contained executable** that carries your app. The same executable, installed next to your
app as `instella.exe`, later updates, repairs and uninstalls it.

- **Installer as code.** A fluent builder for identity, shortcuts, file associations, PATH,
  auto-start, registry values, prerequisites, wizard pages and custom install steps. No separate
  authoring tool; your compile is the installer.
- **Install migrations.** Small classes that deal with what came before: replacing a copy installed
  without Instella, moving old settings, cleaning up after an older version. They run once, under a
  condition, inside safety rules, and can be tested on fakes.
- **App upgrade programs.** Your app's own upgrade code (a database schema migration, a settings
  conversion) as a small exe beside the app. The installer and the in-app updater both run it on every
  version change, and roll back to the previous files if it fails.
- **Signed updates.** Every release is signed with your publisher key. An installed app accepts
  an update only if the signature verifies, it is for this app, OS and architecture, and it is
  newer than what is installed. The update server cannot forge or downgrade a release.
- **Updates that cannot half-apply.** Files are staged and verified, then swapped in by
  renames under a journal. A crash or power loss mid-update is rolled back or finished on the
  next start. Binary patches (BSDiff) are used when they are smaller.
- **A server to distribute releases.** An ASP.NET Core server with an admin UI, API keys,
  content-addressed storage (local disk or S3) and background patch generation, shipped as a
  container image.

---

## Support

| Platform | Status |
|---|---|
| Windows 10 / 11, x64, arm64, x86 | **Supported**: interactive wizard, silent installs, per-user and machine-wide (UAC) installs |
| Linux | Experimental: silent installs only |
| macOS | Experimental: silent installs only |

On Linux and macOS the runtime prints an "experimental" banner, a non-silent run exits 40 with a
hint to use `--silent`, and publishing for a non-Windows RID warns `INSTELLA0001` (add it to
`<NoWarn>` to acknowledge). Experimental platforms are not covered by the compatibility
guarantees; the [roadmap](docs/roadmap.md) lists what is planned for them. Any RID can be
published from any build host.

Instella needs the .NET 10 SDK. A NativeAOT installer (recommended: one small native exe) also
needs the MSVC build tools on Windows, see
[AOT prerequisite](docs/guides/getting-started.md#aot-prerequisite-windows).

## Quick start

Install the CLI and create a publisher key (keep the private key out of the repository):

```bash
dotnet tool install --global instella-cli
instella keys generate --out ~/keys/quicknotes.key.pem --password-env QN_KEY_PASSWORD
```

Create the installer project next to the app, then build the installer:

```bash
instella init --name QuickNotes --server https://updates.example.com --publisher-key <public key>
cd QuickNotes.Installer
dotnet publish -r win-x64 -c Release
# -> bin/Release/net10.0/win-x64/publish/QuickNotes.Installer.exe
```

[Getting started](https://djgosnell.github.io/Instella/guides/getting-started.html) covers the whole lifecycle: the installer's
`Program.cs`, in-app updates, the server, publishing a release and updating. A complete,
buildable example is in [`samples/`](samples/).

## Security model in brief

- The installer you ship is trusted through its Authenticode signature and an embedded SHA-256
  of its own contents; a corrupted or modified installer refuses to run (exit 12).
- Updates are trusted only through your publisher signature. The server is trusted for
  availability, not integrity: it can withhold an update, but not alter, forge or downgrade one.
- HTTPS is required for the update server (plain HTTP only on loopback, or by explicit opt-out).
- Downloaded prerequisites must match a SHA-256 in the manifest before they run.
- Machine-wide installs elevate through a UAC prompt; per-user installs never elevate.

Details, including what is out of scope, are in [security-model.md](docs/security-model.md).

## Documentation

The documentation site is at **[djgosnell.github.io/Instella](https://djgosnell.github.io/Instella/)**: guides, internals, the API
reference and release notes. Start with [getting started](https://djgosnell.github.io/Instella/guides/getting-started.html).
[`llm.md`](llm.md) and [`src/Instella.Server/llm.md`](src/Instella.Server/llm.md) are the full
reference for the runtime and the server.

## Building from source

Requires the **.NET 10 SDK** (pinned in `global.json`, rolling forward to the latest feature band).

```bash
dotnet build Instella.sln -c Release -nodeReuse:false
dotnet test --solution Instella.sln -c Release --no-build
```

`-nodeReuse:false` is not optional. Persistent MSBuild nodes keep a lock on
`Instella.Installer.Build.dll` and its copy of `Instella.Core.dll`, so a second build in the
same session fails with MSB3027/MSB3021. If you hit that, run `dotnet build-server shutdown`.
`dotnet test` rejects `-nodeReuse:false`: when it has to build, set `MSBUILDDISABLENODEREUSE=1` instead.

The tests use TUnit on Microsoft.Testing.Platform (`global.json`), so `dotnet test` takes
`--solution` or `--project`, and `--treenode-filter` instead of `--filter`
([verification.md](docs/verification.md)).

`scripts/verify.ps1` is the full local gate (build, tests, migrations, audit, packaging, AOT,
signing, end-to-end, Docker); `-Stage` runs a subset. See [verification.md](docs/verification.md).

## License

MIT, see [LICENSE](LICENSE).
