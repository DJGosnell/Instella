<#
.SYNOPSIS
    Prints one component's version from Version.props (for workflow steps and scripts).

.EXAMPLE
    ./eng/release/Get-ComponentVersion.ps1 -Component server
#>
[CmdletBinding()]
param([Parameter(Mandatory)][ValidateSet('packages', 'cli', 'server')][string]$Component)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseComponents.ps1')
(Get-ComponentVersions)[$Component]
