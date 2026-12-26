<#
.SYNOPSIS
    Builds OpenRemote Windows Installers:
      - dist\OpenRemote-Setup-x64.exe      (Self-contained win-x64, zero prerequisites)
      - dist\OpenRemote-Setup-x64-Slim.exe (Framework-dependent win-x64, requires .NET 10 Desktop + ASP.NET Core Runtime)
      - dist\OpenRemote-Setup-x86.exe      (Self-contained win-x86, zero prerequisites)
      - dist\OpenRemote-Setup-x86-Slim.exe (Framework-dependent win-x86, requires .NET 10 Desktop + ASP.NET Core Runtime)
.PARAMETER Mode
    All (default), Full, or Slim.
.PARAMETER Arch
    All (default), x64, or x86.
#>
param(
    [ValidateSet("All", "Full", "Slim")]
    [string]$Mode = "Full",

    [ValidateSet("All", "x64", "x86")]
    [string]$Arch = "All"
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $RepoRoot

$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) {
    Write-Host "Inno Setup 6 not found. Installing via winget..." -ForegroundColor Yellow
    winget install --id JRSoftware.InnoSetup -e --accept-source-agreements --accept-package-agreements
    $iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $iscc) {
    throw "Could not locate ISCC.exe. Please install Inno Setup 6 from https://jrsoftware.org/isdl.php and re-run this script."
}

function Build-Variant([string]$TargetArch, [bool]$Slim) {
    $rid = "win-$TargetArch"
    $suffix = if ($Slim) { "-Slim" } else { "" }
    $selfContained = if ($Slim) { "false" } else { "true" }
    $pubDir = "publish\OpenRemote-$TargetArch$suffix"
    $setupFile = Join-Path $RepoRoot "dist\OpenRemote-Setup-$TargetArch$suffix.exe"

    if (Test-Path $pubDir) { Remove-Item $pubDir -Recurse -Force }

    Write-Host "=== Publishing OpenRemote ($rid, self-contained=$selfContained) ===" -ForegroundColor Cyan
    dotnet publish src\OpenRemote.Server\OpenRemote.Server.csproj `
        -c Release -r $rid --self-contained $selfContained `
        -p:PublishSingleFile=false `
        -p:DebugType=none -p:DebugSymbols=false `
        -p:SatelliteResourceLanguages=en `
        -o $pubDir

    $dump = Join-Path $pubDir "createdump.exe"
    if (Test-Path $dump) { Remove-Item $dump -Force }

    Write-Host "=== Compiling $setupFile ===" -ForegroundColor Cyan
    $isccArgs = @("/DArch=$TargetArch")
    if ($Slim) {
        $isccArgs += "/DSlimBuild"
    }
    $isccArgs += "installer\OpenRemote.iss"
    & $iscc @isccArgs

    $hash = (Get-FileHash -Path $setupFile -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -Path "$setupFile.sha256" -Value "$hash *$(Split-Path -Leaf $setupFile)" -Encoding ASCII

    $sizeMb = [Math]::Round((Get-Item $setupFile).Length / 1MB, 2)
    Write-Host "READY: $setupFile ($sizeMb MB) | SHA-256: $hash" -ForegroundColor Green
}

$arches = if ($Arch -eq "All") { @("x64", "x86") } else { @($Arch) }
foreach ($a in $arches) {
    if ($Mode -in @("All", "Full")) { Build-Variant -TargetArch $a -Slim $false }
    if ($Mode -in @("All", "Slim")) { Build-Variant -TargetArch $a -Slim $true }
}
