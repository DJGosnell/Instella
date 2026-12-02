<#
.SYNOPSIS
    Creates a component's tag and GitHub release page: <component>-v<version> on -Target.

.DESCRIPTION
    The last step of a component in the release job, after it was published (nuget.org, ghcr.io).
    When the tag already exists on -Target (a re-run of the job), it does nothing.
    gh release create makes the tag on the given commit, so the tag exists only once the release
    did. The page's body is the component's changelog section for the version; a missing or empty
    section fails. A pre-release version (0.2.0-rc.1) makes a pre-release page; only a final
    packages release is marked "Latest", so the repository's latest release stays the packages.

    Needs gh and GH_TOKEN (contents: write). -DryRun prints the command instead.

.EXAMPLE
    ./eng/release/Publish-GitHubRelease.ps1 -Component server -Target $env:GITHUB_SHA
    ./eng/release/Publish-GitHubRelease.ps1 -Component packages -Target HEAD -Assets out/*.nupkg -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('packages', 'cli', 'server')][string]$Component,
    [Parameter(Mandatory)][string]$Target,
    [string[]]$Assets = @(),
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseComponents.ps1')

$c = Get-ReleaseComponent $Component
$version = (Get-ComponentVersions)[$Component]
$tag = Get-ComponentTag $Component $version
if (Test-GitTag $tag) {
    # A re-run of the release job after a later step failed: this component already went out from
    # this commit, so there is nothing to do. A tag on another commit means the version was not bumped.
    $tagged = git -C $script:RepoRoot rev-list -n 1 $tag
    $wanted = git -C $script:RepoRoot rev-parse "$Target^{commit}"
    if ($LASTEXITCODE -eq 0 -and $tagged -and $tagged -eq $wanted) { Write-Host "$tag already released from $Target; skipped"; return }
    throw "$tag already exists: $Component $version is released; bump $($c.Property) in Version.props"
}

$notes = Get-ReleaseNotes -Component $Component -Version $version
$notesFile = Join-Path ([System.IO.Path]::GetTempPath()) "instella-notes-$tag.md"
Set-Content -Path $notesFile -Value $notes -Encoding utf8

$prerelease = $version.Contains('-')
$latest = ($Component -eq 'packages') -and -not $prerelease
$files = @($Assets | ForEach-Object { Get-ChildItem -Path $_ -File } | ForEach-Object FullName)
$arguments = @('release', 'create', $tag) + $files + @(
    '--target', $Target,
    '--title', "$($c.Title) $version",
    '--notes-file', $notesFile,
    "--prerelease=$($prerelease.ToString().ToLowerInvariant())",
    "--latest=$($latest.ToString().ToLowerInvariant())")

if ($DryRun) {
    Write-Host "gh $($arguments -join ' ')"
    Write-Host "--- notes ---`n$notes"
    return
}
& gh @arguments
if ($LASTEXITCODE -ne 0) { throw "gh release create $tag exited $LASTEXITCODE" }
Write-Host "Released $tag" -ForegroundColor Green
