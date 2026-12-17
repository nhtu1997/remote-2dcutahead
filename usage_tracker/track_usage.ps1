# 2DCutAhead2.0 Usage Tracker (100% Read-Only - Khong tac dong vao may CNC)
# Theo doi cac lenh dieu khien, canh bao (Alarm), va cua so thao tac tren 2DCutAhead2.0

$ErrorActionPreference = 'SilentlyContinue'

$LogSource = 'C:\RaytoolSoftware\2DCutAhead2.0\Logs\AheadLog.txt'
$OutDir    = Split-Path -Parent $MyInvocation.MyCommand.Path
$CsvFile   = Join-Path $OutDir 'usage_log.csv'

if (-not (Test-Path $CsvFile)) {
    [System.IO.File]::WriteAllText($CsvFile, "Timestamp,Category,Source,Action,Detail`r`n", [System.Text.UTF8Encoding]::new($true))
}

# Win32 API de doc tieu de cua so dang mo (chi doc, khong can thiep)
Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class WinTitleReader {
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    public static string GetActiveWindowInfo(out uint pid) {
        IntPtr h = GetForegroundWindow();
        pid = 0;
        if (h == IntPtr.Zero) return "";
        GetWindowThreadProcessId(h, out pid);
        StringBuilder sb = new StringBuilder(256);
        GetWindowText(h, sb, 256);
        return sb.ToString();
    }
}
"@

function Escape-Csv([string]$s) {
    if ($null -eq $s) { return '""' }
    $clean = $s -replace "`r|`n", ' '
    $clean = $clean -replace '"', '""'
    return "`"$clean`""
}

function Write-UsageRow([string]$ts, [string]$cat, [string]$src, [string]$act, [string]$detail) {
    $line = "$(Escape-Csv $ts),$(Escape-Csv $cat),$(Escape-Csv $src),$(Escape-Csv $act),$(Escape-Csv $detail)`r`n"
    [System.IO.File]::AppendAllText($CsvFile, $line, [System.Text.Encoding]::UTF8)
}

function Parse-LogLine([string]$line) {
    if ([string]::IsNullOrWhiteSpace($line)) { return }
    # Format: 2026-12-17|10:50:52.792|INFO |Category@color@Message
    if ($line -notmatch '^(\d{4}-\d{2}-\d{2}\|\d{2}:\d{2}:\d{2}\.\d{3})\|(\w+)\s*\|([^@]+)@[^@]*@(.*)$') {
        return
    }
    $ts  = $matches[1].Replace('|', ' ')
    $cat = $matches[3].Trim()
    $msg = $matches[4].Trim()

    if ($cat -eq 'MachineStateAndCmd') {
        if ($msg -match 'Cmd:([^,\s]+),cmdSource([^\s]+)') {
            Write-UsageRow $ts 'Command' $matches[2] $matches[1] $msg
        }
    }
    elseif ($cat -eq 'CommonSystemOperation') {
        # Bo qua mot so dong nhieu lap lai khi tha nut
        if ($msg -notmatch '^Cutting file:') {
            Write-UsageRow $ts 'Operation' 'System' $msg ''
        } else {
            Write-UsageRow $ts 'CutFinished' 'System' 'CuttingFile' $msg
        }
    }
    elseif ($cat -eq 'InfoSystemOperation') {
        if ($msg -match '^(Y\+|Y-|X\+|X-|Z\+|Z-|Fast|Step|Cancel Step|Gate|Cleared alarms|Manual |Modify manual step|Send start|Start auto EdgeDetect|Stop in Manual|Operation by software button)') {
            $shortAct = $msg
            if ($shortAct.Length -gt 60) { $shortAct = $shortAct.Substring(0, 60) }
            Write-UsageRow $ts 'HMI_Action' 'HMI' $shortAct $msg
        }
    }
    elseif ($cat -eq 'MachineWarnCommon') {
        if ($msg -match '^(\d+)\|\d+\|Active\|(.+)$') {
            Write-UsageRow $ts 'Alarm' 'Machine' "Alarm_$($matches[1])" $matches[2].Trim()
        }
    }
}

Write-Host "=====================================================" -ForegroundColor Cyan
Write-Host "  2DCutAhead2.0 Usage Tracker (Chi doc - An toan)" -ForegroundColor Cyan
Write-Host "  Dang ghi log vao: $CsvFile" -ForegroundColor Green
Write-Host "  De nguyen cua so nay chay nen, bam Ctrl+C de dung." -ForegroundColor Yellow
Write-Host "=====================================================" -ForegroundColor Cyan

$lastPos = 0
if (Test-Path $LogSource) {
    $lastPos = (Get-Item $LogSource).Length
}

$lastWinTitle = ''
$tick = 0

while ($true) {
    # 1. Doc cac dong moi trong AheadLog.txt (ho tro file bi xoay vong moi ngay)
    if (Test-Path $LogSource) {
        try {
            $fi = Get-Item $LogSource
            if ($fi.Length -lt $lastPos) {
                $lastPos = 0
            }
            if ($fi.Length -gt $lastPos) {
                $fs = [System.IO.File]::Open($LogSource, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                $fs.Seek($lastPos, [System.IO.SeekOrigin]::Begin) | Out-Null
                $sr = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8)
                while (($line = $sr.ReadLine()) -ne $null) {
                    Parse-LogLine $line
                }
                $lastPos = $fs.Position
                $sr.Close()
                $fs.Close()
            }
        } catch {}
    }

    # 2. Theo doi cua so / hop thoai dang mo cua 2DCutAhead2.0 (moi 1 giay)
    $tick++
    if ($tick -ge 2) {
        $tick = 0
        try {
            [uint32]$fgPid = 0
            $title = [WinTitleReader]::GetActiveWindowInfo([ref]$fgPid)
            if ($fgPid -gt 0 -and -not [string]::IsNullOrWhiteSpace($title) -and $title -ne $lastWinTitle) {
                $proc = Get-Process -Id $fgPid -ErrorAction SilentlyContinue
                if ($proc -and $proc.Name -match '2DCutAhead|VisualProcessEditor|NestMTNG') {
                    $lastWinTitle = $title
                    $now = Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff'
                    Write-UsageRow $now 'WindowFocus' $proc.Name $title ''
                }
            }
        } catch {}
    }

    Start-Sleep -Milliseconds 500
}
