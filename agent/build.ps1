#requires -Version 7.0
<#
.SYNOPSIS
    Reproducible build of the Home Lab Smart PC Windows agent.

.DESCRIPTION
    1. Regenerates icons / wizard images (agent/tools/IconGen).
    2. Runs the xUnit test suite (agent/tests/AlicePC.Tests).
    3. Publishes the self-contained single-file SmartPC.exe (win-x64; no .NET required on the user's PC).
    4. Builds the Inno Setup installer (RU/EN, SmartPC-Setup-<ver>.exe) into output/agent_release.
    5. Copies portable artifacts + SHA256SUMS.txt.

    Tooling is local: tools\dotnet8 (SDK 8) and tools\innosetup (Inno Setup 6). Run agent\setup_tools.ps1 once
    to download/install them; if they are missing the script falls back to `dotnet` / `ISCC.exe` on PATH.

.EXAMPLE
    pwsh -File agent\build.ps1
    pwsh -File agent\build.ps1 -SkipTests
    pwsh -File agent\build.ps1 -SkipInstaller
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$SkipTests,
    [switch]$SkipInstaller,
    [switch]$SkipIcons,
    [string]$DotnetPath = '',
    [string]$InnoPath = '',
    [string]$OutputDirectory = ''
)

$ErrorActionPreference = 'Stop'
$agentDir = $PSScriptRoot
$repoRoot = (Resolve-Path (Join-Path $agentDir '..')).Path
$version = (Get-Content (Join-Path $agentDir 'VERSION') -Raw).Trim()
$outputDirDefault = Join-Path $repoRoot 'output\agent_release'
if (-not $OutputDirectory) { $OutputDirectory = $outputDirDefault }
$outputDir = [System.IO.Path]::GetFullPath($OutputDirectory)
$publishDir = Join-Path $agentDir 'artifacts\publish\win-x64'
$logsDir = Join-Path $repoRoot 'output'
New-Item -ItemType Directory -Force -Path $logsDir, $outputDir, (Join-Path $agentDir 'artifacts') | Out-Null

# Release folder is owned by this script: drop installers of previous versions so SHA256SUMS.txt and the
# release directory only contain the artifacts of the current build.
Get-ChildItem $outputDir -Filter 'SmartPC-Setup-*.exe' -File -ErrorAction SilentlyContinue | Remove-Item -Force

$buildLog = Join-Path $logsDir 'agent_build.log'
Set-Content -Path $buildLog -Value '' -Encoding UTF8
$script:stepErrors = 0

function Log([string]$message) {
    $line = '[build {0}] {1}' -f (Get-Date -Format 'HH:mm:ss'), $message
    Write-Host $line
    Add-Content -Path $buildLog -Value $line -Encoding UTF8
}

function Resolve-Tool([string]$explicitPath, [string]$localPath, [string]$fallbackName, [string]$friendlyName) {
    if ($explicitPath) {
        if (-not (Test-Path $explicitPath)) { throw "$friendlyName not found at explicit path: $explicitPath" }
        return (Resolve-Path $explicitPath).Path
    }
    if (Test-Path $localPath) { return (Resolve-Path $localPath).Path }
    $cmd = Get-Command $fallbackName -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw "$friendlyName not found. Run agent\setup_tools.ps1 first (expected $localPath)."
}

$dotnet = Resolve-Tool -explicitPath $DotnetPath -localPath (Join-Path $repoRoot 'tools\dotnet8\dotnet.exe') -fallbackName 'dotnet' -friendlyName '.NET SDK'
$iscc = $null
if (-not $SkipInstaller) {
    $iscc = Resolve-Tool -explicitPath $InnoPath -localPath (Join-Path $repoRoot 'tools\innosetup\ISCC.exe') -fallbackName 'ISCC' -friendlyName 'Inno Setup compiler'
}

Log "Smart PC agent build v$version ($Configuration) — Home Lab"
Log "dotnet: $dotnet"
if ($iscc) { Log "iscc:   $iscc" }

# ---------------------------------------------------------------- 1. icons
if (-not $SkipIcons) {
    Log 'Step 1/4: regenerating icons and wizard images'
    $iconLog = Join-Path $logsDir 'agent_icons.log'
    & $dotnet run --project (Join-Path $agentDir 'tools\IconGen\IconGen.csproj') -c $Configuration -- (Join-Path $agentDir 'src\AlicePC.App\Assets') *> $iconLog
    if ($LASTEXITCODE -ne 0) { Get-Content $iconLog -Tail 20 | ForEach-Object { Write-Host $_ }; throw "IconGen failed (exit $LASTEXITCODE); see $iconLog" }
    Log "icons: ok (log: $iconLog)"
}
else {
    Log 'Step 1/4: icons skipped (-SkipIcons)'
}

