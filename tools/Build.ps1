param(
    [string]$Dotnet,
    [switch]$Publish
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
if (-not $Dotnet) {
    $candidate = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($candidate -and (& $candidate.Source --list-sdks)) { $Dotnet = $candidate.Source }
    else {
        $privateSdk = Join-Path $env:USERPROFILE '.codex\tools\dotnet10-sdk\dotnet.exe'
        if (Test-Path -LiteralPath $privateSdk) { $Dotnet = $privateSdk }
        else { throw '需要.NET 10 SDK；安装后重新运行，或用 -Dotnet 指定dotnet.exe。' }
    }
}
Push-Location $projectRoot
try {
    & $Dotnet build DepthControl.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    & $Dotnet test tests/DepthControl.Tests/DepthControl.Tests.csproj -c Release --no-build --nologo --logger 'trx;LogFileName=all-tests.trx' --results-directory artifacts/test-results
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
    & $Dotnet src/DepthControl.Desktop/bin/Release/net10.0-windows/DepthControl.dll --simulate --profile artifacts/build-smoke-profile --smoke-test artifacts/ui-smoke
    if ($LASTEXITCODE -ne 0) { throw 'UI smoke test failed; see artifacts/ui-smoke/result.json' }
    if ($Publish) {
        $outputDirectory = Join-Path $projectRoot 'artifacts\publish\win-x64'
        & $Dotnet publish src/DepthControl.Desktop/DepthControl.Desktop.csproj -c Release -r win-x64 --self-contained true -o $outputDirectory --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
        & $Dotnet publish src/DepthControl.Diagnostics/DepthControl.Diagnostics.csproj -c Release -r win-x64 --self-contained true -o $outputDirectory --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Diagnostics publish failed' }
        & $Dotnet publish src/DepthControl.MotorBench/DepthControl.MotorBench.csproj -c Release -r win-x64 --self-contained true -o $outputDirectory --nologo
        if ($LASTEXITCODE -ne 0) { throw 'Motor bench publish failed' }
        Copy-Item -LiteralPath (Join-Path $projectRoot 'README.md') -Destination $outputDirectory
        Copy-Item -LiteralPath (Join-Path $projectRoot 'docs') -Destination $outputDirectory -Recurse -Force
        if (Test-Path -LiteralPath (Join-Path $projectRoot 'prerequisites')) {
            Copy-Item -LiteralPath (Join-Path $projectRoot 'prerequisites') -Destination $outputDirectory -Recurse -Force
        }
        $packagePath = Join-Path $projectRoot 'artifacts\DepthControl-win-x64.zip'
        Compress-Archive -Path (Join-Path $outputDirectory '*') -DestinationPath $packagePath -Force
        Get-FileHash -LiteralPath $packagePath -Algorithm SHA256
    }
}
finally { Pop-Location }
