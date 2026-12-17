# Ghi log chi tiet 1 phien "Cat thuc te" cua 2DCutAhead2.0 (100% chi doc, an toan tuyet doi)
$ErrorActionPreference = 'SilentlyContinue'

$LogSource = 'C:\RaytoolSoftware\2DCutAhead2.0\Logs\AheadLog.txt'
$OutDir    = Split-Path -Parent $MyInvocation.MyCommand.Path
$Stamp     = Get-Date -Format 'yyyy-MM-dd_HHmm'
$OutFile   = Join-Path $OutDir "cat_thuc_te_$Stamp.txt"

Add-Type @"
using System;
using System.Text;
using System.Runtime.InteropServices;
public class CatThucTeWin {
    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    public static string GetActive(out uint pid) {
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

$header = @"
============================================================
  LOG CAT THUC TE - 2DCutAhead2.0
  Bat dau ghi: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')
  File log   : $OutFile
============================================================

"@
[System.IO.File]::WriteAllText($OutFile, $header, [System.Text.UTF8Encoding]::new($true))

function Log-Line([string]$tag, [string]$msg) {
    $now = Get-Date -Format 'HH:mm:ss.fff'
    $row = "[$now] [$tag] $msg"
    [System.IO.File]::AppendAllText($OutFile, "$row`r`n", [System.Text.Encoding]::UTF8)
    Write-Host $row
}

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  DANG GHI LOG CAT THUC TE (100% chi doc - An toan)" -ForegroundColor Green
Write-Host "  Luu tai: $OutFile" -ForegroundColor Yellow
Write-Host "  Hay thao tac cat binh thuong, xong bam Ctrl+C de ket thuc." -ForegroundColor Yellow
Write-Host "============================================================" -ForegroundColor Cyan

$lastPos = 0
if (Test-Path $LogSource) { $lastPos = (Get-Item $LogSource).Length }
$lastWin = ''

while ($true) {
    # 1. Doc tat ca tin hieu quan trong tu AheadLog.txt (bo qua nhieu OPCWrite/ThriftOp/Capacitance lap)
    if (Test-Path $LogSource) {
        try {
            $fi = Get-Item $LogSource
            if ($fi.Length -lt $lastPos) { $lastPos = 0 }
            if ($fi.Length -gt $lastPos) {
                $fs = [System.IO.File]::Open($LogSource, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
                $fs.Seek($lastPos, [System.IO.SeekOrigin]::Begin) | Out-Null
                $sr = [System.IO.StreamReader]::new($fs, [System.Text.Encoding]::UTF8)
                while (($line = $sr.ReadLine()) -ne $null) {
                    if ($line -match 'OPCWrite@|ThriftOp@|Capacitance::') { continue }
                    if ($line -match '\|(INFO|WARN|ERROR|FATAL)\s*\|([^@]*)@[^@]*@(.*)$') {
                        $cat = $matches[2].Trim()
                        if (-not $cat) { $cat = $matches[1].Trim() }
                        $msg = $matches[3].Trim()
                        if ($cat -eq 'LogStack') { continue }
                        Log-Line $cat $msg
                    }
                }
                $lastPos = $fs.Position
                $sr.Close()
                $fs.Close()
            }
        } catch {}
    }

    # 2. Theo doi cua so / hop thoai dang mo (Zero Reference, Modify Size, Transform, Edge, Home, Layer...)
    try {
        [uint32]$pid = 0
        $title = [CatThucTeWin]::GetActive([ref]$pid)
        if ($pid -gt 0 -and -not [string]::IsNullOrWhiteSpace($title) -and $title -ne $lastWin) {
            $proc = Get-Process -Id $pid -ErrorAction SilentlyContinue
            if ($proc -and $proc.Name -match '2DCutAhead|VisualProcessEditor|NestMTNG') {
                $lastWin = $title
                Log-Line 'WINDOW' "$($proc.Name) -> `"$title`""
            }
        }
    } catch {}

    Start-Sleep -Milliseconds 250
}
