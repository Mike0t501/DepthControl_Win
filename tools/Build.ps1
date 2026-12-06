param(
    [string]$Dotnet,
    [switch]$Publish,
    [string]$VerificationDirectory
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
Push-Location $projectRoot
try {
    if (-not $Dotnet) {
        $candidate = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($candidate) {
            & $candidate.Source --version *> $null
            if ($LASTEXITCODE -eq 0) { $Dotnet = $candidate.Source }
        }
        if (-not $Dotnet) {
            $privateSdk = Join-Path $env:USERPROFILE '.codex\tools\dotnet10-sdk\dotnet.exe'
            if (Test-Path -LiteralPath $privateSdk) { $Dotnet = $privateSdk }
            else { throw '需要 .NET 10 SDK，请安装后重新运行，或用 -Dotnet 指定 dotnet.exe。' }
        }
    }

    [xml]$buildProperties = Get-Content -LiteralPath (Join-Path $projectRoot 'Directory.Build.props') -Raw
    $releaseVersion = [string]$buildProperties.Project.PropertyGroup.Version
    if ($releaseVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'Directory.Build.props 中缺少有效发布版本号。' }
    [xml]$desktopManifest = Get-Content -LiteralPath (Join-Path $projectRoot 'src/DepthControl.Desktop/app.manifest') -Raw
    if ($desktopManifest.assembly.assemblyIdentity.version -ne "$releaseVersion.0") {
        throw '桌面程序清单与 Directory.Build.props 的版本号不一致。'
    }
    $verificationRun = Join-Path $projectRoot "artifacts\verification\$releaseVersion\$(Get-Date -Format 'yyyyMMdd-HHmmss-fff')"
    $testResults = Join-Path $verificationRun 'test-results'
    $smokeResults = Join-Path $verificationRun 'ui-smoke'
    $smokeProfile = Join-Path $verificationRun 'profile'

    & $Dotnet build DepthControl.sln -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
    & $Dotnet test tests/DepthControl.Tests/DepthControl.Tests.csproj -c Release --no-build --nologo --logger 'trx;LogFileName=all-tests.trx' --results-directory $testResults
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed' }
    & $Dotnet src/DepthControl.Desktop/bin/Release/net10.0-windows/DepthControl.dll --simulate --profile $smokeProfile --smoke-test $smokeResults
    if ($LASTEXITCODE -ne 0) { throw "UI smoke test failed. See $smokeResults\result.json" }
    if ($Publish) {
        $packageName = "DepthControl-$releaseVersion-win-x64"
        $outputDirectory = Join-Path $projectRoot "artifacts\$packageName"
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
        $referenceDirectory = Join-Path $projectRoot 'reference'
        if (Test-Path -LiteralPath $referenceDirectory) {
            Copy-Item -LiteralPath $referenceDirectory -Destination $outputDirectory -Recurse -Force
        }
        $verificationOutput = Join-Path $outputDirectory 'verification'
        New-Item -ItemType Directory -Path $verificationOutput -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $testResults 'all-tests.trx') -Destination $verificationOutput
        Copy-Item -LiteralPath $smokeResults -Destination $verificationOutput -Recurse -Force
        if ($VerificationDirectory) {
            $verificationSource = (Resolve-Path -LiteralPath $VerificationDirectory).Path
            Copy-Item -LiteralPath $verificationSource -Destination (Join-Path $verificationOutput 'canboard-research') -Recurse -Force
        }
        $packagePath = Join-Path $projectRoot "artifacts\$packageName.zip"
        Compress-Archive -Path (Join-Path $outputDirectory '*') -DestinationPath $packagePath -Force
        $packageHash = Get-FileHash -LiteralPath $packagePath -Algorithm SHA256
        '{0}  {1}' -f $packageHash.Hash,(Split-Path -Leaf $packagePath) |
            Set-Content -LiteralPath ($packagePath + '.sha256') -Encoding ASCII
        $packageHash
    }
}
finally { Pop-Location }
