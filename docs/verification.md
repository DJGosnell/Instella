# Verification

`scripts/verify.ps1` is Instella's verification gate. CI runs some of its stages on every pull request
(see [CI and releases](#ci-and-releases)); run the stages a change touches and paste the summary into
the pull request.

```powershell
./scripts/verify.ps1                          # every stage
./scripts/verify.ps1 -Stage Build,Test        # a subset (always run in the order below)
./scripts/verify.ps1 -Stage Pack -KeepTemp    # keep the scratch directory for inspection
```

Clone the repository to a short path (for example `C:\src\instella`). Build and Pack copy files into
deeply nested `obj/` folders, and above about 150 characters of clone path they fail with MSB3030
("could not copy ... because it was not found").

Run it from a PowerShell 7 prompt. From another shell use
`pwsh -Command "./scripts/verify.ps1 -Stage Build,Test"`: with `pwsh scripts/verify.ps1 ...` the
script runs as `-File`, which passes `Build,Test` as one string and fails parameter validation.

The script works in a fresh scratch directory under `%TEMP%` and deletes it afterwards unless
you pass `-KeepTemp`. `-Configuration` defaults to `Release`. The run stops at the first
`FAIL`. It ends with a summary table and exits non-zero if any stage failed, or, with `-NoSkip`
(which CI passes), if any stage was skipped.

## Stages

| Stage | What it proves | Needs |
|---|---|---|
| `Build` | The solution builds; warnings are errors (including the public API analyzers) | .NET 10 SDK |
| `Test` | Every unit, contract and integration test passes; at least one test ran. E2E, Docker and Signing tests are excluded (`--treenode-filter "/*/*/*/*[(Category!=E2E)&(Category!=Docker)&(Category!=Signing)]"`); each test assembly's HTML report goes to `TestResults/` | .NET 10 SDK |
| `Migrations` | The server's EF model has no change without a migration (`dotnet ef migrations has-pending-model-changes`) | `dotnet tool restore` (pins `dotnet-ef` in `dotnet-tools.json`) |
| `Audit` | No known-vulnerable package in the solution, direct or transitive | network access to nuget.org |
| `Pack` | Packages pack with the right version and licence; a generated consumer publishes from the local feed with a valid footer and stub; a republish is byte-identical and drops stale files; `win-arm64`, `linux-x64` (with `INSTELLA0001`) and `UseArtifactsOutput` publishes work; the `instella-cli` tool from the feed runs `instella init` for an ordinary app and the generated installer publishes (every package at `InstellaPackagesVersion`, `instella-cli` at `InstellaCliVersion`, from `Version.props`) | .NET 10 SDK |
| `Signing` | The Pack consumer published with `InstellaSignCommand` and a throwaway code-signing certificate is signed, installs `--silent`, and the installed `instella.exe` has a valid signature; the online installer (`InstellaEnabled=false`) published with the same command is signed | Windows, Windows SDK (`signtool.exe`); run together with `Pack` |
| `Aot` | The sample installer publishes with `PublishAot`, with no IL (trim/AOT) warnings, carries a footer, and runs alone in an empty directory | Windows, Visual Studio "Desktop development with C++" (MSVC linker, `vswhere.exe`) |
| `E2E` | A real server (Kestrel), the CLI, a generated app and installer: install, in-app update with restart, a crash in the middle of a commit and `--recover`, tamper refusal, uninstall, and a leak check | Windows; installs into the current user's profile and cleans up |
| `Docker` | The server image builds, starts with empty volumes, answers `/healthz`, accepts an upload, and keeps its state across a restart | Docker with a running daemon |

A stage whose tooling is missing reports `SKIP` and names what is missing. **SKIP is never
PASS**: a release candidate needs every stage to pass on a fully provisioned machine.

## Notes per stage

- **Build and Test** turn MSBuild node reuse off: Build with `-nodeReuse:false`, Test with the
  environment variable `MSBUILDDISABLENODEREUSE=1` (`dotnet test` on Microsoft.Testing.Platform
  rejects `-nodeReuse:false`). A persistent MSBuild node would keep the
  `Instella.Installer.Build` task assembly locked and fail the next build (MSB3027/MSB3021);
  `dotnet build-server shutdown` clears a stuck one.
- **Test** runs the TUnit tests on Microsoft.Testing.Platform (`global.json`):
  `dotnet test --solution Instella.sln` with `--treenode-filter` (TUnit's `[Category]`) in place of
  `--filter`. To run one project: `dotnet test --project tests/Instella.Core.Tests -c Release`.
  Every test run of the script (Test, Signing, E2E, Docker) writes TUnit's HTML report per test
  assembly (`<assembly>-<os>-<tfm>-report.html`) to `TestResults/` at the repository root; CI
  uploads that folder as a `test-results-*` artifact.
- **Test** includes `UploadConcurrencyTests`, which takes 15–30 s (SQLite write contention).
- **Pack** restores the consumer into a private packages folder, because the package version
  does not change between runs and the user-wide NuGet cache would otherwise hide API changes.
- **Signing** creates the certificate in `Cert:\CurrentUser\My` with a one-day lifetime and
  removes it afterwards. It publishes the project the `Pack` stage generated, so run
  `-Stage Pack,Signing`.
- **Aot** deletes the sample's `bin/` and `obj/` first: switching `PublishAot` without a clean
  silently reuses a non-AOT publish.
- **E2E** builds its binaries with test hooks (`-p:InstellaTestHooks=true`) into its own
  temporary directory, so hooked binaries never reach `bin/`. Set `INSTELLA_E2E_KEEP=1` to keep
  its work directory (builds, server data, logs). The tests are TUnit `[Explicit]`, so a plain
  `dotnet test` never runs them; the stage selects them by category
  (`--treenode-filter "/*/*/*/*[Category=E2E]"`), which runs explicit tests. Docker and Signing work the same way.
- **Docker** seeds the admin user and an API key into the volume's database from the host
  rather than driving the interactive setup page.

## Linux and macOS

`scripts/verify.sh` is the portable subset: build, test, pack and packaged consumption for the
host's own RID. The Windows-only stages (Signing, Aot, E2E) have no equivalent there.
`./scripts/verify.ps1 -Stage Build,Test,Migrations,Audit` also runs on Linux (in `pwsh`); the Windows
stages report `SKIP`.

## Provisioning a Windows machine for a full run

1. .NET 10 SDK (any 10.0 feature band; `global.json` rolls forward).
2. Visual Studio 2022 or later, or its Build Tools, with the "Desktop development with C++" workload
   (Aot). Build Tools 2026 verified on 2026-09-24. Of the workload's optional components only
   "MSVC Build Tools for x64/x86" and a "Windows 11 SDK" are needed; CMake, testing tools,
   AddressSanitizer and vcpkg can be unticked.
3. Windows SDK, for `signtool.exe` (Signing). The script uses the newest x64 `signtool.exe`
   under `%ProgramFiles(x86)%\Windows Kits\10\bin`.
4. Docker Desktop with the daemon running (Docker), or run that stage on a Linux machine.
5. PowerShell 7 (`pwsh`).

Run `./scripts/verify.ps1` with no arguments; the summary must show `PASS` for all nine
stages.

## CI and releases

GitHub Actions runs `.github/workflows/release.yml` for every pull request and every push to master. It
verifies each component in its own job: `verify-packages` (`verify.ps1 -Stage Build,Test,Audit,Pack
-NoSkip` on `windows-latest`, plus Signing, Aot and E2E when the packages are being released),
`verify-cli`, `verify-server` (the server tests and the Migrations and Docker stages on Ubuntu) and
`contract`. Each of these jobs uploads `TestResults/` (the TUnit HTML reports) as an artifact named
`test-results-packages`, `test-results-cli`, `test-results-server` or `test-results-contract`,
also when the job fails. On a push to master it then releases each component whose version in `Version.props` has no
tag yet. Run the other stages locally for changes that touch them and paste the summary into the pull
request. Nothing is published from a pull request: PR runs only verify, with read-only permissions.
`.github/workflows/server-image.yml` builds a one-off `:edge` server image when run by hand
([server-deployment.md](server-deployment.md#getting-the-image)).

Versions, release notes, the release job, nuget.org trusted publishing and the local rehearsal
(`scripts/release.ps1 -Component <packages|cli|server>`) are described in [releasing.md](releasing.md).
The Pack stage expects every package at `InstellaPackagesVersion` and `instella-cli` at
`InstellaCliVersion` (`Version.props`); a pre-release is just a version with a suffix there.
