$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root 'x64\Release'
foreach ($asset in @('MicaShell.exe', 'MicaShell.pri', 'App.xbf', 'MainWindow.xbf', 'Themes\WorkspaceResources.xbf', 'Themes\SettingsControlResources.xbf', 'coreclr.dll', 'Microsoft.UI.Xaml.dll', 'Assets\icon.ico', 'Assets\logo.png', 'Terminal\index.html', 'Terminal\vendor\xterm.js')) {
    if (!(Test-Path -LiteralPath (Join-Path $output $asset))) { throw "Missing published asset: $asset" }
}
$info = [Diagnostics.ProcessStartInfo]::new()
$info.FileName = Join-Path $output 'MicaShell.exe'
$info.UseShellExecute = $false
$isolatedData = Join-Path $root ('artifacts\publish-smoke-' + [guid]::NewGuid().ToString('N'))
$info.ArgumentList.Add('--data-dir')
$info.ArgumentList.Add($isolatedData)
$info.Environment['DOTNET_DbgEnableMiniDump'] = '0'
$info.Environment['COMPlus_DbgEnableMiniDump'] = '0'
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class PublishWindowProbe {
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, StringBuilder sb, int max);
    public static string FindWorkspaceTitle(int processId) {
        string found = "";
        EnumWindows((h, _) => {
            GetWindowThreadProcessId(h, out uint pid);
            if (pid == (uint)processId && IsWindowVisible(h)) {
                var cls = new StringBuilder(128);
                GetClassNameW(h, cls, cls.Capacity);
                if (cls.ToString() == "WinUIDesktopWin32WindowClass") {
                    var title = new StringBuilder(256);
                    GetWindowTextW(h, title, title.Capacity);
                    found = title.ToString();
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@
$process = [Diagnostics.Process]::Start($info)
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    $workspaceTitle = ""
    do {
        Start-Sleep -Milliseconds 250
        $process.Refresh()
        if ($process.HasExited) { throw "Published app exited during startup: $($process.ExitCode)" }
        $workspaceTitle = [PublishWindowProbe]::FindWorkspaceTitle($process.Id)
    } while ([string]::IsNullOrEmpty($workspaceTitle) -and [DateTime]::UtcNow -lt $deadline)
    if ([string]::IsNullOrEmpty($workspaceTitle)) { throw 'Published app did not create a native window' }
    Start-Sleep -Seconds 3
    $process.Refresh()
    $workspaceTitle = [PublishWindowProbe]::FindWorkspaceTitle($process.Id)
    if ($process.HasExited -or !$process.Responding -or $workspaceTitle -notlike 'MicaShell*') { throw "Published app did not remain responsive with its workspace window (Title='$workspaceTitle')" }
    [pscustomobject]@{ Passed = $true; Title = $workspaceTitle; Executable = $info.FileName; Version = (Get-Item $info.FileName).VersionInfo.ProductVersion } | ConvertTo-Json | Tee-Object -FilePath (Join-Path $root 'artifacts\publish-result.json')
} finally {
    if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit(5000) | Out-Null }
    $process.Dispose()
}
