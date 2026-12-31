#requires -Version 7.0
<#
.SYNOPSIS
Downloads the local build toolchain for the Home Lab Smart PC Windows agent into tools/:
      * .NET 8 SDK               -> tools\dotnet8      (dotnet-install.ps1, channel 8.0)
      * Inno Setup 6.7.4 (ISCC)  -> tools\innosetup    (silent install into a local directory)
    Nothing is installed system-wide; the user's PC does not need .NET or Inno Setup.
    Idempotent: existing installations are left untouched.

.EXAMPLE
    pwsh -File agent\setup_tools.ps1
#>
[CmdletBinding()]
param(
    [string]$DotnetChannel = '8.0',
    [string]$InnoVersion = '6.7.4'
)

$ErrorActionPreference = 'Stop'
$agentDir = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $agentDir '..')).Path
$toolsDir = Join-Path $repoRoot 'tools'
$downloadsDir = Join-Path $toolsDir 'downloads'
New-Item -ItemType Directory -Force -Path $toolsDir, $downloadsDir | Out-Null

Write-Host "Smart PC agent toolchain setup -> $toolsDir"

# ---------------------------------------------------------------- .NET 8 SDK
$dotnetDir = Join-Path $toolsDir 'dotnet8'
$dotnetExe = Join-Path $dotnetDir 'dotnet.exe'
if (Test-Path $dotnetExe) {
    Write-Host "[ok] .NET SDK already installed: $(& $dotnetExe --version) ($dotnetDir)"
}
else {
    Write-Host "[..] installing .NET SDK $DotnetChannel into $dotnetDir"
    $installScript = Join-Path $downloadsDir 'dotnet-install.ps1'
    if (-not (Test-Path $installScript)) {
        Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installScript -UseBasicParsing
    }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $installScript -Channel $DotnetChannel -InstallDir $dotnetDir -NoPath
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $dotnetExe)) { throw ".NET SDK installation failed (exit $LASTEXITCODE)" }
    Write-Host "[ok] .NET SDK $(& $dotnetExe --version) installed into $dotnetDir"
}

# ---------------------------------------------------------------- Inno Setup (local)
$innoDir = Join-Path $toolsDir 'innosetup'
$iscc = Join-Path $innoDir 'ISCC.exe'
if (Test-Path $iscc) {
    Write-Host "[ok] Inno Setup compiler already present: $iscc"
}
else {
    $tag = 'is-' + $InnoVersion.Replace('.', '_')
    $url = "https://github.com/jrsoftware/issrc/releases/download/$tag/innosetup-$InnoVersion.exe"
    $installer = Join-Path $downloadsDir "innosetup-$InnoVersion.exe"
    Write-Host "[..] downloading Inno Setup $InnoVersion from $url"
    if (-not (Test-Path $installer)) {
        Invoke-WebRequest -Uri $url -OutFile $installer -UseBasicParsing
    }
    Write-Host "[..] installing Inno Setup into $innoDir (no icons, no system-wide shortcuts)"
    $process = Start-Process -FilePath $installer -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', '/SP-', '/NOICONS', "/DIR=$innoDir" -Wait -PassThru -WindowStyle Hidden
    if ($process.ExitCode -ne 0 -or -not (Test-Path $iscc)) { throw "Inno Setup installation failed (exit $($process.ExitCode))" }
    Write-Host "[ok] Inno Setup compiler: $iscc"
}

Write-Host ''
Write-Host 'Toolchain ready. Build with:  pwsh -File agent\build.ps1'
