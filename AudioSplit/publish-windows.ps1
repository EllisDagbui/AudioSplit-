param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release",
    [string]$OutputDir = ".\publish\$Runtime"
)

$ErrorActionPreference = "Stop"

Write-Host "Publishing AudioSplit ($Configuration | $Runtime | self-contained single-file)..." -ForegroundColor Cyan

dotnet publish "src\AudioSplit\AudioSplit.csproj" `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $OutputDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$exePath = Join-Path $OutputDir "AudioSplit.exe"
Write-Host ""
Write-Host "Done! Standalone executable created at:" -ForegroundColor Green
Write-Host "  $exePath" -ForegroundColor White
