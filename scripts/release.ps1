<#
.SYNOPSIS
    Rehearses the release of one component locally: checks, verification gate, packages or image.

.DESCRIPTION
    Instella releases three components with their own versions in Version.props (packages, cli,
    server; docs/releasing.md). Releases happen in .github/workflows/release.yml when a version
    without a tag reaches master; this script runs the same checks and builds on this machine and
    publishes nothing.

      1. The working tree is clean.
      2. The component's version (Version.props) has no tag <component>-v<version> yet.
      3. The release notes docs/releases/<component>/<version>.md exist, are not empty and start
         with "# <component title> <version>" (eng/release/Get-ReleaseNotes.ps1).
      4. ./scripts/verify.ps1 -NoSkip -Stage <GateStages> passes.
      5. packages and cli: eng/release/Invoke-ComponentPack.ps1 into artifacts/<tag>;
         server: scripts/build.ps1 builds and saves the image into artifacts/<tag>.

    -CheckOnly stops after step 3 and prints the notes.

.PARAMETER Component
    packages, cli or server.

.PARAMETER GateStages
    The verify.ps1 stages to run in step 4. Defaults: packages and cli Build,Test,Audit,Pack,Signing,
    Aot,E2E; server Build,Test,Migrations,Docker.

.EXAMPLE
    ./scripts/release.ps1 -Component packages
    ./scripts/release.ps1 -Component server -CheckOnly
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('packages', 'cli', 'server')][string]$Component,
    [switch]$CheckOnly,
    [string[]]$GateStages
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../eng/release/ReleaseComponents.ps1')

$repoRoot = $script:RepoRoot

function Step([string]$Text) { Write-Host "`n=== $Text ===" -ForegroundColor Cyan }
function Fail([string]$Text) { Write-Host "release: $Text" -ForegroundColor Red; exit 1 }

Push-Location $repoRoot
try {
    Step 'Tree'
    $dirty = git status --porcelain
    if ($LASTEXITCODE -ne 0) { Fail 'git status failed' }
    if ($dirty) { Fail "the working tree is not clean:`n$($dirty -join "`n")" }

    Step 'Version'
    $c = Get-ReleaseComponent $Component
    $version = (Get-ComponentVersions)[$Component]
    $tag = Get-ComponentTag $Component $version
    if (Test-GitTag $tag) { Fail "$tag exists: $Component $version is released. Bump $($c.Property) in Version.props (git fetch --tags if this is unexpected)." }
    Write-Host "$($c.Title) $version ($(if ($version.Contains('-')) { 'pre-release' } else { 'release' })), tag $tag"

    Step 'Release notes'
    try { $notes = Get-ReleaseNotes -Component $Component -Version $version } catch { Fail $_.Exception.Message }
    if ($CheckOnly) { Write-Host $notes.Text; return }

    if (-not $GateStages) {
        $GateStages = if ($Component -eq 'server') { @('Build', 'Test', 'Migrations', 'Docker') }
                      else { @('Build', 'Test', 'Audit', 'Pack', 'Signing', 'Aot', 'E2E') }
    }
    Step "Verification gate ($($GateStages -join ','), -NoSkip)"
    & (Join-Path $PSScriptRoot 'verify.ps1') -Stage $GateStages -NoSkip
    if ($LASTEXITCODE -ne 0) { Fail 'verify.ps1 failed' }

    $outDir = Join-Path $repoRoot "artifacts/$tag"
    if ($Component -eq 'server') {
        Step 'Server image'
        & (Join-Path $PSScriptRoot 'build.ps1') -Version $version -ImageName 'instella-server' -OutputDir $outDir
        if (-not $?) { Fail 'build.ps1 failed' }
    }
    else {
        Step 'Pack'
        & (Join-Path $repoRoot 'eng/release/Invoke-ComponentPack.ps1') -Component $Component -OutputDir $outDir
        if (-not $?) { Fail 'packing failed' }
    }

    Step 'Release notes'
    Write-Host "$($notes.Path):`n"
    Write-Host $notes.Text
    Write-Host "`nNothing was published. Merging this version to master runs .github/workflows/release.yml, which releases $tag."
}
finally {
    Pop-Location
}
