# Releasing

Instella ships three components, each with its own version, changelog, tag and release page:

| Component | What is published | Version (`Version.props`) | Changelog | Tag |
|---|---|---|---|---|
| `packages` | Instella.Core, Instella.Sdk, Instella.Installer.Runtime, Instella.Installer.Build, Instella.Installer.Testing on nuget.org (with symbol packages) | `InstellaPackagesVersion` | [CHANGELOG.md](../CHANGELOG.md) | `packages-v<version>` |
| `cli` | the `instella-cli` .NET tool on nuget.org | `InstellaCliVersion` | [src/Instella.CLI/CHANGELOG.md](../src/Instella.CLI/CHANGELOG.md) | `cli-v<version>` |
| `server` | the image `ghcr.io/djgosnell/instella-server` | `InstellaServerVersion` | [src/Instella.Server/CHANGELOG.md](../src/Instella.Server/CHANGELOG.md) | `server-v<version>` |

The five packages share one version because Installer.Build (the footer writer, with Core vendored)
and Installer.Runtime (the reader) must match, and the Sdk and the installed stub speak one updater
command line. The CLI and the server have their own versions: the CLI talks to the server over
`/api/v1` ([compatibility.md](compatibility.md#server-and-client-versions)), and `instella init` writes
the packages version it was built with into a new installer project, not the CLI's own version.

The tags `v0.1.0-rc.1` to `v0.1.0-rc.4` are from before the split, when one version covered everything.

## Versions

`Version.props` at the repository root holds the three versions; `Directory.Build.props` imports it and
sets `Version` for each project (Instella.CLI the CLI version, Instella.Server the server version,
every other project the packages version). The version includes any pre-release suffix:
`0.2.0-rc.1` is a pre-release, `0.2.0` a release, and going from `rc.1` to `rc.2` is a bump like
any other. There is no `VersionSuffix` any more.

A component is **pending** when its version has no tag yet. Every push to `master` releases each pending
component; nothing else starts a release. To release, bump the version in `Version.props` in the pull
request that should ship it.

## Release notes

Every user-facing change adds a bullet to the changelog of the component it changes, under
`## [Unreleased]` (a change to Instella.Core may need a bullet in more than one). The pull request that
bumps a version renames `## [Unreleased]` to `## [<version>]` (no date: git records when the tag was
created) and starts a new empty `## [Unreleased]` above it, plus the link line at the end of the
file.

The release page's text is that section, read by `eng/release/Get-ReleaseNotes.ps1`. A release fails
before it publishes anything when the section is missing or empty, or when its heading has anything
after the version, such as a date.

## What the workflow does

`.github/workflows/release.yml` runs on every pull request, every push to `master` and by hand
(`workflow_dispatch`; on `master` a manual run releases like a push).

| Job | Runner | What |
|---|---|---|
| `plan` | ubuntu | `eng/release/Get-PendingReleases.ps1`: the pending components and their versions. On a pull request also `eng/release/Test-VersionBumps.ps1` (below). |
| `verify-packages` | windows | `verify.ps1 -Stage Build,Test,Audit,Pack -NoSkip`; when the packages are being released also Signing, Aot and E2E, then `eng/release/Invoke-ComponentPack.ps1 -Component packages` |
| `verify-cli` | windows | the CLI tests and `Invoke-ComponentPack.ps1 -Component cli` |
| `verify-server` | ubuntu | the server tests and `verify.ps1 -Stage Migrations,Docker -NoSkip` |
| `contract` | ubuntu | `tests/Instella.Contract.Tests` (clients against the server) |
| `release-packages` | ubuntu | nuget.org push of the five packages and their symbols, then the tag and release page |
| `release-cli` | ubuntu | nuget.org push of `instella-cli`, then the tag and release page |
| `release-server` | ubuntu | the image to ghcr.io, then the tag and release page |

A `release-*` job runs only on `master`, only when its component is pending, and only after a reviewer
approves it in the `release` environment. It needs its own verify job and `contract` to pass. When
several components are pending in one run, each release job also needs the other pending components'
verify jobs, so components that ship together pass together. A failed verify job of a component that
is not being released blocks nothing.

Each release job first checks the release notes, then publishes, and creates the tag last with
`eng/release/Publish-GitHubRelease.ps1` (`gh release create <tag> --target <commit>`). So a tag exists
only for a release that went out; a release job that failed half way can be re-run (`--skip-duplicate`
on nuget.org, the image push is idempotent). Pre-release versions get a pre-release page; only a final
packages release is marked "Latest" on GitHub.

### nuget.org

nuget.org accepts the pushes through **trusted publishing**: the job's GitHub OIDC token is exchanged
(`NuGet/login`) for an API key that lives one hour, so no key is stored. The nuget.org policy names this
repository, the workflow file `release.yml` and the environment `release`, and allows the `Instella.*`
and `instella-cli` packages; the `NUGET_USER` repository secret holds the nuget.org profile name.
Renaming the workflow file or the environment breaks publishing until the policy is updated.

### The server image

`release-server` publishes the server (`dotnet publish`, version from `InstellaServerVersion`), builds the
image from `src/Instella.Server/Dockerfile` and pushes `ghcr.io/djgosnell/instella-server:<version>`,
plus `:latest` for a version without a pre-release suffix, with the workflow's `GITHUB_TOKEN`
(`packages: write`). Only then does it create the `server-v<version>` tag and release page.

`.github/workflows/server-image.yml`, run by hand on any branch, builds a one-off `:edge` image of an
unreleased commit with the assembly version `<InstellaServerVersion>-edge.<run number>`. It creates no tag.

## The pull request check

On a pull request, `Test-VersionBumps.ps1` maps the changed files to components and warns (an
annotation and a line in the job summary; never a failure) when a changed component:

- has a version that is already tagged: merging releases nothing until the version is bumped;
- gained no bullet in its changelog;
- has a pending version but no `## [<version>]` section yet, or a dated one: its release would fail.

| Paths | Components |
|---|---|
| `src/Instella.Core/**` | packages, cli, server |
| `src/Instella.{Sdk,Installer.Runtime,Installer.Build,Installer.Testing}/**`, `README.md` | packages |
| `src/Instella.CLI/**` | cli |
| `src/Instella.Server/**`, `deploy/**`, `scripts/build.ps1`, `scripts/deploy.sh` | server |
| `assets/**` | packages, cli |
| `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json` | packages, cli, server |
| anything else (tests, docs, samples, workflows, `scripts/verify.*`, changelogs, `llm.md`, `Version.props`) | none |

The map lives in `eng/release/ReleaseComponents.ps1`.

## Locally

```powershell
git fetch --tags                                       # the pending check reads local tags
./eng/release/Get-PendingReleases.ps1                  # what a push to master would release
./eng/release/Test-VersionBumps.ps1 -Base origin/master   # the pull request check for this branch
./eng/release/Test-VersionBumps.ps1 -Base origin/master -Files src/Instella.Server/Program.cs   # try the map
./eng/release/Get-ReleaseNotes.ps1 -Component cli      # the release page text, or the reason it fails
./eng/release/Invoke-ComponentPack.ps1 -Component packages -OutputDir artifacts/packages
./scripts/release.ps1 -Component server                # rehearse one component's release
```

`scripts/release.ps1 -Component <packages|cli|server>` rehearses a release on a clean tree: the version
is not tagged yet, the release notes exist, `verify.ps1 -NoSkip` passes (packages and cli:
Build,Test,Audit,Pack,Signing,Aot,E2E; server: Build,Test,Migrations,Docker; `-GateStages` overrides),
then it packs into `artifacts/<tag>/` or builds and saves the server image there (`scripts/build.ps1`).
`-CheckOnly` stops after the notes. It publishes nothing.
