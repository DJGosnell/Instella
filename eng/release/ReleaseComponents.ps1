# Shared by the eng/release scripts and scripts/release.ps1 (dot-source it). Describes the three
# released components, reads Version.props and the changelogs, and maps changed paths to
# components. docs/releasing.md describes the flow.

Set-StrictMode -Version Latest

$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path

# Paths are repository-relative with forward slashes; a pattern ending in /** matches the folder.
# A change to src/Instella.Core counts for all three: the CLI and the server compile it.
$script:ReleaseComponents = [ordered]@{
    packages = [pscustomobject]@{
        Name        = 'packages'
        Title       = 'Instella packages'
        Property    = 'InstellaPackagesVersion'
        Changelog   = 'CHANGELOG.md'
        Projects    = @('src/Instella.Core', 'src/Instella.Sdk', 'src/Instella.Installer.Runtime',
                        'src/Instella.Installer.Build', 'src/Instella.Installer.Testing')
        Paths       = @('src/Instella.Core/**', 'src/Instella.Sdk/**', 'src/Instella.Installer.Runtime/**',
                        'src/Instella.Installer.Build/**', 'src/Instella.Installer.Testing/**', 'assets/**',
                        'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props',
                        'global.json', 'README.md')
    }
    cli = [pscustomobject]@{
        Name        = 'cli'
        Title       = 'Instella CLI'
        Property    = 'InstellaCliVersion'
        Changelog   = 'src/Instella.CLI/CHANGELOG.md'
        Projects    = @('src/Instella.CLI')
        Paths       = @('src/Instella.CLI/**', 'src/Instella.Core/**', 'assets/**',
                        'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json')
    }
    server = [pscustomobject]@{
        Name        = 'server'
        Title       = 'Instella server'
        Property    = 'InstellaServerVersion'
        Changelog   = 'src/Instella.Server/CHANGELOG.md'
        Projects    = @('src/Instella.Server')
        Paths       = @('src/Instella.Server/**', 'src/Instella.Core/**', 'deploy/**', 'scripts/build.ps1', 'scripts/deploy.sh',
                        'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json')
    }
}

# Never a release on their own: the changelogs, notes for agents, and Version.props itself.
$script:IgnoredPaths = @('CHANGELOG.md', '*/CHANGELOG.md', 'llm.md', '*/llm.md', 'Version.props')

function Get-ReleaseComponent([Parameter(Mandatory)][string]$Name) {
    if (-not $script:ReleaseComponents.Contains($Name)) {
        throw "unknown component '$Name' (expected $($script:ReleaseComponents.Keys -join ', '))"
    }
    $script:ReleaseComponents[$Name]
}

# The component versions from Version.props text (the working tree's, or a commit's via git show).
function Get-ComponentVersions([string]$PropsText) {
    if (-not $PropsText) { $PropsText = Get-Content -Raw (Join-Path $script:RepoRoot 'Version.props') }
    $xml = [xml]$PropsText
    $versions = [ordered]@{}
    foreach ($c in $script:ReleaseComponents.Values) {
        $node = $xml.SelectSingleNode("/Project/PropertyGroup/$($c.Property)")
        if (-not $node -or -not $node.InnerText.Trim()) { throw "Version.props has no $($c.Property)" }
        $v = $node.InnerText.Trim()
        if ($v -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$') {
            throw "$($c.Property) '$v' is not a SemVer version (0.2.0 or 0.2.0-rc.1)"
        }
        $versions[$c.Name] = $v
    }
    $versions
}

function Get-ComponentTag([string]$Component, [string]$Version) { "$Component-v$Version" }

# A missing tag leaves git's exit code 1 in $LASTEXITCODE; it is reset, or a workflow step
# (pwsh exits with $LASTEXITCODE) would fail after a successful script.
function Test-GitTag([Parameter(Mandatory)][string]$Tag) {
    $null = git -C $script:RepoRoot rev-parse -q --verify "refs/tags/$Tag" 2>$null
    $exists = $LASTEXITCODE -eq 0
    $global:LASTEXITCODE = 0
    $exists
}

function Test-PathMatches([string]$Path, [string]$Pattern) {
    if ($Pattern.EndsWith('/**')) { return $Path.StartsWith($Pattern.Substring(0, $Pattern.Length - 2), [StringComparison]::Ordinal) }
    return $Path -like $Pattern
}

