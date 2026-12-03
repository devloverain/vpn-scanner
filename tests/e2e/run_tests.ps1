<#
.SYNOPSIS
    Automated E2E Test Verification Suite Runner for VPN Scanner.

.DESCRIPTION
    Executes the standalone automated E2E test verification suite across all 4 tiers:
    - Tier 1: Feature Coverage (≥5 tests per feature across F1-F7)
    - Tier 2: Boundary & Corner Cases (≥5 tests per feature across F1-F7)
    - Tier 3: Cross-Feature Combinations (≥7 pairwise integration tests)
    - Tier 4: Real-World Application Scenarios (≥5 end-to-end integration scenarios)
    Total: ≥82 test cases.

.PARAMETER Tier
    Optional tier filter: 1, 2, 3, or 4.

.PARAMETER Feature
    Optional feature filter (e.g. F1, F2, F3, F4, F5, F6, F7, CrossFeature, RealWorld).

.PARAMETER Search
    Optional keyword filter matching test ID or title.

.PARAMETER Verbose
    Show detailed error traces on failure.

.PARAMETER StopOnFail
    Halt immediately on first failed test.

.EXAMPLE
    .\run_tests.ps1
    .\run_tests.ps1 -Tier 1
    .\run_tests.ps1 -Feature F1
    .\run_tests.ps1 -Search "VLESS"
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [ValidateSet(1, 2, 3, 4)]
    [int]$Tier,

    [Parameter(Mandatory = $false)]
    [string]$Feature,

    [Parameter(Mandatory = $false)]
    [string]$Search,

    [Parameter(Mandatory = $false)]
    [switch]$VerboseOutput,

    [Parameter(Mandatory = $false)]
    [switch]$StopOnFail
)

$ErrorActionPreference = "Stop"

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$projectPath = Join-Path $scriptDir "VpnScanner.Tests.E2E.csproj"

if (-not (Test-Path $projectPath)) {
    Write-Error "Test project not found at: $projectPath"
    exit 1
}

$cliArgs = @()
if ($Tier) {
    $cliArgs += "--tier"
    $cliArgs += "$Tier"
}
if ($Feature) {
    $cliArgs += "--feature"
    $cliArgs += "$Feature"
}
if ($Search) {
    $cliArgs += "--search"
    $cliArgs += "$Search"
}
if ($VerboseOutput -or $PSBoundParameters['Verbose']) {
    $cliArgs += "--verbose"
}
if ($StopOnFail) {
    $cliArgs += "--stop-on-fail"
}

Write-Host "================================================================================" -ForegroundColor Cyan
Write-Host " VPN Scanner Automated E2E Test Suite Launcher" -ForegroundColor Cyan
Write-Host " Project: $projectPath" -ForegroundColor Gray
Write-Host " Target Platform: Windows x64 (.NET 10 / WPF)" -ForegroundColor Gray
Write-Host "================================================================================" -ForegroundColor Cyan

# Execute test runner via dotnet
$dotnetArgs = @("run", "--project", "`"$projectPath`"", "-c", "Release", "--no-launch-profile", "--") + $cliArgs

$process = Start-Process -FilePath "dotnet" -ArgumentList $dotnetArgs -NoNewWindow -Wait -PassThru

$exitCode = $process.ExitCode

if ($exitCode -eq 0) {
    Write-Host "`n[SUCCESS] All E2E test verification suites completed successfully." -ForegroundColor Green
    exit 0
} else {
    Write-Host "`n[FAILURE] One or more E2E test verification suites failed. Exit code: $exitCode" -ForegroundColor Red
    exit $exitCode
}
