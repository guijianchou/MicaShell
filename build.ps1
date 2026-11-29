param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Publish,
    [switch]$Launch
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $project = Join-Path $PSScriptRoot 'src\TerminalSsh.App\TerminalSsh.App.csproj'
    if ($Publish) {
        $output = Join-Path $PSScriptRoot 'artifacts\TerminalSsh-win-x64'
        & dotnet publish $project -c $Configuration -p:Platform=x64 --self-contained true -o $output
    } else {
        & dotnet build $project -c $Configuration -p:Platform=x64
        $output = Join-Path $PSScriptRoot "src\TerminalSsh.App\bin\x64\$Configuration\net10.0-windows10.0.26100.0\win-x64"
    }
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
    if ($Publish) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination (Join-Path $output 'README.md')
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'VALIDATION.md') -Destination (Join-Path $output 'VALIDATION.md')
    }
    $executable = Join-Path $output 'TerminalSsh.exe'
    Write-Output "Executable: $executable"
    if ($Launch) { Start-Process -FilePath $executable }
} finally { Pop-Location }
