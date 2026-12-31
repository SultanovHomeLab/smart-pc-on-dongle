param([string]$TitleFragment = "Smart PC")
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

$root = [System.Windows.Automation.AutomationElement]::RootElement
$windows = $root.FindAll([System.Windows.Automation.TreeScope]::Children, [System.Windows.Automation.Condition]::TrueCondition)
$win = $null
foreach ($w in $windows) {
    try {
        $name = $w.Current.Name
        if ($name -and $name -like "*$TitleFragment*") { $win = $w; break }
    } catch { }
}
if (-not $win) { Write-Host "window not found"; exit 1 }
Write-Host "WINDOW: $($win.Current.Name) [$($win.Current.ControlType.ProgrammaticName)]"

$all = $win.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
$i = 0
foreach ($el in $all) {
    try {
        $c = $el.Current
        $val = ''
        try {
            $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
            if ($vp) { $val = " value='" + $vp.Current.Value + "'" }
        } catch { }
        $sel = ''
        try {
            $sp = $el.GetCurrentPattern([System.Windows.Automation.SelectionPattern]::Pattern)
            if ($sp) {
                $names = @()
                foreach ($s in $sp.Current.GetSelection()) { $names += $s.Current.Name }
                $sel = " selected=[" + ($names -join ',') + "]"
            }
        } catch { }
        $en = ''
        try {
            $ep = $el.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
            if ($ep) { $en = " expand=" + $ep.Current.ExpandCollapseState }
        } catch { }
        Write-Host ("{0,2}: {1} | '{2}' | id='{3}'{4}{5}{6}" -f $i, $c.ControlType.ProgrammaticName.Replace('ControlType.', ''), $c.Name, $c.AutomationId, $val, $sel, $en)
    } catch { }
    $i++
}
