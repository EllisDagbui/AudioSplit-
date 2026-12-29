param(
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$ReleaseDir = Join-Path $Root "Release"
New-Item -ItemType Directory -Force -Path $ReleaseDir | Out-Null

Write-Host "1/3 Restoring and building AudioSplit ($Configuration)..." -ForegroundColor Cyan
dotnet restore (Join-Path $Root "AudioSplit.sln")
dotnet build (Join-Path $Root "AudioSplit.sln") -c $Configuration --no-restore
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }

Write-Host "2/3 Publishing self-contained single-file executable ($Runtime)..." -ForegroundColor Cyan
dotnet publish (Join-Path $Root "src\AudioSplit\AudioSplit.csproj") `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -o $ReleaseDir

if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

$ExePath = Join-Path $ReleaseDir "AudioSplit.exe"
Write-Host "Standalone executable ready: $ExePath" -ForegroundColor Green

Write-Host "3/3 Looking for Inno Setup 6 (iscc.exe) to build AudioSplit-Setup.exe..." -ForegroundColor Cyan
$Iscc = Get-Command iscc.exe -ErrorAction SilentlyContinue
if (-not $Iscc) {
    $DefaultIscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    if (Test-Path $DefaultIscc) { $Iscc = Get-Item $DefaultIscc }
}

if ($Iscc) {
    & $Iscc.Source (Join-Path $Root "installer\AudioSplit.iss")
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed with exit code $LASTEXITCODE." }
    Write-Host "Installer ready: $(Join-Path $ReleaseDir 'AudioSplit-Setup.exe')" -ForegroundColor Green
} else {
    Write-Host "Inno Setup 6 not found. Install it from https://jrsoftware.org/isinfo.php to also build AudioSplit-Setup.exe." -ForegroundColor Yellow
}
