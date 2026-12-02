<#
.SYNOPSIS
    Warns about changes a merge would not release, and changes without release notes.

.DESCRIPTION
    Maps the files changed between -Base and -Head (git diff --name-only base...head) to components
    (ReleaseComponents.ps1). For each changed component it warns when:

      - its version in Version.props already has a tag, so merging releases nothing: bump
        the version (pre-release or final) in Version.props;
      - neither its pending notes (docs/releases/<component>/unreleased.md) nor the notes of its
        pending version (docs/releases/<component>/<version>.md) changed: every user-visible change
        adds a bullet there (docs/releases/README.md).

    For each changed or bumped component (its version differs from the base's Version.props) whose
    version is untagged it warns when docs/releases/<component>/<version>.md is missing, empty or
    does not start with "# <component title> <version>": the release would fail.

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

# Components whose version differs from the base's Version.props (none when the base has no readable one).
$bumped = @()
$baseProps = git -C $script:RepoRoot show "$($Base):Version.props" 2>$null
if ($LASTEXITCODE -eq 0 -and $baseProps) {
    try {
        $baseVersions = Get-ComponentVersions ($baseProps -join "`n")
        $bumped = @($versions.Keys | Where-Object { $versions[$_] -ne $baseVersions[$_] })
    }
    catch { $bumped = @() }
}
$global:LASTEXITCODE = 0

$warnings = [System.Collections.Generic.List[string]]::new()
foreach ($name in $versions.Keys) {
    $isChanged = $changed.Contains($name)
    if (-not $isChanged -and $bumped -notcontains $name) { continue }
    $c = Get-ReleaseComponent $name
    $version = $versions[$name]
    $tag = Get-ComponentTag $name $version
    $notesPath = Get-ReleaseNotesPath $name $version
    $unreleasedPath = Get-UnreleasedNotesPath $name
    $tagged = Test-GitTag $tag

    if ($isChanged) {
        $sample = ($changed[$name] | Select-Object -First 3) -join ', '
        if ($changed[$name].Count -gt 3) { $sample += ", +$($changed[$name].Count - 3) more" }
        if ($tagged) {
            $warnings.Add("$name changed ($sample) but $($c.Property) $version is already released ($tag): merging releases nothing. Bump $($c.Property) in Version.props to release it.")
        }
        $notesChanged = ($Files -contains $unreleasedPath) -or (-not $tagged -and $Files -contains $notesPath)
        if (-not $notesChanged) {
            $warnings.Add("$name changed ($sample) but its release notes did not: add a bullet to $unreleasedPath$(if (-not $tagged) { " (or $notesPath)" }) for every user-visible change (docs/releases/README.md).")
        }
    }

    if (-not $tagged) {
        try { $null = Get-ReleaseNotes -Component $name -Version $version }
        catch { $warnings.Add("$name $version is pending but its release would fail: $($_.Exception.Message)") }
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
