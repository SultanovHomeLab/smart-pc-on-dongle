param(
    [switch]$TestWol,
    [string]$SetLanguage = '',
    [switch]$CloseWindow,
    [string]$TitleFragment = 'Smart PC',
    [string]$LanguageComboPrefix = 'Auto',
    [string]$ClickButton = '',
    [int]$ProcessId = 0)

# UI smoke helper for the Smart PC tray settings window (UIAutomation, Windows PowerShell 5.1).
# This file is intentionally ASCII-only (Windows PowerShell 5.1 reads BOM-less files as ANSI);
# localized captions are passed as arguments from the caller (Unicode command line).
#
# Since 0.7.16 the Settings tab is saved automatically: there is no "Save" button and no "Close"
# button in the window (the footer is gone). A language change is auto-saved after a short pause and the UI
# is rebuilt in the new language; the window is closed with the caption X / Alt+F4, which -CloseWindow does
# via WindowPattern.Close (the close handler saves pending valid edits first and may show the Stay /
# Close-without-saving dialog if the input is invalid - the window then stays open and this script exits 3).
# Examples (from PowerShell 7):
#   powershell -File ui_smoke.ps1 -TestWol
#   powershell -File ui_smoke.ps1 -SetLanguage English -LanguageComboPrefix '<RU auto>' -CloseWindow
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
        # The click flushes the pending autosave first and only then runs the WOL test.
        $invoke = $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
        $invoke.Invoke()
        Start-Sleep -Milliseconds 2000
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
            # Autosave: the debounce (~450 ms) fires, the config is saved and the UI is rebuilt in the new language.
            Start-Sleep -Milliseconds 1900
            $after = Find-Window $TitleFragment
            if (-not $after) { Write-Host 'WINDOW LOST AFTER AUTOSAVE'; $exitCode = 1 }
            else {
                Write-Host "window after autosave: $($after.Current.Name)"
                $combos = @()
                foreach ($el in $after.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)) {
                    try {
                        if ($el.Current.ControlType.ProgrammaticName -eq 'ControlType.ComboBox') {
                            $cvp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
                            if ($cvp.Current.Value) { $combos += $cvp.Current.Value }
                        }
                    } catch { }
                }
                Write-Host ('combos after autosave: ' + ($combos -join ' | '))
            }
        }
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

if ($CloseWindow) {
    $current = Find-Window $TitleFragment
    if (-not $current) { Write-Host 'WINDOW LOST BEFORE CLOSE'; exit 1 }
    try {
        # Same as clicking the caption X / pressing Alt+F4: OnFormClosing flushes a pending valid autosave first.
        $wp = $current.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
        $wp.Close()
    } catch {
        Write-Host "CLOSE FAILED: $($_.Exception.Message)"
        $exitCode = 3
    }
    Start-Sleep -Milliseconds 1500
    $still = Find-Window $TitleFragment
    if ($still) { Write-Host 'window still open after Close (pending save or unsaved dialog?)'; $exitCode = 3 } else { Write-Host 'CLOSE OK: window closed' }
}

exit $exitCode
