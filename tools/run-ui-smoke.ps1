param(
    [ValidateSet('en-US','zh-CN')][string]$Language = 'en-US',
    [switch]$DiagnosticLogging,
    [ValidateSet('system','noto-sans-sc')][string]$GuiFontFamily = 'system',
    [ValidateSet('full','settings-materials','workspace-mica','private-key-source')][string]$Case = 'full'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$run = Join-Path $root ('artifacts\ui-smoke-' + $Language + '-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $run -Force | Out-Null
$server = $null
$app = $null
try {
    New-Item -ItemType Directory -Path (Join-Path $run 'config') -Force | Out-Null
    @{ Language = $Language; GuiFontFamily = $GuiFontFamily; EnableDiagnosticLogging = [bool]$DiagnosticLogging } | ConvertTo-Json | Set-Content (Join-Path $run 'config\preferences.json') -Encoding utf8
    if ($Case -notin 'settings-materials','workspace-mica') {
        $serverInfo = [Diagnostics.ProcessStartInfo]::new()
        $serverInfo.FileName = Join-Path $root 'tools\ssh-smoke\.venv\Scripts\python.exe'
        $serverInfo.UseShellExecute = $false
        $serverInfo.CreateNoWindow = $true
        $serverInfo.ArgumentList.Add((Join-Path $root 'tools\ssh-smoke\fixture.py'))
        $serverInfo.ArgumentList.Add('--state')
        $serverInfo.ArgumentList.Add((Join-Path $run 'server.json'))
        $server = [Diagnostics.Process]::Start($serverInfo)
        $deadline = [DateTime]::UtcNow.AddSeconds(10)
        while (!(Test-Path (Join-Path $run 'server.json'))) {
            if ($server.HasExited -or [DateTime]::UtcNow -gt $deadline) { throw 'Fixture did not start' }
            Start-Sleep -Milliseconds 100
        }
    }
    $appInfo = [Diagnostics.ProcessStartInfo]::new()
    $appInfo.FileName = Join-Path $root 'x64\Debug\MicaShell.exe'
    $appInfo.UseShellExecute = $false
    $appInfo.ArgumentList.Add('--ui-smoke')
    $appInfo.Environment['TERMINAL_SSH_SMOKE_DIR'] = $run
    $appInfo.Environment['TERMINAL_SSH_SMOKE_LANGUAGE'] = $Language
    if ($PSBoundParameters.ContainsKey('Case')) { $appInfo.Environment['TERMINAL_SSH_SMOKE_CASE'] = $Case }
    $appInfo.Environment['DOTNET_DbgEnableMiniDump'] = '0'
    $appInfo.Environment['COMPlus_DbgEnableMiniDump'] = '0'
    $app = [Diagnostics.Process]::Start($appInfo)
    $deadline = [DateTime]::UtcNow.AddSeconds(180)
    $resultPath = Join-Path $run 'ui-result.json'
    while (!(Test-Path $resultPath)) {
        if ($app.HasExited -or [DateTime]::UtcNow -gt $deadline) {
            if (Test-Path (Join-Path $run 'logs\app.log')) { Get-Content (Join-Path $run 'logs\app.log') }
            if (Test-Path (Join-Path $run 'ui-progress.log')) { Get-Content (Join-Path $run 'ui-progress.log') }
            $appStatus = if ($app.HasExited) { "ExitCode=$($app.ExitCode)" } else { 'Timed out' }
            throw "Native GUI smoke did not finish ($appStatus). Evidence: $run"
        }
        Start-Sleep -Milliseconds 200
    }
    $result = Get-Content $resultPath -Raw | ConvertFrom-Json
    $result | ConvertTo-Json -Depth 4
    Write-Output "Evidence: $resultPath"
    if (!$result.passed) { throw 'Native GUI smoke failed' }
    if (!$app.CloseMainWindow()) { throw 'Could not request graceful application shutdown' }
    if (!$app.WaitForExit(10000)) { throw 'Graceful application shutdown did not finish' }
    if ($app.ExitCode -ne 0) { throw "Graceful application shutdown returned $($app.ExitCode)" }
    $result | Add-Member -NotePropertyName gracefulShutdownPassed -NotePropertyValue $true
    $result | ConvertTo-Json -Depth 4 | Set-Content $resultPath -Encoding utf8
    Write-Output 'Graceful shutdown and instance cleanup passed.'
} finally {
    foreach ($process in @($app, $server)) {
        if ($null -ne $process) {
            if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit(5000) | Out-Null }
            $process.Dispose()
        }
    }
}
