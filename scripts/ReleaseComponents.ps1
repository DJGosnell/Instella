# Shared by the release scripts in scripts/ and scripts/release.ps1 (dot-source it). Describes the three
# released components, reads Version.props and the release notes (docs/releases/<component>/), and
# maps changed paths to components. docs/releasing.md describes the flow; docs/releases/README.md how
# to write the notes.

Set-StrictMode -Version Latest

$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path

# Paths are repository-relative with forward slashes; a pattern ending in /** matches the folder.
# A change to src/Instella.Core counts for all three: the CLI and the server compile it.
$script:ReleaseComponents = [ordered]@{
    packages = [pscustomobject]@{
        Name        = 'packages'
        Title       = 'Instella packages'
        Property    = 'InstellaPackagesVersion'
        NotesDir    = 'docs/releases/packages'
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
        NotesDir    = 'docs/releases/cli'
        Projects    = @('src/Instella.CLI')
        Paths       = @('src/Instella.CLI/**', 'src/Instella.Core/**', 'assets/**',
                        'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json')
    }
    server = [pscustomobject]@{
        Name        = 'server'
        Title       = 'Instella server'
        Property    = 'InstellaServerVersion'
        NotesDir    = 'docs/releases/server'
        Projects    = @('src/Instella.Server')
        Paths       = @('src/Instella.Server/**', 'src/Instella.Core/**', 'deploy/**', 'scripts/build.ps1', 'scripts/deploy.sh',
                        'Directory.Build.props', 'Directory.Build.targets', 'Directory.Packages.props', 'global.json')
    }
}

# Never a release on their own: notes for agents and Version.props itself. (docs/** matches no component.)
$script:IgnoredPaths = @('llm.md', '*/llm.md', 'Version.props')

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

# The repository-relative paths of a component's release notes: the pending notes (unreleased.md)
# and the notes of one version (<version>.md).
function Get-UnreleasedNotesPath([Parameter(Mandatory)][string]$Component) {
    "$((Get-ReleaseComponent $Component).NotesDir)/unreleased.md"
}

function Get-ReleaseNotesPath([Parameter(Mandatory)][string]$Component, [Parameter(Mandatory)][string]$Version) {
    "$((Get-ReleaseComponent $Component).NotesDir)/$Version.md"
}

# Reads docs/releases/<component>/<version>.md, or returns $null when it does not exist.
#   Text     the whole file, the GitHub release body as it is
#   Title    the H1 text (the first line starting with "# "), or $null; the release page's title
#   Expected the H1 text the release needs: "<component title> <version>"
#   Empty    true when nothing is left after removing headings, HTML comments and blank lines
function Read-ReleaseNotesFile {
    param([Parameter(Mandatory)][string]$Component, [Parameter(Mandatory)][string]$Version)
    $c = Get-ReleaseComponent $Component
    $relative = Get-ReleaseNotesPath $Component $Version
    $path = Join-Path $script:RepoRoot $relative
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
    $text = [System.IO.File]::ReadAllText($path)
    $h1 = [regex]::Match($text, '(?m)^#[ \t]+(.+?)[ \t]*\r?$')
    $content = [regex]::Replace($text, '(?s)<!--.*?-->', '')
    $content = [regex]::Replace($content, '(?m)^#{1,6}[ \t].*$', '')
    [pscustomobject]@{
        Path     = $relative
        Text     = $text
        Title    = if ($h1.Success) { $h1.Groups[1].Value } else { $null }
        Expected = "$($c.Title) $Version"
        Empty    = -not $content.Trim()
    }
}

# The release notes of a component's version: the file and its title. Throws when the file is missing
# or empty, or its H1 is not "<component title> <version>" (for example "# Instella CLI 0.2.0").
# Every release page is this file, word for word.
function Get-ReleaseNotes {
    param([Parameter(Mandatory)][string]$Component, [Parameter(Mandatory)][string]$Version)
    $notes = Read-ReleaseNotesFile -Component $Component -Version $Version
    $relative = Get-ReleaseNotesPath $Component $Version
    if (-not $notes) {
        throw "$relative does not exist; rename $(Get-UnreleasedNotesPath $Component) to it (git mv) before releasing $Component $Version (docs/releases/README.md)"
    }
    if ($notes.Empty) { throw "$relative has no release notes, only headings and comments" }
    if ($notes.Title -ne $notes.Expected) {
        throw "the first heading of $relative must be '# $($notes.Expected)', found $(if ($notes.Title) { "'# $($notes.Title)'" } else { 'none' })"
    }
    $notes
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
