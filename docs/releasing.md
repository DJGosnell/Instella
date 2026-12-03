# Releasing

Instella ships three components, each with its own version, release notes, tag and release page:

| Component | What is published | Version (`Version.props`) | Release notes | Tag |
|---|---|---|---|---|
| `packages` | Instella.Core, Instella.Sdk, Instella.Installer.Runtime, Instella.Installer.Build, Instella.Installer.Testing on nuget.org (with symbol packages) | `InstellaPackagesVersion` | [docs/releases/packages/](releases/packages/) | `packages-v<version>` |
| `cli` | the `instella-cli` .NET tool on nuget.org | `InstellaCliVersion` | [docs/releases/cli/](releases/cli/) | `cli-v<version>` |
| `server` | the image `ghcr.io/djgosnell/instella-server` | `InstellaServerVersion` | [docs/releases/server/](releases/server/) | `server-v<version>` |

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

Release notes are Markdown files, one per version: `docs/releases/<component>/<version>.md`.
**[docs/releases/README.md](releases/README.md) says how to write them**; follow it for every
user-visible change.

Every user-visible change adds a short, plain-language bullet to `docs/releases/<component>/unreleased.md`
of each component it changes (a change to Instella.Core may need a bullet in more than one). The pull
request that bumps a version renames `unreleased.md` to `<version>.md` with `git mv`, sets its heading
to `# <component title> <version>` (`# Instella CLI 0.2.0`; no date) and its summary, and adds a fresh
`unreleased.md` from the template in the README.

The documentation site lists the release notes automatically: `scripts/Write-ReleaseNotesToc.ps1` writes
its Release Notes menu (`docs/releases/toc.yml`, not committed) from the file names before DocFX runs, so
a new `<version>.md` needs no manual step.

The release page is that file word for word, titled with its first heading, read by
`scripts/Get-ReleaseNotes.ps1`. A release fails before it publishes anything when the file is
missing, holds nothing but headings and comments, or its heading is not `# <component title> <version>`.

## What the workflow does

`.github/workflows/release.yml` runs on every pull request, every push to `master` and by hand
(`workflow_dispatch`; on `master` a manual run releases like a push).

| Job (name in the Actions run) | Runner | What |
|---|---|---|
| `plan` (Plan) | ubuntu | `scripts/Get-PendingReleases.ps1`: the pending components and their versions. On a pull request also `scripts/Test-VersionBumps.ps1` (below). |
| `verify-packages` (Packages) | windows | `verify.ps1 -Stage Build,Test,Audit,Pack -NoSkip`; when the packages are being released also Signing, Aot and E2E, then `scripts/Invoke-ComponentPack.ps1 -Component packages`. Test reports: artifact `test-results-packages` |
| `verify-cli` (CLI) | windows | the CLI tests (`dotnet test --project tests/Instella.CLI.Tests`) and `Invoke-ComponentPack.ps1 -Component cli`. Test reports: `test-results-cli` |
| `verify-server` (Server) | ubuntu | the server tests (`dotnet test --project tests/Instella.Server.Tests`) and `verify.ps1 -Stage Migrations,Docker -NoSkip`. Test reports: `test-results-server` |
| `contract` (Contract tests) | ubuntu | `dotnet test --project tests/Instella.Contract.Tests` (clients against the server). Test reports: `test-results-contract` |
| `release` (Release) | ubuntu | per pending component, in this order: packages (nuget.org push of the five packages and their symbols, tag, release page), cli (nuget.org push of `instella-cli`, tag, release page), server (the image to ghcr.io, tag, release page) |

The `release` job runs only on `master`, only when a component is pending, and only after a reviewer
approves it once in the `release` environment. It needs `plan` and `contract` to pass, and the verify
job of every pending component: when one of those failed, the job fails before it publishes anything, so
components that ship together pass together. A failed verify job of a component that is not being
released blocks nothing.

