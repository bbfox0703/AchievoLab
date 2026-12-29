#!/usr/bin/env pwsh
# AchievoLab Avalonia AOT Publish Script

Write-Host "========================================"
Write-Host " AchievoLab Native AOT Publish"
Write-Host "========================================"
Write-Host ""

# Absolute paths, so the script works from any directory.
$root = $PSScriptRoot
$publishRoot = Join-Path $root "publish"
$projects = @("AnSAM", "RunGame", "MyOwnGames")
$failed = $false

for ($i = 0; $i -lt $projects.Count; $i++) {
    $proj = $projects[$i]
    $num = $i + 1
    $csproj = Join-Path $root "$proj/$proj.csproj"
    $out = Join-Path $publishRoot $proj
    Write-Host "[$num/$($projects.Count)] Publishing $proj..."

    # dotnet publish leaves files from earlier runs in place. This also resets an edited
    # publish/MyOwnGames/appsettings.json, and stops here if the app is still running from there.
    if (Test-Path $out) {
        Remove-Item $out -Recurse -Force -ErrorAction Stop
    }

    dotnet publish $csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        -p:PublishAot=true `
        -o $out

    if ($LASTEXITCODE -ne 0) {
        Write-Host ""
        Write-Host "*** Publish failed for $proj with exit code $LASTEXITCODE ***" -ForegroundColor Red
        $failed = $true
        break
    }
    Write-Host ""
}

if (-not $failed) {
    Write-Host "Removing *.pdb files..."
    Get-ChildItem $publishRoot -Filter "*.pdb" -Recurse -ErrorAction SilentlyContinue | Remove-Item -Force

    Write-Host ""
    Write-Host "========================================"
    Write-Host " All projects published successfully!"
    Write-Host "========================================"
}

# Propagate a proper exit code so CI (and callers) can detect failures.
if ($failed) {
    exit 1
}
