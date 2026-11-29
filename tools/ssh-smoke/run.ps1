param([string]$Python = 'python', [switch]$WorkspaceOnly)
$ErrorActionPreference = 'Stop'
$envPython = Join-Path $PSScriptRoot '.venv\Scripts\python.exe'
if (!(Test-Path -LiteralPath $envPython)) {
    & $Python -m venv (Join-Path $PSScriptRoot '.venv')
    if ($LASTEXITCODE -ne 0) { throw 'Could not create smoke-test Python environment.' }
}
& $envPython -m pip install -r (Join-Path $PSScriptRoot 'requirements.txt') --disable-pip-version-check
if ($LASTEXITCODE -ne 0) { throw 'Could not install SSH test fixture.' }
$previousDumpSetting = $env:DOTNET_DbgEnableMiniDump
$previousComPlusDumpSetting = $env:COMPlus_DbgEnableMiniDump
try {
    # Never inherit a machine/user crash-dump path for these disposable fixtures.
    $env:DOTNET_DbgEnableMiniDump = '0'
    $env:COMPlus_DbgEnableMiniDump = '0'
    $testArguments = @($envPython, $PSScriptRoot)
    if ($WorkspaceOnly) { $testArguments += '--workspace-only' }
    & dotnet run --project (Join-Path $PSScriptRoot 'SshSmoke.csproj') -- @testArguments
    if ($LASTEXITCODE -ne 0) { throw 'SSH smoke tests failed.' }
}
finally {
    $env:DOTNET_DbgEnableMiniDump = $previousDumpSetting
    $env:COMPlus_DbgEnableMiniDump = $previousComPlusDumpSetting
}
