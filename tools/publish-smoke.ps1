param([string]$BuildScript)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if ([string]::IsNullOrEmpty($BuildScript)) { $BuildScript = Join-Path $root 'build.ps1' }
$run = Join-Path $root ('artifacts\publish-script-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run -Force | Out-Null
Copy-Item -LiteralPath $BuildScript -Destination (Join-Path $run 'build.ps1')
foreach ($name in @('README.md', 'README.zh-CN.md', 'CHANGELOG.md', 'VALIDATION.md', 'REVIEW.md')) {
    Set-Content -LiteralPath (Join-Path $run $name) -Value 'Fixture documentation' -Encoding utf8
}
$output = Join-Path $run 'x64\Release'
New-Item -ItemType Directory -Path (Join-Path $output 'Data\profiles\default\config') -Force | Out-Null
Set-Content -LiteralPath (Join-Path $output 'MicaShell.exe') -Value 'previous executable' -Encoding utf8
Set-Content -LiteralPath (Join-Path $output 'portable.flag') -Value '' -Encoding utf8
$configPath = Join-Path $output 'Data\profiles\default\config\connections.json'
Set-Content -LiteralPath $configPath -Value 'synthetic encrypted configuration' -Encoding utf8
Set-Content -LiteralPath (Join-Path $output 'custom-user-file.txt') -Value 'user-owned file' -Encoding utf8
$configHash = (Get-FileHash -LiteralPath $configPath).Hash
$previousFixtureMode = Get-Variable -Name MicaShellPublishFixtureMode -Scope Global -ErrorAction SilentlyContinue
$previousFixtureValue = if ($null -ne $previousFixtureMode) { $previousFixtureMode.Value } else { $null }
$global:MicaShellPublishFixtureMode = 'fail'
$passed = [Collections.Generic.List[string]]::new()

# Intercept only this PowerShell scope's dotnet command. No real SDK, release
# output, application process, or user profile is touched by this regression.
function dotnet {
    $arguments = @($args)
    $target = [string]$arguments[([Array]::IndexOf($arguments, '-o') + 1)]
    if ($global:MicaShellPublishFixtureMode -eq 'missing-exe') {
        $global:LASTEXITCODE = 0
        return
    }
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    if ($global:MicaShellPublishFixtureMode -eq 'reserved-data') {
        New-Item -ItemType Directory -Path (Join-Path $target 'Data') -Force | Out-Null
    }
    Set-Content -LiteralPath (Join-Path $target 'MicaShell.exe') -Value 'new executable' -Encoding utf8
    $global:LASTEXITCODE = if ($global:MicaShellPublishFixtureMode -eq 'fail') { 1 } else { 0 }
}
function Move-Item {
    param([string]$LiteralPath, [string]$Destination)
    if ($global:MicaShellPublishFixtureMode -eq 'rollback' -and
        [IO.Path]::GetFileName($LiteralPath) -eq 'portable.flag' -and
        [IO.Path]::GetFileName([IO.Path]::GetDirectoryName($LiteralPath)) -like '.previous-*') {
        $global:MicaShellPublishFixtureMode = 'success'
        throw 'Synthetic file-move failure after portable Data was moved'
    }
    Microsoft.PowerShell.Management\Move-Item -LiteralPath $LiteralPath -Destination $Destination
}
function Check([bool]$condition, [string]$message) {
    if (!$condition) { throw "FAIL $message" }
}
function ExpectFailure {
    $failed = $false
    try { & (Join-Path $run 'build.ps1') -Publish } catch { $failed = $true }
    Check $failed 'A failed publish must report failure'
    Check ((Get-Content -LiteralPath (Join-Path $output 'MicaShell.exe') -Raw).Trim() -eq 'previous executable') 'Previous executable remains available'
    Check ((Get-FileHash -LiteralPath $configPath).Hash -eq $configHash) 'Portable configuration remains unchanged'
    Check (Test-Path -LiteralPath (Join-Path $output 'portable.flag')) 'Portable mode remains enabled'
    Check (@(Get-ChildItem -LiteralPath (Join-Path $run 'x64') -Directory -Filter '.publish-*').Count -eq 0) 'Failed staging is cleaned'
}

try {
    ExpectFailure
    $passed.Add('SDK failure preserves the previous executable and portable workspace')
    $global:MicaShellPublishFixtureMode = 'missing-exe'
    ExpectFailure
    $passed.Add('A successful SDK exit without an executable cannot replace the previous output')
    $global:MicaShellPublishFixtureMode = 'reserved-data'
    ExpectFailure
    $passed.Add('Reserved portable workspace paths in publish inputs are rejected before promotion')
    $global:MicaShellPublishFixtureMode = 'rollback'
    ExpectFailure
    Check ((Get-Content -LiteralPath (Join-Path $output 'custom-user-file.txt') -Raw).Trim() -eq 'user-owned file') 'Rollback restores other original files'
    $passed.Add('A failure after moving portable Data rolls back the executable, marker, and data')
    $global:MicaShellPublishFixtureMode = 'success'
    & (Join-Path $run 'build.ps1') -Publish
    Check ((Get-Content -LiteralPath (Join-Path $output 'MicaShell.exe') -Raw).Trim() -eq 'new executable') 'New executable is promoted'
    Check ((Get-FileHash -LiteralPath $configPath).Hash -eq $configHash) 'Successful publish preserves configuration bytes'
    Check (Test-Path -LiteralPath (Join-Path $output 'portable.flag')) 'Successful publish preserves portable mode'
    $backup = @(Get-ChildItem -LiteralPath (Join-Path $run 'x64') -Directory -Filter '.previous-*')
    Check ($backup.Count -eq 1) 'Previous output is retained for rollback'
    Check ((Get-Content -LiteralPath (Join-Path $backup[0].FullName 'custom-user-file.txt') -Raw).Trim() -eq 'user-owned file') 'Other user files remain in the retained previous output'
    Check (!(Test-Path -LiteralPath (Join-Path $backup[0].FullName 'Data'))) 'Portable data is moved to the active output'
    $passed.Add('Successful publish promotes a clean build, preserves portable data, and retains other old files')

    & (Join-Path $run 'build.ps1') -Publish
    Check ((Get-FileHash -LiteralPath $configPath).Hash -eq $configHash) 'Repeated publish preserves configuration bytes'
    Check (@(Get-ChildItem -LiteralPath (Join-Path $run 'x64') -Directory -Filter '.previous-*').Count -eq 2) 'Repeated publish never deletes earlier retained files'
    $passed.Add('Repeated publish preserves portable data and previous outputs')
    $passed | ForEach-Object { Write-Output "PASS $_" }
    @{ passed = $true; checks = @($passed) } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
    Write-Output "Evidence: $run"
} finally {
    Remove-Item Function:\dotnet
    Remove-Item Function:\Move-Item
    if ($null -eq $previousFixtureMode) { Remove-Variable -Name MicaShellPublishFixtureMode -Scope Global }
    else { $global:MicaShellPublishFixtureMode = $previousFixtureValue }
}
