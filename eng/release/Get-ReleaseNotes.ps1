<#
.SYNOPSIS
    Prints (or writes) a component's release notes: its changelog's "## [<version>]" section.

.DESCRIPTION
    Fails when the section is missing or empty, or its heading is not exactly "## [0.2.0]"
    (release notes carry no date: git records it). Each
    release job runs it before publishing anything, so a release without notes stops before
    nuget.org or ghcr.io sees it.

.EXAMPLE
    ./eng/release/Get-ReleaseNotes.ps1 -Component server
    ./eng/release/Get-ReleaseNotes.ps1 -Component cli -Version 0.2.0-rc.1 -OutFile notes.md
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('packages', 'cli', 'server')][string]$Component,
    # Defaults to the component's version in Version.props.
    [string]$Version,
    [string]$OutFile
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseComponents.ps1')

if (-not $Version) { $Version = (Get-ComponentVersions)[$Component] }
$notes = Get-ReleaseNotes -Component $Component -Version $Version
if ($OutFile) { Set-Content -Path $OutFile -Value $notes -Encoding utf8 }
else { $notes }
