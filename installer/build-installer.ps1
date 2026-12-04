<#
.SYNOPSIS
    Builds a self-contained x64 Release publish of FOLIO and packages it into a per-user WiX v4 MSI.
.DESCRIPTION
    Prerequisites on the build machine:
      dotnet tool install --global wix --version 4.0.5
      wix extension add WixToolset.UI.wixext/4.0.5
      wix extension add WixToolset.Util.wixext/4.0.5
#>
param(
    [switch]$InstallDesktopShortcutByDefault
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Push-Location $repoRoot
try {
    if (-not (Get-Command wix -ErrorAction SilentlyContinue)) {
        throw "WiX Toolset v4 CLI ('wix') was not found. Install with: dotnet tool install --global wix --version 4.0.5"
    }

    Write-Host "[1/4] Restoring solution in locked mode..."
    dotnet restore Folio.sln --locked-mode
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet restore failed with exit code $LASTEXITCODE."
    }

    Write-Host "[2/4] Publishing self-contained Folio.App (win-x64, Release, WindowsAppSDKSelfContained=true)..."
    dotnet publish src\Folio.App\Folio.App.csproj `
        -c Release `
        -r win-x64 `
        --self-contained true `
        --no-restore `
        -p:Platform=x64
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }

    $publishDir = Join-Path $repoRoot "src\Folio.App\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\publish"
    foreach ($requiredFile in @("Folio.App.exe", "Folio.MediaWorker.exe", "models\manifest.json")) {
        $fullPath = Join-Path $publishDir $requiredFile
        if (-not (Test-Path $fullPath)) {
            throw "Required self-contained payload file missing from publish directory: $fullPath"
        }
    }

    $outDir = Join-Path $PSScriptRoot "out"
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    $msiPath = Join-Path $outDir "FOLIO-1.0.0-x64.msi"

    Write-Host "[3/4] Compiling WiX v4 MSI package -> $msiPath"
    $wixArgs = @(
        "build",
        (Join-Path $PSScriptRoot "Folio.Installer.wxs"),
        "-arch", "x64",
        "-ext", "WixToolset.UI.wixext",
        "-ext", "WixToolset.Util.wixext",
        "-d", "PublishDir=$publishDir",
        "-o", $msiPath
    )
    if ($InstallDesktopShortcutByDefault) {
        $wixArgs += @("-d", "DefaultDesktopShortcut=1")
    }

    & wix @wixArgs
    if ($LASTEXITCODE -ne 0) {
        throw "wix build failed with exit code $LASTEXITCODE."
    }

    Write-Host "[4/4] Computing MSI SHA-256 digest..."
    $hash = Get-FileHash -Path $msiPath -Algorithm SHA256
    Write-Host "Built installer: $msiPath"
    Write-Host "SHA-256: $($hash.Hash.ToLowerInvariant())"
}
finally {
    Pop-Location
}
