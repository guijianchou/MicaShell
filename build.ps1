param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$Publish,
    [switch]$Launch
)
$ErrorActionPreference = 'Stop'
$staging = $null
Push-Location $PSScriptRoot
try {
    $project = Join-Path $PSScriptRoot 'src\TerminalSsh.App\TerminalSsh.App.csproj'
    $output = Join-Path $PSScriptRoot "x64\$Configuration"
    if ($Publish) {
        $runId = [guid]::NewGuid().ToString('N')
        $staging = Join-Path $PSScriptRoot "x64\.publish-$Configuration-$runId"
        New-Item -ItemType Directory -Path $staging -Force | Out-Null
        & dotnet publish $project -c $Configuration -p:Platform=x64 -p:OutputPath="obj\publish-build\$Configuration\" --self-contained true -o $staging
    } else {
        & dotnet build $project -c $Configuration -p:Platform=x64
    }
    if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
    if ($Publish) {
        foreach ($document in @('README.md', 'README.zh-CN.md', 'CHANGELOG.md', 'VALIDATION.md', 'REVIEW.md')) {
            Copy-Item -LiteralPath (Join-Path $PSScriptRoot $document) -Destination (Join-Path $staging $document)
        }
        if (!(Test-Path -LiteralPath (Join-Path $staging 'MicaShell.exe') -PathType Leaf)) {
            throw 'Publish did not produce MicaShell.exe. The previous output was preserved.'
        }
        foreach ($name in @('Data', 'portable.flag')) {
            if (Test-Path -LiteralPath (Join-Path $staging $name)) {
                throw "Publish unexpectedly contains reserved portable workspace path '$name'. The previous output was preserved."
            }
        }

        # Publish completely before replacing the previous build. Portable profiles
        # live beside the executable and must survive both successful and failed builds.
        $backup = Join-Path $PSScriptRoot "x64\.previous-$Configuration-$runId"
        $backupCreated = $false
        $promoted = $false
        $preserved = [Collections.Generic.List[string]]::new()
        try {
            if (Test-Path -LiteralPath $output) {
                [IO.Directory]::Move($output, $backup)
                $backupCreated = $true
            }
            [IO.Directory]::Move($staging, $output)
            $promoted = $true
            foreach ($name in @('Data', 'portable.flag')) {
                $source = Join-Path $backup $name
                if ($backupCreated -and (Test-Path -LiteralPath $source)) {
                    Move-Item -LiteralPath $source -Destination (Join-Path $output $name)
                    $preserved.Add($name)
                }
            }
        } catch {
            $publishError = $_
            try {
                foreach ($name in $preserved) {
                    Move-Item -LiteralPath (Join-Path $output $name) -Destination (Join-Path $backup $name)
                }
                if ($promoted) {
                    [IO.Directory]::Move($output, (Join-Path $PSScriptRoot "x64\.failed-$Configuration-$runId"))
                }
                if ($backupCreated) { [IO.Directory]::Move($backup, $output) }
            } catch {
                throw "Publish failed and automatic rollback could not finish. Preserve '$output' and '$backup' for recovery. $publishError Rollback: $_"
            }
            throw $publishError
        }
        if ($backupCreated) { Write-Output "Previous output retained: $backup" }
    }
    $executable = Join-Path $output 'MicaShell.exe'
    Write-Output "Executable: $executable"
    if ($Launch) { Start-Process -FilePath $executable }
} finally {
    if ($null -ne $staging -and (Test-Path -LiteralPath $staging)) {
        # Only this invocation's UUID staging folder may be removed.
        $outputRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot 'x64'))
        $resolvedStaging = [IO.Path]::GetFullPath($staging)
        if ([IO.Path]::GetDirectoryName($resolvedStaging) -ne $outputRoot -or
            [IO.Path]::GetFileName($resolvedStaging) -notlike ".publish-$Configuration-*") {
            throw 'Refusing to remove a staging directory outside the build output root.'
        }
        Remove-Item -LiteralPath $resolvedStaging -Recurse -Force
    }
    Pop-Location
}
