$ErrorActionPreference = 'Stop'
$previousDotnetDump = $env:DOTNET_DbgEnableMiniDump
$previousComPlusDump = $env:COMPlus_DbgEnableMiniDump
try {
    $env:DOTNET_DbgEnableMiniDump = '0'
    $env:COMPlus_DbgEnableMiniDump = '0'
    & dotnet run --project (Join-Path $PSScriptRoot 'SettingsSmoke.csproj')
    if ($LASTEXITCODE -ne 0) { throw 'Settings infrastructure smoke tests failed.' }
}
finally {
    $env:DOTNET_DbgEnableMiniDump = $previousDotnetDump
    $env:COMPlus_DbgEnableMiniDump = $previousComPlusDump
}
