param(
    [switch]$TestWol,
    [string]$SetLanguage = '',
    [switch]$Save,
    [string]$TitleFragment = 'Smart PC',
    [string]$LanguageComboPrefix = 'Auto',
    [string]$SaveButtonName = 'Save',
    [string]$ClickButton = '',
    [int]$ProcessId = 0)

# UI smoke helper for the Smart PC tray settings window (UIAutomation, Windows PowerShell 5.1).
# This file is intentionally ASCII-only (Windows PowerShell 5.1 reads BOM-less files as ANSI);
# localized captions are passed as arguments from the caller (Unicode command line).
# Examples (from PowerShell 7):
#   powershell -File ui_smoke.ps1 -TestWol
#   powershell -File ui_smoke.ps1 -SetLanguage English -Save -LanguageComboPrefix '<RU auto>' -SaveButtonName '<RU save>'
#   powershell -File ui_smoke.ps1 -ClickButton '<RU cancel action>'   # e.g. cancel the scheduled power action
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Find-Window([string]$fragment) {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $windows = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($w in $windows) {
        try {
            if ($ProcessId -gt 0 -and $w.Current.ProcessId -ne $ProcessId) { continue }
            $name = $w.Current.Name
            if ($name -and $name -like "*$fragment*") { return $w }
        } catch { }
    }
    return $null
}

function Find-ByName($parent, [string]$name, [string]$controlType = '') {
    foreach ($el in $parent.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        try {
            if ($el.Current.Name -eq $name) {
                if (-not $controlType -or $el.Current.ControlType.ProgrammaticName -eq "ControlType.$controlType") { return $el }
            }
        } catch { }
    }
    return $null
}

function Get-Texts($win) {
    $result = @()
    foreach ($el in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        try {
            if ($el.Current.ControlType.ProgrammaticName -eq 'ControlType.Text' -and $el.Current.Name) { $result += $el.Current.Name }
        } catch { }
    }
    return $result
}

$win = Find-Window $TitleFragment
if (-not $win) { Write-Host 'SETTINGS WINDOW NOT FOUND'; exit 1 }
Write-Host "window: $($win.Current.Name)"

$exitCode = 0
if ($TestWol) {
    $button = $null
    foreach ($el in $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        try {
            if ($el.Current.ControlType.ProgrammaticName -eq 'ControlType.Button' -and $el.Current.Name -like '*WOL*') { $button = $el; break }
        } catch { }
    }
    if (-not $button) { Write-Host 'TEST WOL BUTTON NOT FOUND'; $exitCode = 2 }
    else {
        $invoke = $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
        $invoke.Invoke()
        Start-Sleep -Milliseconds 1800
        $texts = Get-Texts $win
        $relevant = $texts | Where-Object { $_ -match 'WOL|TEST' }
        Write-Host ('TEXTS: ' + ($relevant -join ' || '))
    }
}

if ($SetLanguage) {
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $current = Find-Window $TitleFragment
    if (-not $current) { Write-Host 'WINDOW LOST'; exit 1 }
    $combo = $null
    foreach ($el in $current.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
        try {
            if ($el.Current.ControlType.ProgrammaticName -ne 'ControlType.ComboBox') { continue }
            $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            $value = $vp.Current.Value
            if ($value -and $value.StartsWith($LanguageComboPrefix)) { $combo = $el; break }
        } catch { }
    }
    if (-not $combo) { Write-Host 'LANGUAGE COMBO NOT FOUND'; $exitCode = 2 }
    else {
        $expand = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
        $expand.Expand()
        Start-Sleep -Milliseconds 600
        $item = $null
        foreach ($el in $combo.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
            try { if ($el.Current.Name -eq $SetLanguage) { $item = $el; break } } catch { }
        }
        if (-not $item) {
            foreach ($el in $root.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
                try { if ($el.Current.Name -eq $SetLanguage -and $el.Current.ControlType.ProgrammaticName -eq 'ControlType.ListItem') { $item = $el; break } } catch { }
            }
        }
        if (-not $item) { Write-Host "LANGUAGE ITEM '$SetLanguage' NOT FOUND"; $exitCode = 2 }
        else {
            $select = $item.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
            $select.Select()
            Start-Sleep -Milliseconds 300
            try { $expand.Collapse() } catch { }
            Start-Sleep -Milliseconds 300
            $vp = $combo.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            Write-Host "language now: $($vp.Current.Value)"
        }
    }
}

if ($Save) {
    $current = Find-Window $TitleFragment
    if (-not $current) { Write-Host 'WINDOW LOST BEFORE SAVE'; exit 1 }
    $saveBtn = Find-ByName $current $SaveButtonName 'Button'
    if (-not $saveBtn) { Write-Host 'SAVE BUTTON NOT FOUND'; $exitCode = 2 }
    else {
        $invoke = $saveBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
        $invoke.Invoke()
        Start-Sleep -Milliseconds 1800
        $still = Find-Window $TitleFragment
        if ($still) { Write-Host 'window still open after Save'; $exitCode = 3 } else { Write-Host 'SAVE OK: window closed' }
    }
}

if ($ClickButton) {
    $current = Find-Window $TitleFragment
    if (-not $current) { Write-Host 'WINDOW LOST BEFORE CLICK'; exit 1 }
    $btn = Find-ByName $current $ClickButton 'Button'
    if (-not $btn) { Write-Host "BUTTON '$ClickButton' NOT FOUND"; $exitCode = 2 }
    else {
        try {
            $enabled = $btn.Current.IsEnabled
            Write-Host "clicking button: $ClickButton (enabled=$enabled)"
            $invoke = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
            $invoke.Invoke()
            Start-Sleep -Milliseconds 1500
            $after = Find-Window $TitleFragment
            if ($after) {
                $texts = Get-Texts $after
                $relevant = $texts | Where-Object { $_ -match 'Scheduled|Cancel|ep |Smart PC|SmartPC' }
                Write-Host ('AFTER TEXTS: ' + ($relevant -join ' || '))
            }
        } catch {
            Write-Host "CLICK FAILED: $($_.Exception.Message)"
            $exitCode = 3
        }
    }
}

exit $exitCode
