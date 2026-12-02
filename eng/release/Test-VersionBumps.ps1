<#
.SYNOPSIS
    Warns about changes a merge would not release, and changes without release notes.

.DESCRIPTION
    Maps the files changed between -Base and -Head (git diff --name-only base...head) to components
    (ReleaseComponents.ps1). For each changed component it warns when:

      - its version in Version.props already has a tag, so merging releases nothing: bump
        the version (pre-release or final) in Version.props;
      - its changelog gained no entry: every user-facing change adds a bullet to the right
        changelog's [Unreleased] section (or to the section of the new version);
      - its version is untagged but the changelog has no "## [<version>]" section yet, or the
        heading carries a date: the release would fail until it is exactly "## [<version>]" (an
        [Unreleased] heading is renamed when the version is set).

    Warnings only: the exit code is 0 unless the script itself fails. In a workflow each warning
    is a ::warning:: annotation and the step summary lists them.

.PARAMETER Base
    The commit the change is compared with (a pull request's base, origin/master locally).

.PARAMETER Files
    Use these paths as the changed files instead of the diff (to try the mapping).

.EXAMPLE
    ./eng/release/Test-VersionBumps.ps1 -Base origin/master
    ./eng/release/Test-VersionBumps.ps1 -Base origin/master -Files src/Instella.Server/Program.cs
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Base,
    [string]$Head = 'HEAD',
    [string[]]$Files
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseComponents.ps1')

$diffed = -not $Files
if ($diffed) {
    $Files = @(git -C $script:RepoRoot diff --name-only "$Base...$Head")
    if ($LASTEXITCODE -ne 0) { throw "git diff $Base...$Head failed" }
}
$Files = @($Files | ForEach-Object { $_ -split ',' } | Where-Object { $_ })

$changed = [ordered]@{}
foreach ($f in $Files) {
    foreach ($c in Get-ComponentsForPath $f) {
        if (-not $changed.Contains($c)) { $changed[$c] = [System.Collections.Generic.List[string]]::new() }
        $changed[$c].Add($f)
    }
}

$versions = Get-ComponentVersions
$warnings = [System.Collections.Generic.List[string]]::new()
foreach ($name in $changed.Keys) {
    $c = Get-ReleaseComponent $name
    $version = $versions[$name]
    $tag = Get-ComponentTag $name $version
    $sample = ($changed[$name] | Select-Object -First 3) -join ', '
    if ($changed[$name].Count -gt 3) { $sample += ", +$($changed[$name].Count - 3) more" }

    if (Test-GitTag $tag) {
        $warnings.Add("$name changed ($sample) but $($c.Property) $version is already released ($tag): merging releases nothing. Bump $($c.Property) in Version.props to release it.")
    }
    else {
        $section = Get-ChangelogSection -Path (Join-Path $script:RepoRoot $c.Changelog) -Version $version
        if (-not $section) {
            $warnings.Add("$name $version is pending but $($c.Changelog) has no '## [$version]' section: its release fails until the section exists.")
        }
        elseif (-not $section.Plain) {
            $warnings.Add("$name $version is pending but its $($c.Changelog) heading is '$($section.Heading)': its release fails until the heading is '## [$version]' with no date.")
        }
    }

    # Added bullets in the component's changelog, compared with the base.
    $added = @(if ($diffed -or $Files -contains $c.Changelog) {
        git -C $script:RepoRoot diff "$Base...$Head" -- $c.Changelog | Where-Object { $_ -match '^\+\s*[-*] \S' }
    })
    if ($added.Count -eq 0) {
        $warnings.Add("$name changed ($sample) but $($c.Changelog) gained no entry: add a bullet under [Unreleased] (or under ## [$version]) for every user-facing change.")
    }
}

if ($changed.Count -eq 0) { Write-Host 'No released component changed.' }
else { Write-Host "Changed components: $($changed.Keys -join ', ')" }

foreach ($w in $warnings) {
    if ($env:GITHUB_ACTIONS -eq 'true') { Write-Host "::warning title=Release check::$w" }
    else { Write-Warning $w }
}
$summary = @('### Release check', '')
$summary += if ($changed.Count -eq 0) { 'No released component changed.' } else { "Changed components: $($changed.Keys -join ', ')" }
$summary += ''
$summary += if ($warnings.Count -eq 0) { 'No warnings.' } else { @($warnings | ForEach-Object { "- :warning: $_" }) }
Write-StepSummary ($summary + '')
exit 0