The job first checks the release notes of every pending component, then publishes each one and creates
its tag after it with `scripts/Publish-GitHubRelease.ps1` (`gh release create <tag> --target <commit>`).
So a tag exists only for a release that went out. A failed step stops the steps after it, so a failure
in packages leaves cli and server unreleased in that run. Re-running the job is safe: `--skip-duplicate`
on nuget.org, the image push is idempotent, and `Publish-GitHubRelease.ps1` skips a tag that already
exists on the same commit. Pre-release versions get a pre-release page; only a final packages release is
marked "Latest" on GitHub.

### nuget.org

nuget.org accepts the pushes through **trusted publishing**: the job's GitHub OIDC token is exchanged
(`NuGet/login`) for an API key that lives one hour, so no key is stored. The nuget.org policy names this
repository, the workflow file `release.yml` and the environment `release`, and allows the `Instella.*`
and `instella-cli` packages; the `NUGET_USER` repository secret holds the nuget.org profile name.
Renaming the workflow file or the environment breaks publishing until the policy is updated.

### The server image

The server steps publish the server (`dotnet publish`, version from `InstellaServerVersion`), builds the
image from `src/Instella.Server/Dockerfile` and pushes `ghcr.io/djgosnell/instella-server:<version>`,
plus `:latest` for a version without a pre-release suffix, with the workflow's `GITHUB_TOKEN`
(`packages: write`). Only then does it create the `server-v<version>` tag and release page, with the
`deploy/` directory attached as `instella-deploy-<version>.tar.gz` for [automatic upgrades](server-upgrades.md).

`.github/workflows/server-image.yml`, run by hand on any branch, builds a one-off `:edge` image of an
unreleased commit with the assembly version `<InstellaServerVersion>-edge.<run number>`. It creates no tag.

## The pull request check

On a pull request, `Test-VersionBumps.ps1` maps the changed files to components and warns (an
annotation and a line in the job summary; never a failure) when a changed component:

- has a version that is already tagged: merging releases nothing until the version is bumped;
- changed neither its `unreleased.md` nor the notes of its pending version;
- has a pending version (changed or bumped in this pull request) without a usable
  `docs/releases/<component>/<version>.md`: its release would fail.

| Paths | Components |
|---|---|
| `src/Instella.Core/**` | packages, cli, server |
| `src/Instella.{Sdk,Installer.Runtime,Installer.Build,Installer.Testing}/**`, `README.md` | packages |
| `src/Instella.CLI/**` | cli |
| `src/Instella.Server/**`, `deploy/**`, `scripts/build.ps1`, `scripts/deploy.sh` | server |
| `assets/**` | packages, cli |
| `Directory.Build.props`, `Directory.Build.targets`, `Directory.Packages.props`, `global.json` | packages, cli, server |
| anything else (tests, docs including `docs/releases/`, samples, workflows, `scripts/verify.*`, `llm.md`, `Version.props`) | none |

The map lives in `scripts/ReleaseComponents.ps1`.

## Locally

```powershell
git fetch --tags                                       # the pending check reads local tags
./scripts/Get-PendingReleases.ps1                  # what a push to master would release
./scripts/Test-VersionBumps.ps1 -Base origin/master   # the pull request check for this branch
./scripts/Test-VersionBumps.ps1 -Base origin/master -Files src/Instella.Server/Program.cs   # try the map
./scripts/Get-ReleaseNotes.ps1 -Component cli      # the release page text, or the reason it fails
./scripts/Invoke-ComponentPack.ps1 -Component packages -OutputDir artifacts/packages
./scripts/release.ps1 -Component server                # rehearse one component's release
```

`scripts/release.ps1 -Component <packages|cli|server>` rehearses a release on a clean tree: the version
is not tagged yet, the release notes exist, `verify.ps1 -NoSkip` passes (packages and cli:
Build,Test,Audit,Pack,Signing,Aot,E2E; server: Build,Test,Migrations,Docker; `-GateStages` overrides),
then it packs into `artifacts/<tag>/` or builds and saves the server image there (`scripts/build.ps1`).
`-CheckOnly` stops after the notes. It publishes nothing.

To build the documentation site locally, run `./scripts/Write-ReleaseNotesToc.ps1`, then
`docfx docs/docfx.json` (DocFX 2.81.0, `dotnet tool install -g docfx --version 2.81.0`); the site is
written to `docs/_site`.
