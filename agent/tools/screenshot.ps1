param(
    [Parameter(Mandatory = $true)][string]$OutPath,
    [string]$WindowTitle = ''
)

# Dev helper: captures the primary screen (optionally focusing a window by title fragment first).
# Used to record UI evidence for the Smart PC agent tray/settings window.
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

if ($WindowTitle) {
    Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class AlicePCWinFocus {
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool BringWindowToTop(IntPtr hWnd);
}
"@
    $proc = Get-Process | Where-Object { $_.MainWindowTitle -like "*$WindowTitle*" } | Select-Object -First 1
    if ($proc) {
        [AlicePCWinFocus]::ShowWindow($proc.MainWindowHandle, 9) | Out-Null
        [AlicePCWinFocus]::SetForegroundWindow($proc.MainWindowHandle) | Out-Null
        [AlicePCWinFocus]::BringWindowToTop($proc.MainWindowHandle) | Out-Null
        Start-Sleep -Milliseconds 600
    }
    else {
        Write-Warning "Window with title containing '$WindowTitle' not found"
    }
}

$bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$bmp = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
$outDir = Split-Path -Parent $OutPath
if ($outDir -and -not (Test-Path $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }
$bmp.Save($OutPath, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose()
$bmp.Dispose()
Write-Host "saved $OutPath ($($bounds.Width)x$($bounds.Height))"
