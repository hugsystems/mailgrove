<#
.SYNOPSIS
  Builds the solution (x64) and runs every test suite that works without Outlook.

.DESCRIPTION
  One entry point for local runs and CI. Always uses -p:Platform=x64.
  - Default: all suites except E2E (needs Docker) and Outlook.LiveTests (needs classic Outlook; they skip themselves).
  - -OnlyE2E: only the E2E suite (CI job with Docker).
  - -IncludeE2E: also runs Mailgrove.E2E.Tests (GreenMail in Docker; tests skip when Docker is missing).
  - -ArtifactsPath: separate build output (useful when several builds run at the same time).
  - -WarningsAsErrors: the solution and the agent must build without warnings (CI).

.EXAMPLE
  pwsh tools/test-all.ps1
  pwsh tools/test-all.ps1 -IncludeE2E -Configuration Release
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')] [string] $Configuration = 'Debug',
    [switch] $IncludeE2E,
    [switch] $OnlyE2E,
    [switch] $WarningsAsErrors,
    [switch] $NoBuild,   # skips the solution build; test projects still build incrementally
    [string] $ArtifactsPath,
    [string] $Filter
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $common = @("-c", $Configuration, "-p:Platform=x64")
    if ($WarningsAsErrors) { $common += "-warnaserror" }
    if ($ArtifactsPath) { $common += @("-p:UseArtifactsOutput=true", "-p:ArtifactsPath=$ArtifactsPath") }

    if (-not $NoBuild) {
        # The agent first: the app build copies its output next to the app (see README).
        dotnet build src/Mailgrove.Agent @common
        if ($LASTEXITCODE -ne 0) { throw "Agent build failed" }
        dotnet build Mailgrove.sln @common
        if ($LASTEXITCODE -ne 0) { throw "Solution build failed" }
    }

    $suites = @(
        'Engine', 'Store', 'Index', 'Sources', 'Links', 'OutlookAddin', 'App', 'Localization', 'Updates'
    )
    if ($IncludeE2E) { $suites += 'E2E' }
    if ($OnlyE2E) { $suites = @('E2E') }

    $failed = @()
    foreach ($s in $suites) {
        $proj = "tests/Mailgrove.$s.Tests/Mailgrove.$s.Tests.csproj"
        if (-not (Test-Path $proj)) { Write-Host "skip $s (no project)"; continue }
        Write-Host "=== $s ===" -ForegroundColor Cyan
        # No --no-build: the test projects build as AnyCPU next to the x64 solution build, so dotnet test builds them itself (incremental).
        $args2 = @($proj) + $common
        if ($Filter) { $args2 += @("--filter", $Filter) }
        dotnet test @args2
        if ($LASTEXITCODE -ne 0) { $failed += $s }
    }

    if ($failed.Count -gt 0) {
        Write-Host "FAILED: $($failed -join ', ')" -ForegroundColor Red
        exit 1
    }
    Write-Host "All suites passed: $($suites -join ', ')" -ForegroundColor Green
}
finally {
    Pop-Location
}
