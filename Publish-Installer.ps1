param(
    [string]$Runtime = "win-x64",
    [switch]$SelfContained = $true
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$proj = Join-Path $root "VPN Scanner\VPN Scanner.csproj"
$pubDir = Join-Path $root "publish\$Runtime"

Write-Host "Publishing VPN Scanner (.NET 10) for $Runtime..." -ForegroundColor Cyan
dotnet publish $proj -c Release -r $Runtime --self-contained:$SelfContained `
    -p:PublishSingleFile=false `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -o $pubDir

$iscc = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
if (-not $iscc) {
    $defaultIscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    if (Test-Path $defaultIscc) { $iscc = $defaultIscc }
}

if ($iscc) {
    Write-Host "Building Windows Installer with Inno Setup..." -ForegroundColor Green
    & $iscc (Join-Path $root "installer\VPN Scanner.iss")
} else {
    $zipOut = Join-Path $root "publish\VpnScanner-2.1.5-$Runtime-portable.zip"
    if (Test-Path $zipOut) { Remove-Item $zipOut -Force }
    Compress-Archive -Path "$pubDir\*" -DestinationPath $zipOut
    Write-Host "Inno Setup (ISCC.exe) not found. Created portable ZIP: $zipOut" -ForegroundColor Yellow
}
