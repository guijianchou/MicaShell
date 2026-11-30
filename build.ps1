param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Publish,
    [switch]$Launch
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $project = Join-Path $PSScriptRoot 'src\TerminalSsh.App\TerminalSsh.App.csproj'
    $output = Join-Path $PSScriptRoot "x64\$Configuration"
    if ($Publish) {
        if (Test-Path -LiteralPath $output) { Remove-Item -LiteralPath $output -Recurse -Force }
        & dotnet publish $project -c $Configuration -p:Platform=x64 -p:OutputPath="obj\publish-build\$Configuration\" --self-contained true -o $output
    } else {
        & dotnet build $project -c $Configuration -p:Platform=x64
    }
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
    if ($Publish) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination (Join-Path $output 'README.md')
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'CHANGELOG.md') -Destination (Join-Path $output 'CHANGELOG.md')
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'VALIDATION.md') -Destination (Join-Path $output 'VALIDATION.md')
    }
    $executable = Join-Path $output 'MicaShell.exe'
    Write-Output "Executable: $executable"
    if ($Launch) { Start-Process -FilePath $executable }
} finally { Pop-Location }
