# Локальное окружение ESP-IDF. Подключать из корня репозитория:
# . .\scripts\env_idf.ps1
$root = Split-Path -Parent $PSScriptRoot
$tools = Join-Path $root 'tools'
$idfPath = Join-Path $tools 'esp\esp-idf-v5.5.5'
$idfToolsPath = Join-Path $tools 'espressif'

$env:IDF_PATH = $idfPath
$env:IDF_TOOLS_PATH = $idfToolsPath
# Скачивать инструменты Espressif через зеркало, а не с github.com.
$env:IDF_GITHUB_ASSETS = 'dl.espressif.com/github_assets'
# esp_insights вызывает git_describe() для managed_components. Если git
# поднимется выше к корневому .git без коммитов (unborn HEAD), CMake падает
# на чтении head-ref. Ограничиваем поиск каталогом IDF-проекта.
$env:GIT_CEILING_DIRECTORIES = Join-Path $root 'firmware\alice_idf'

# export.ps1 запускает activate.py через 'python' из PATH. Сначала кладём
# локальный Python 3.13, затем Python окружения ESP-IDF.
$pythonDirs = @(
    (Join-Path $tools 'python313'),
    (Join-Path $idfToolsPath 'python_env\idf5.5_py3.13_env\Scripts')
)
foreach ($dir in $pythonDirs) {
    if ((Test-Path $dir) -and ($env:Path -notlike "*$dir*")) {
        $env:Path = "$dir;$env:Path"
    }
}

$exportScript = Join-Path $idfPath 'export.ps1'
if (-not (Test-Path $exportScript)) {
    throw "ESP-IDF v5.5.5 не найден: $idfPath"
}
. $exportScript