# ---------------------------------------------------------------- 2. tests
if (-not $SkipTests) {
    Log 'Step 2/4: running xUnit tests'
    $testLog = Join-Path $logsDir 'agent_tests.log'
    & $dotnet test (Join-Path $agentDir 'tests\AlicePC.Tests\AlicePC.Tests.csproj') -c $Configuration --nologo -v q --logger 'console;verbosity=normal' *> $testLog
    $testExit = $LASTEXITCODE
    $summaryLines = Get-Content $testLog | Where-Object { $_ -match '^\s*(Всего тестов|Пройдено|Не пройдено|Пропущено|Общее время|Total tests|Passed!|Failed!|Passed:|Failed:|Skipped:|Total time)' }
    $summaryLines | ForEach-Object { Log ("  " + $_.Trim()) }
    if ($testExit -ne 0) {
        Get-Content $testLog | Select-String -Pattern '\[FAIL\]|Не пройден|Failed ' | Select-Object -First 20 | ForEach-Object { Write-Host $_.Line }
        throw "Tests failed (exit $testExit); see $testLog"
    }
    Log "tests: ok (log: $testLog)"
}
else {
    Log 'Step 2/4: tests skipped (-SkipTests)'
}

# ---------------------------------------------------------------- 3. publish
Log 'Step 3/4: publishing self-contained single-file SmartPC.exe (win-x64)'
if (Test-Path $publishDir) { Remove-Item -Recurse -Force $publishDir }
$publishLog = Join-Path $logsDir 'agent_publish.log'
& $dotnet publish (Join-Path $agentDir 'src\AlicePC.App\AlicePC.App.csproj') -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:DebugType=none -p:DebugSymbols=false -o $publishDir --nologo -v q *> $publishLog
if ($LASTEXITCODE -ne 0) { Get-Content $publishLog -Tail 25 | ForEach-Object { Write-Host $_ }; throw "dotnet publish failed (exit $LASTEXITCODE); see $publishLog" }
$exePath = Join-Path $publishDir 'SmartPC.exe'
if (-not (Test-Path $exePath)) { throw "Published executable not found: $exePath" }
$extraFiles = Get-ChildItem $publishDir -File | Where-Object { $_.Name -ne 'SmartPC.exe' }
if ($extraFiles) { Log ("  WARNING: unexpected extra files in publish dir: " + (($extraFiles | ForEach-Object Name) -join ', ')) }
$exeSizeMb = [Math]::Round((Get-Item $exePath).Length / 1MB, 2)
$exeHash = (Get-FileHash $exePath -Algorithm SHA256).Hash
Log "publish: ok - SmartPC.exe $exeSizeMb MB, SHA256 $exeHash"

# ---------------------------------------------------------------- 4. installer
$setupPath = Join-Path $outputDir "SmartPC-Setup-$version.exe"
if (-not $SkipInstaller) {
    Log 'Step 4/4: building Inno Setup installer'
    $innoLog = Join-Path $logsDir 'agent_installer_build.log'
    $issPath = Join-Path $agentDir 'installer\AlicePC.iss'
    & $iscc "/DAppVersion=$version" "/O$outputDir" $issPath *> $innoLog
    if ($LASTEXITCODE -ne 0) { Get-Content $innoLog -Tail 30 | ForEach-Object { Write-Host $_ }; throw "ISCC failed (exit $LASTEXITCODE); see $innoLog" }
    if (-not (Test-Path $setupPath)) { throw "Installer not found after ISCC: $setupPath" }
    $setupSizeMb = [Math]::Round((Get-Item $setupPath).Length / 1MB, 2)
    Log "installer: ok - $(Split-Path $setupPath -Leaf) $setupSizeMb MB (log: $innoLog)"
}
else {
    Log 'Step 4/4: installer skipped (-SkipInstaller)'
}

# ---------------------------------------------------------------- release folder
Log 'Copying portable artifacts to release folder'
Copy-Item $exePath (Join-Path $outputDir 'SmartPC.exe') -Force
foreach ($doc in 'README.md', 'THIRD-PARTY-NOTICES.txt') {
    $src = Join-Path $agentDir $doc
    if (Test-Path $src) { Copy-Item $src (Join-Path $outputDir $doc) -Force }
}

$hashLines = New-Object System.Collections.Generic.List[string]
foreach ($file in (Get-ChildItem $outputDir -File | Where-Object { $_.Name -ne 'SHA256SUMS.txt' } | Sort-Object Name)) {
    $hashLines.Add(("{0}  {1}" -f (Get-FileHash $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $file.Name))
}
Set-Content -Path (Join-Path $outputDir 'SHA256SUMS.txt') -Value $hashLines -Encoding ASCII

Log 'Artifacts:'
Get-ChildItem $outputDir -File | Sort-Object Name | ForEach-Object { Log ("  {0,-32} {1,8:N2} MB" -f $_.Name, ($_.Length / 1MB)) }
Log 'Done.'
Log "Release folder: $outputDir"
Log "Build log: $buildLog"
