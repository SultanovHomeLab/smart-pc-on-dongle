# Сборка и загрузка IDF-прошивки AlicePC.
#
#   .\scripts\build_idf.ps1                    — только сборка
#   .\scripts\build_idf.ps1 -Flash -Erase      — сборка, полное стирание и загрузка
#
# Монитор порта запускается отдельно:
#   . .\scripts\env_idf.ps1; idf.py -C firmware\alice_idf monitor
param(
    [switch]$Flash,
    [switch]$Erase,
    [string]$Port = 'COM15',
    [string]$Project = 'firmware\alice_idf'
)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'env_idf.ps1')

$root = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $root $Project
if (-not (Test-Path (Join-Path $projectPath 'CMakeLists.txt'))) {
    throw "IDF-проект не найден: $projectPath"
}

if ($Erase) {
    & idf.py -C $projectPath -p $Port erase_flash
    if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
    }
}

$buildArgs = if ($Flash) { @('flash') } else { @('build') }
$commonArgs = if ($Flash) { @('-p', $Port) } else { @() }
& idf.py -C $projectPath @commonArgs @buildArgs
exit $LASTEXITCODE
