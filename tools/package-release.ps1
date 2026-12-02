#requires -Version 7.0
<#
.SYNOPSIS
Packages an existing self-contained publish without building, launching, or changing it.
.DESCRIPTION
User data, local configuration, logs, caches and test inputs cause a hard failure.
PDB symbols and development review/validation documents are explicitly excluded.
All other supported publish assets are retained; the archive has no wrapper folder.
Outputs are restricted to this repository's ignored artifacts directory.
#>
[CmdletBinding()]
param(
    [string]$SourceDirectory,
    [string]$OutputDirectory,
    [string]$ExpectedVersion
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = [IO.Path]::GetFullPath((Split-Path $PSScriptRoot -Parent))
$artifactsRoot = [IO.Path]::GetFullPath((Join-Path $root 'artifacts'))
if (!$SourceDirectory) { $SourceDirectory = Join-Path $root 'x64\Release' }
if (!$OutputDirectory) { $OutputDirectory = Join-Path $artifactsRoot 'release' }
$source = [IO.Path]::GetFullPath($SourceDirectory, $root).TrimEnd([IO.Path]::DirectorySeparatorChar)
$output = [IO.Path]::GetFullPath($OutputDirectory, $root).TrimEnd([IO.Path]::DirectorySeparatorChar)

function Test-WithinPath([string]$Path, [string]$Parent) {
    return $Path.Equals($Parent, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($Parent.TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar,
            [StringComparison]::OrdinalIgnoreCase)
}

function Assert-NoReparseAncestors([string]$Path) {
    for ($current = $Path; $current; $current = [IO.Path]::GetDirectoryName($current)) {
        if ((Test-Path -LiteralPath $current) -and
            ((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing a symbolic link or junction in the packaging path: $current"
        }
    }
}

if (!(Test-WithinPath $output $artifactsRoot)) { throw 'Release outputs must stay inside this repository''s artifacts directory.' }
if ((Test-WithinPath $output $source) -or (Test-WithinPath $source $output)) {
    throw 'The publish source and release output directories must not overlap.'
}
if (!(Test-Path -LiteralPath $source -PathType Container)) { throw "Publish directory not found: $source" }
Assert-NoReparseAncestors $source
Assert-NoReparseAncestors $output

$projectPath = Join-Path $root 'src\TerminalSsh.App\TerminalSsh.App.csproj'
[xml]$project = [IO.File]::ReadAllText($projectPath)
$versions = @($project.SelectNodes('/Project/PropertyGroup/Version') | ForEach-Object { $_.InnerText.Trim() } | Select-Object -Unique)
if ($versions.Count -ne 1 -or $versions[0] -notmatch '^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$') {
    throw 'The application project must contain one literal semantic Version.'
}
$version = $versions[0]
if ($ExpectedVersion -and $ExpectedVersion.TrimStart('v') -cne $version) {
    throw "Requested version '$ExpectedVersion' does not match project version '$version'."
}

$changelogPath = Join-Path $root 'CHANGELOG.md'
$changelog = [IO.File]::ReadAllText($changelogPath)
$heading = [regex]::Match($changelog, '(?m)^##\s+(?:\[)?' + [regex]::Escape($version) + '(?:\])?(?=\s|$)[^\r\n]*')
if (!$heading.Success) { throw "CHANGELOG.md has no release section for version $version." }
$remaining = $changelog.Substring($heading.Index + $heading.Length)
$nextHeading = [regex]::Match($remaining, '(?m)^##\s+')
$section = if ($nextHeading.Success) { $remaining.Substring(0, $nextHeading.Index) } else { $remaining }
if ([string]::IsNullOrWhiteSpace($section)) { throw "The changelog section for $version is empty." }
$notes = '# MicaShell ' + $version + "`n`n" + $section.Trim() + "`n"

$required = @(
    'MicaShell.exe', 'MicaShell.dll', 'TerminalSsh.Core.dll', 'MicaShell.deps.json', 'MicaShell.runtimeconfig.json',
    'MicaShell.pri', 'App.xbf', 'MainWindow.xbf', 'Themes/WorkspaceResources.xbf', 'Themes/SettingsControlResources.xbf',
    'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll',
    'Microsoft.UI.Xaml.dll', 'Microsoft.WindowsAppRuntime.dll', 'Microsoft.Web.WebView2.Core.dll', 'WebView2Loader.dll',
    'Renci.SshNet.dll', 'Assets/icon.ico', 'Assets/logo.png',
    'Terminal/index.html', 'Terminal/terminal.js', 'Terminal/terminal.css',
    'Terminal/vendor/xterm.js', 'Terminal/vendor/xterm.css', 'Terminal/vendor/addon-fit.js',
    'Terminal/THIRD-PARTY-NOTICES.md', 'Terminal/vendor/xterm.LICENSE', 'Terminal/vendor/addon-fit.LICENSE',
    'README.md', 'README.zh-CN.md', 'CHANGELOG.md'
)
# A full publish includes satellite resources; arbitrary extra directories are
# not a substitute for reviewing files placed beside a user's executable.
$payload = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
$excluded = [Collections.Generic.List[string]]::new()
$forbiddenDirectories = '^(?:Data|config|profiles?|logs?|cache|WebView2Cache|tests?|fixtures?|TestResults|\.venv|\.runs|__pycache__|node_modules|bin|obj|\.git|\.vs|\.vault-rotation|\.profile-transaction)$'
$forbiddenFiles = '^(?:portable\.flag|connections\.json|known-hosts\.json|credentials\.vault|vault-key\.json|preferences\.json|appsettings(?:\.[^.]+)?\.json|server\.json|client_key(?:_encrypted)?|rejected_client_key|\.env(?:\..*)?)$'

# Walk manually so a junction is rejected before any child content is followed.
$pending = [Collections.Generic.Stack[string]]::new()
$pending.Push($source)
while ($pending.Count) {
    foreach ($item in Get-ChildItem -LiteralPath $pending.Pop() -Force) {
        $relative = [IO.Path]::GetRelativePath($source, $item.FullName).Replace('\', '/')
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Publish input contains a symbolic link or junction: $relative" }
        if ($item.PSIsContainer) {
            if ($item.Name -match $forbiddenDirectories -or $item.Name -match '(?:\.WebView2|\.logs)$') {
                throw "Publish input contains user data, cache, or test directory '$relative'. Use a clean publish directory."
            }
            if (!$relative.Contains('/') -and $item.Name -notin @('Assets', 'Terminal', 'Themes', 'Microsoft.UI.Xaml', 'runtimes') -and
                $item.Name -notmatch '^[a-z]{2,3}(?:-[a-z0-9]{2,8}){1,2}$') {
                throw "Unrecognized top-level publish directory '$relative'. Review it before allowing it into a public release."
            }
            $pending.Push($item.FullName)
            continue
        }
        if ($item.Name -match $forbiddenFiles -or $item.Extension -match '^\.(?:log|logs|dmp|vault|pem|key|pfx|p12|py|pyc|cs|csproj|ps1|trx|tmp|partial|user|suo)$' -or
            $item.Name -match '(?:TestHost|testhost|xunit|SshSmoke|SettingsSmoke|fixture)') {
            throw "Publish input contains private, diagnostic, or test file '$relative'. Use a clean publish directory."
        }
        if ($item.Extension -ieq '.pdb' -or $relative -in @('REVIEW.md', 'VALIDATION.md')) {
            $excluded.Add($relative)
            continue
        }
        $supported = $item.Extension -match '^\.(?:dll|exe|pri|xbf|winmd|mui|png|ico|svg|md|html|css|js|LICENSE)$' -or
            $relative -match '^(?:MicaShell\.(?:deps|runtimeconfig)|workloads(?:\.[A-Za-z0-9_-]+)?)\.json$' -or
            $item.Name -match '^(?:LICENSE|NOTICE|THIRD-PARTY-NOTICES)(?:\.[A-Za-z0-9_-]+)?(?:\.txt)?$'
        if (!$supported) { throw "Unrecognized publish file '$relative'. Review it before allowing it into a public release." }
        $payload.Add($relative, $item.FullName)
    }
}

# Ship current bilingual instructions, even if an older publish copied older docs.
foreach ($document in @('README.md', 'README.zh-CN.md', 'CHANGELOG.md')) {
    $documentPath = Join-Path $root $document
    if (!(Test-Path -LiteralPath $documentPath -PathType Leaf)) { throw "Missing release document: $document" }
    $payload[$document] = $documentPath
}
foreach ($asset in $required) {
    if (!$payload.ContainsKey($asset) -or (Get-Item -LiteralPath $payload[$asset]).Length -eq 0) { throw "Missing or empty required publish asset: $asset" }
}
$runtimeConfig = [IO.File]::ReadAllText($payload['MicaShell.runtimeconfig.json']) | ConvertFrom-Json
if (!$runtimeConfig.runtimeOptions.PSObject.Properties['includedFrameworks']) {
    throw 'Release packaging requires a self-contained publish (runtimeOptions.includedFrameworks is missing).'
}
$binaryVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($payload['MicaShell.exe']).ProductVersion
if (!$binaryVersion -or ($binaryVersion -split '\+', 2)[0] -cne $version) {
    throw "Published executable version '$binaryVersion' does not match project version '$version'."
}
$dependencies = [IO.File]::ReadAllText($payload['MicaShell.deps.json']) | ConvertFrom-Json -AsHashtable
$runtimeTarget = $dependencies.runtimeTarget.name
if (!$runtimeTarget.EndsWith('/win-x64', [StringComparison]::Ordinal) -or !$dependencies.targets.ContainsKey($runtimeTarget) -or
    !$dependencies.targets[$runtimeTarget].ContainsKey("MicaShell/$version")) {
    throw 'The published dependency manifest does not identify this project version for win-x64.'
}
foreach ($package in $dependencies.targets[$runtimeTarget].Values) {
    foreach ($kind in @('runtime', 'native', 'resources', 'runtimeTargets')) {
        if (!$package.ContainsKey($kind)) { continue }
        foreach ($asset in $package[$kind].Keys) {
            if ([IO.Path]::GetFileName($asset) -eq '_._') { continue }
            $publishedAsset = $asset.Replace('\', '/')
            # NuGet runtime/native keys retain their package-relative paths in
            # deps.json even though publish flattens those files beside the EXE.
            if ($kind -ne 'resources' -and !$payload.ContainsKey($publishedAsset)) {
                $publishedAsset = [IO.Path]::GetFileName($publishedAsset)
            }
            if (!$payload.ContainsKey($publishedAsset)) {
                throw "The published dependency manifest requires a missing archive asset: $publishedAsset"
            }
        }
    }
}

[IO.Directory]::CreateDirectory($output) | Out-Null
$staging = Join-Path $output ('.package-' + [guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($staging) | Out-Null
$archiveName = "MicaShell-$version-win-x64.zip"
$archivePath = Join-Path $output $archiveName
$checksumPath = Join-Path $output 'SHA256SUMS.txt'
$notesPath = Join-Path $output 'release-notes.md'
$temporaryArchive = Join-Path $staging $archiveName
$expectedHashes = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
$promoted = [Collections.Generic.List[string]]::new()
$backups = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
$preserveStaging = $false
try {
    $zip = [IO.Compression.ZipFile]::Open($temporaryArchive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in @($payload.Keys | Sort-Object -CaseSensitive)) {
            $entry = $zip.CreateEntry($name, [IO.Compression.CompressionLevel]::Optimal)
            $modified = [IO.File]::GetLastWriteTimeUtc($payload[$name])
            if ($modified.Year -ge 1980 -and $modified.Year -le 2107) { $entry.LastWriteTime = [DateTimeOffset]::new($modified) }
            $input = [IO.File]::Open($payload[$name], [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
            try {
                $expectedHashes.Add($name, [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($input)))
                $input.Position = 0
                $entryStream = $entry.Open()
                try { $input.CopyTo($entryStream) } finally { $entryStream.Dispose() }
            } finally { $input.Dispose() }
        }
    } finally { $zip.Dispose() }

    # Read and hash every compressed entry before publishing the archive.
    $zip = [IO.Compression.ZipFile]::OpenRead($temporaryArchive)
    try {
        if ($zip.Entries.Count -ne $payload.Count) { throw 'Archive entry count differs from the inspected publish payload.' }
        foreach ($entry in $zip.Entries) {
            if (!$expectedHashes.ContainsKey($entry.FullName)) { throw "Unexpected archive entry: $($entry.FullName)" }
            $entryStream = $entry.Open()
            try { $actualHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($entryStream)) }
            finally { $entryStream.Dispose() }
            if ($actualHash -cne $expectedHashes[$entry.FullName]) { throw "Archive content verification failed: $($entry.FullName)" }
        }
        foreach ($asset in $required) {
            if (!$zip.GetEntry($asset) -and !($zip.Entries | Where-Object { $_.FullName -ieq $asset })) {
                throw "Required asset absent from archive: $asset"
            }
        }
    } finally { $zip.Dispose() }

    $sha256 = (Get-FileHash -LiteralPath $temporaryArchive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText((Join-Path $staging 'SHA256SUMS.txt'), "$sha256  $archiveName`n", [Text.UTF8Encoding]::new($false))
    [IO.File]::WriteAllText((Join-Path $staging 'release-notes.md'), $notes, [Text.UTF8Encoding]::new($false))
    foreach ($destination in @($notesPath, $checksumPath, $archivePath)) {
        if (Test-Path -LiteralPath $destination) {
            $existing = Get-Item -LiteralPath $destination -Force
            if ($existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Release destination must be an ordinary file: $destination" }
            $backup = Join-Path $staging ('backup-' + $existing.Name)
            [IO.File]::Copy($destination, $backup)
            $backups.Add($destination, $backup)
        }
    }
    foreach ($destination in @($notesPath, $checksumPath, $archivePath)) {
        [IO.File]::Move((Join-Path $staging ([IO.Path]::GetFileName($destination))), $destination, $true)
        $promoted.Add($destination)
    }
    [pscustomobject]@{
        Version = $version; ArchivePath = $archivePath; ChecksumPath = $checksumPath; ReleaseNotesPath = $notesPath
        Sha256 = $sha256; FileCount = $payload.Count; ExcludedFiles = @($excluded | Sort-Object)
    }
} catch {
    $packageError = $_
    try {
        for ($index = $promoted.Count - 1; $index -ge 0; $index--) {
            $destination = $promoted[$index]
            if ($backups.ContainsKey($destination)) { [IO.File]::Move($backups[$destination], $destination, $true) }
            else { [IO.File]::Delete($destination) }
        }
    } catch {
        $preserveStaging = $true
        throw "Release promotion failed and rollback could not finish. Preserve '$staging' for recovery. Package: $packageError Rollback: $_"
    }
    throw $packageError
} finally {
    $resolvedStaging = [IO.Path]::GetFullPath($staging)
    if ([IO.Path]::GetDirectoryName($resolvedStaging) -ne $output -or [IO.Path]::GetFileName($resolvedStaging) -notlike '.package-*') {
        throw 'Refusing cleanup outside this invocation''s release staging directory.'
    }
    if (!$preserveStaging) { Remove-Item -LiteralPath $resolvedStaging -Recurse -Force }
}
