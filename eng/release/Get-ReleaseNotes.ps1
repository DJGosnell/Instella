<#
.SYNOPSIS
    Prints (or writes) a component's release notes: docs/releases/<component>/<version>.md.

.DESCRIPTION
    Fails when the file is missing, has nothing but headings and comments, or its first heading is
    not "# <component title> <version>" ("# Instella CLI 0.2.0"). The release job runs it for every
    pending component before publishing anything, so a release without notes stops before nuget.org
    or ghcr.io sees it. The release page is the file word for word, titled with its first heading.
    docs/releases/README.md says how to write the notes.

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
if ($OutFile) { [System.IO.File]::WriteAllText([System.IO.Path]::GetFullPath($OutFile), $notes.Text) }
else { $notes.Text }
