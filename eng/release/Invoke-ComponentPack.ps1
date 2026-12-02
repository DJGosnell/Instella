<#
.SYNOPSIS
    Packs the NuGet packages of one component (packages or cli) and checks their versions.

.DESCRIPTION
    packages: Instella.Core, Instella.Sdk, Instella.Installer.Runtime, Instella.Installer.Build and
    Instella.Installer.Testing at InstellaPackagesVersion, with symbol packages for Core, Sdk,
    Runtime and Testing. cli: the instella-cli tool at InstellaCliVersion (no symbol package: the
    PDBs ship inside the tool). Every .nupkg in -OutputDir must carry the component's version.

.EXAMPLE
    ./eng/release/Invoke-ComponentPack.ps1 -Component packages -OutputDir artifacts/packages
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('packages', 'cli')][string]$Component,
    [Parameter(Mandatory)][string]$OutputDir,
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseComponents.ps1')

$c = Get-ReleaseComponent $Component
$version = (Get-ComponentVersions)[$Component]
$symbolPackages = if ($Component -eq 'packages') {
    @('Instella.Core', 'Instella.Sdk', 'Instella.Installer.Runtime', 'Instella.Installer.Testing')
} else { @() }

if (Test-Path $OutputDir) { Remove-Item -Recurse -Force $OutputDir }
New-Item -ItemType Directory -Path $OutputDir -Force | Out-Null
$OutputDir = (Resolve-Path $OutputDir).Path

# ContinuousIntegrationBuild: deterministic PDB paths in the published packages.
$env:CI = 'true'
foreach ($project in $c.Projects) {
    & dotnet pack (Join-Path $script:RepoRoot $project) -c $Configuration -o $OutputDir --nologo -nodeReuse:false
    if ($LASTEXITCODE -ne 0) { throw "dotnet pack $project exited $LASTEXITCODE" }
}

$nupkgs = @(Get-ChildItem $OutputDir -Filter '*.nupkg' -File)
if ($nupkgs.Count -ne $c.Projects.Count) { throw "expected $($c.Projects.Count) packages in $OutputDir, found $($nupkgs.Count)" }
foreach ($nupkg in $nupkgs) {
    $identity = Get-NupkgIdentity $nupkg.FullName
    if (-not $identity) { throw "$($nupkg.Name) has no .nuspec" }
    if ($identity.Version -ne $version) { throw "$($identity.Id) is version $($identity.Version), expected $version ($($c.Property))" }
}
foreach ($id in $symbolPackages) {
    if (-not (Test-Path (Join-Path $OutputDir "$id.$version.snupkg"))) { throw "no symbol package for $id ($id.$version.snupkg)" }
}
Write-Host "$($nupkgs.Count) $Component package(s) at $version in $OutputDir" -ForegroundColor Green