# The components a changed path belongs to (none for tests, docs, samples, workflows, ...).
function Get-ComponentsForPath([Parameter(Mandatory)][string]$Path) {
    $p = $Path.Replace('\', '/')
    if ($p.StartsWith('./')) { $p = $p.Substring(2) }
    foreach ($ignored in $script:IgnoredPaths) { if ($p -like $ignored) { return @() } }
    @($script:ReleaseComponents.Values | Where-Object { $c = $_; @($c.Paths | Where-Object { Test-PathMatches $p $_ }).Count -gt 0 } |
        ForEach-Object Name)
}

# The body of a changelog's "## [<version>]" section, or $null when there is none. Headings carry
# no date ("## [0.2.0]"): the tag's commit records when it was released. Heading returns the line;
# Plain is false when anything follows the version (a date, for example).
function Get-ChangelogSection {
    param([Parameter(Mandatory)][string]$Path, [Parameter(Mandatory)][string]$Version)
    if (-not (Test-Path $Path)) { return $null }
    $lines = @(Get-Content $Path)
    $escaped = [regex]::Escape($Version)
    $start = -1
    for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match "^## \[$escaped\]") { $start = $i; break } }
    if ($start -lt 0) { return $null }
    $end = $lines.Count
    for ($i = $start + 1; $i -lt $lines.Count; $i++) {
        # The next version's section, or the link definitions at the end of the file.
        if ($lines[$i] -match '^## \[' -or $lines[$i] -match '^\[[^\]]+\]: ') { $end = $i; break }
    }
    $body = if ($end -gt $start + 1) { ($lines[($start + 1)..($end - 1)] -join "`n").Trim() } else { '' }
    [pscustomobject]@{
        Heading = $lines[$start]
        Plain   = $lines[$start] -match "^## \[$escaped\]\s*$"
        Body    = $body
    }
}

# The release notes of a component's version; throws when the section is missing or empty, or its
# heading carries anything after the version (release notes carry no dates). Every release page is this text.
function Get-ReleaseNotes {
    param([Parameter(Mandatory)][string]$Component, [Parameter(Mandatory)][string]$Version)
    $c = Get-ReleaseComponent $Component
    $file = Join-Path $script:RepoRoot $c.Changelog
    $section = Get-ChangelogSection -Path $file -Version $Version
    if (-not $section) { throw "$($c.Changelog) has no '## [$Version]' section; add the release notes before releasing $Component $Version" }
    if (-not $section.Body) { throw "the '## [$Version]' section of $($c.Changelog) is empty" }
    if (-not $section.Plain) {
        throw "the $($c.Changelog) heading must be '## [$Version]' with no date, found '$($section.Heading)'"
    }
    $section.Body
}

# Writes key=value lines to GITHUB_OUTPUT when running in a workflow.
function Write-GitHubOutput([string[]]$Lines) {
    if ($env:GITHUB_OUTPUT) { Add-Content -Path $env:GITHUB_OUTPUT -Value $Lines -Encoding utf8 }
}

function Write-StepSummary([string[]]$Lines) {
    if ($env:GITHUB_STEP_SUMMARY) { Add-Content -Path $env:GITHUB_STEP_SUMMARY -Value $Lines -Encoding utf8 }
}

# The id and version recorded in a .nupkg's .nuspec.
function Get-NupkgIdentity([string]$Path) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [System.IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $entry = $zip.Entries | Where-Object { $_.FullName -notmatch '/' -and $_.Name -like '*.nuspec' } | Select-Object -First 1
        if (-not $entry) { return $null }
        $reader = [System.IO.StreamReader]::new($entry.Open())
        try { $xml = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
        $ns = [System.Xml.XmlNamespaceManager]::new($xml.NameTable)
        $ns.AddNamespace('n', $xml.DocumentElement.NamespaceURI)
        [pscustomobject]@{
            Id      = $xml.SelectSingleNode('/n:package/n:metadata/n:id', $ns).InnerText
            Version = $xml.SelectSingleNode('/n:package/n:metadata/n:version', $ns).InnerText
        }
    }
    finally { $zip.Dispose() }
}
