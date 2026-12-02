<#
.SYNOPSIS
    Lists the components whose version in Version.props has no release tag yet.

.DESCRIPTION
    A component is pending when the tag <component>-v<version> (packages-v0.2.0, cli-v0.2.0,
    server-v0.2.0) does not exist. The release workflow's plan job runs this; on a push to master
    each pending component is released. Locally, fetch the tags first (git fetch --tags) or a
    component already released elsewhere shows as pending. The Notes column names the release notes
    file of each version (docs/releases/<component>/<version>.md) and says when it is missing.

    In a workflow it writes to GITHUB_OUTPUT, for each component <c>: <c>=true|false,
    <c>_version, <c>_tag, <c>_prerelease=true|false; plus pending=<comma list> and any=true|false.
    It also writes a table to the step summary.

.EXAMPLE
    ./eng/release/Get-PendingReleases.ps1
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseComponents.ps1')

$versions = Get-ComponentVersions
$rows = foreach ($name in $versions.Keys) {
    $version = $versions[$name]
    $tag = Get-ComponentTag $name $version
    [pscustomobject]@{
        Component  = $name
        Version    = $version
        Tag        = $tag
        Pending    = -not (Test-GitTag $tag)
        Prerelease = $version.Contains('-')
        Notes      = $(if (Read-ReleaseNotesFile -Component $name -Version $version) { Get-ReleaseNotesPath $name $version } else { "missing: $(Get-ReleaseNotesPath $name $version)" })
    }
}

$rows | Format-Table -AutoSize | Out-String | Write-Host
$pending = @($rows | Where-Object Pending | ForEach-Object Component)
Write-Host $(if ($pending) { "Pending: $($pending -join ', ')" } else { 'Nothing pending: every version is tagged.' })

$lower = { param($b) $b.ToString().ToLowerInvariant() }
$out = foreach ($r in $rows) {
    "$($r.Component)=$(& $lower $r.Pending)"
    "$($r.Component)_version=$($r.Version)"
    "$($r.Component)_tag=$($r.Tag)"
    "$($r.Component)_prerelease=$(& $lower $r.Prerelease)"
}
Write-GitHubOutput (@($out) + "pending=$($pending -join ',')" + "any=$(& $lower ($pending.Count -gt 0))")

Write-StepSummary (@('### Release plan', '', '| Component | Version | Tag | Pending |', '|---|---|---|---|') +
    @($rows | ForEach-Object { '| {0} | {1} | `{2}` | {3} |' -f $_.Component, $_.Version, $_.Tag, $(if ($_.Pending) { 'yes' } else { 'no' }) }) + '')
exit 0
