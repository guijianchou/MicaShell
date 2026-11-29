$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root 'artifacts\TerminalSsh-win-x64'
foreach ($asset in @('TerminalSsh.exe', 'TerminalSsh.pri', 'App.xbf', 'MainWindow.xbf', 'coreclr.dll', 'Microsoft.UI.Xaml.dll', 'Assets\icon.ico', 'Terminal\index.html', 'Terminal\vendor\xterm.js')) {
    if (!(Test-Path -LiteralPath (Join-Path $output $asset))) { throw "Missing published asset: $asset" }
}
$info = [Diagnostics.ProcessStartInfo]::new()
$info.FileName = Join-Path $output 'TerminalSsh.exe'
$info.UseShellExecute = $false
$isolatedData = Join-Path $root ('artifacts\publish-smoke-' + [guid]::NewGuid().ToString('N'))
$info.ArgumentList.Add('--data-dir')
$info.ArgumentList.Add($isolatedData)
$info.Environment['DOTNET_DbgEnableMiniDump'] = '0'
$info.Environment['COMPlus_DbgEnableMiniDump'] = '0'
$process = [Diagnostics.Process]::Start($info)
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    do {
        Start-Sleep -Milliseconds 250
        $process.Refresh()
        if ($process.HasExited) { throw "Published app exited during startup: $($process.ExitCode)" }
    } while ($process.MainWindowHandle -eq 0 -and [DateTime]::UtcNow -lt $deadline)
    if ($process.MainWindowHandle -eq 0) { throw 'Published app did not create a native window' }
    Start-Sleep -Seconds 3
    $process.Refresh()
    if ($process.HasExited -or !$process.Responding -or $process.MainWindowTitle -notlike '*SSH Workspace*') { throw 'Published app did not remain responsive with its workspace window' }
    [pscustomobject]@{ Passed = $true; Title = $process.MainWindowTitle; Executable = $info.FileName; Version = (Get-Item $info.FileName).VersionInfo.ProductVersion } | ConvertTo-Json | Tee-Object -FilePath (Join-Path $root 'artifacts\publish-result.json')
} finally {
    if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit(5000) | Out-Null }
    $process.Dispose()
}
