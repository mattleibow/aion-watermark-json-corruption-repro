[CmdletBinding()]
param(
    [ValidateSet('Both', 'Bug', 'Fix')]
    [string]$Mode = 'Both',
    [switch]$Live
)

$ErrorActionPreference = 'Stop'
$nupkgPath = Join-Path $PSScriptRoot 'nuget-local\AionInstructPreview.Text.Framework.1.1.1.nupkg'
if (-not (Test-Path -LiteralPath $nupkgPath)) {
    New-Item -ItemType Directory -Force -Path (Split-Path $nupkgPath -Parent) | Out-Null
    $url = 'https://github.com/microsoft/Aion-Instruct-Preview-Sample/releases/download/v1.1.0.2/AionInstructPreview.Text.Framework.1.1.1.nupkg'
    Write-Host "[setup] Downloading signed AionInstructPreview.Text.Framework.1.1.1.nupkg..." -ForegroundColor Cyan
    Invoke-WebRequest -Uri $url -OutFile $nupkgPath
    & dotnet nuget verify $nupkgPath --all --certificate-fingerprint '9A1B131BEE0605433056A4EA3815478A8E177961A968C6C0027C1093D1FEB630'
    if ($LASTEXITCODE -ne 0) { throw "NuGet signature verification failed" }
}

$arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'ARM64' } else { 'x64' }
$rid = if ($arch -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }

dotnet build (Join-Path $PSScriptRoot 'AionWatermarkJsonCorruptionRepro.csproj') -c Release -p:Platform=$arch
if ($LASTEXITCODE -ne 0) { throw 'dotnet build failed' }

$exe = Join-Path $PSScriptRoot "bin\$arch\Release\net9.0-windows10.0.26100.0\$rid\AionWatermarkJsonCorruptionRepro.exe"
$extra = if ($Live) { @('--live') } else { @() }
& $exe --mode $Mode.ToLowerInvariant() @extra
exit $LASTEXITCODE
