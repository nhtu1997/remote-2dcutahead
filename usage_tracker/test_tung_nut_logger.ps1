# Per-Button Signal & UI Logger for 2DCutAhead2.0
# Ghi log RIENG cho tung nut: AheadLog + Modbus Mode/State/ToaDo + Click chuot + Popup/Control UIA

$ErrorActionPreference = "SilentlyContinue"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type @"
using System;
using System.Runtime.InteropServices;
public class BtnTrackerWin {
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
"@
[BtnTrackerWin]::SetProcessDPIAware() | Out-Null

$AheadLog = "C:\RaytoolSoftware\2DCutAhead2.0\Logs\AheadLog.txt"
$OutDir = Join-Path $PSScriptRoot "button_logs"
if (-not (Test-Path $OutDir)) { New-Item -ItemType Directory -Path $OutDir -Force | Out-Null }

$Buttons = @(
    @{ Id = 1;  Group = "DIEU KHIEN"; Code = "Start";          Name = "Bat dau (Start)" },
    @{ Id = 2;  Group = "DIEU KHIEN"; Code = "Pause";          Name = "Tam dung (Pause)" },
    @{ Id = 3;  Group = "DIEU KHIEN"; Code = "Resume";         Name = "Tiep tuc (Resume / Pt CONT)" },
    @{ Id = 4;  Group = "DIEU KHIEN"; Code = "Stop";           Name = "Dung (Stop)" },
    @{ Id = 5;  Group = "DIEU KHIEN"; Code = "Shutter";        Name = "Cua quang (Shutter)" },
    @{ Id = 6;  Group = "DIEU KHIEN"; Code = "Back";           Name = "Lui (Back)" },
    @{ Id = 7;  Group = "DIEU KHIEN"; Code = "Forward";        Name = "Tien (Forward)" },
    @{ Id = 8;  Group = "DIEU KHIEN"; Code = "ClearALM";       Name = "Xoa loi (Clear ALM)" },
    @{ Id = 9;  Group = "DIEU KHIEN"; Code = "EdgeSeek_Fn";    Name = "Tim canh (Fn + Edge Seek tren Remote)" },
    @{ Id = 10; Group = "DIEU KHIEN"; Code = "Frame_Fn";       Name = "Chay vien (Fn + Frame)" },
    @{ Id = 11; Group = "DIEU KHIEN"; Code = "DryRun_Fn";      Name = "Chay kho (Fn + Dry Run)" },
    @{ Id = 12; Group = "DIEU KHIEN"; Code = "ReturnZero_Fn";  Name = "Ve goc (Fn + Return 0 / Zero)" },
    @{ Id = 13; Group = "DIEU KHIEN"; Code = "CAP_Calib";      Name = "Can chinh dau cat (CAP Calib)" },
    @{ Id = 14; Group = "DIEU KHIEN"; Code = "Jog_XY";         Name = "Di chuyen X+ X- Y+ Y-" },
    @{ Id = 15; Group = "DIEU KHIEN"; Code = "Jog_Z";          Name = "Nang / Ha Z+ Z-" },
    @{ Id = 16; Group = "DIEU KHIEN"; Code = "Fast_Step";      Name = "Nhanh (Fast) / Buoc (Step)" },
    @{ Id = 17; Group = "DIEU KHIEN"; Code = "Blow_Aim_Dot";   Name = "Thoi khi / Den do / Ban diem / Follow" },
    @{ Id = 18; Group = "DIEU KHIEN"; Code = "SafePos";        Name = "Ve Diem An Toan (3-4 goc ban cat)" },

    @{ Id = 19; Group = "MAN HINH";   Code = "Layer_Steel";    Name = "Mo Layer & Import thong so thep" },
    @{ Id = 20; Group = "MAN HINH";   Code = "Scale";          Name = "Scale kich thuoc (Rong x Cao + Khoa)" },
    @{ Id = 21; Group = "MAN HINH";   Code = "Import_File";    Name = "Chon & Nap Ban ve (.txt/.dxf)" },
    @{ Id = 22; Group = "MAN HINH";   Code = "Transform";      Name = "Xoay / Lat hinh (45/90/180/Flip)" },
    @{ Id = 23; Group = "MAN HINH";   Code = "Shape_Rect";     Name = "Tao hinh Vuong / Chu nhat (vd 150x200)" },
    @{ Id = 24; Group = "MAN HINH";   Code = "Shape_Circle";   Name = "Tao hinh Tron (nhap duong kinh)" },
    @{ Id = 25; Group = "MAN HINH";   Code = "EdgeDetect_UI";  Name = "Edge Detect (Auto / Manual P1-P2 / Tron)" },
    @{ Id = 26; Group = "MAN HINH";   Code = "ZeroRef";        Name = "Goc Zero Ref (9 vi tri)" },
    @{ Id = 27; Group = "MAN HINH";   Code = "New_Drawing";    Name = "Tao moi ban ve (New)" },
    @{ Id = 28; Group = "MAN HINH";   Code = "Hotkeys_All";    Name = "Phim tat (Ctrl+O, Ctrl+A, Del, Ctrl+Q, Ctrl+Z, Enter, Zoom)" }
)

function Read-ModbusSnap {
    try {
        $tcp = New-Object System.Net.Sockets.TcpClient
        $ar = $tcp.BeginConnect("127.0.0.1", 502, $null, $null)
        if (-not $ar.AsyncWaitHandle.WaitOne(300, $false) -or -not $tcp.Connected) { $tcp.Close(); return $null }
        $tcp.EndConnect($ar)
        $tcp.ReceiveTimeout = 400
        $ns = $tcp.GetStream()

        $req = [byte[]]@(0,1,0,0,0,6,1,4,0,0,0,26)
        $ns.Write($req, 0, 12)
        $hdr = New-Object byte[] 9
        $got = 0; while ($got -lt 9) { $n = $ns.Read($hdr, $got, 9 - $got); if ($n -le 0) { $tcp.Close(); return $null }; $got += $n }
        $len = $hdr[8]
        $pay = New-Object byte[] $len
        $got = 0; while ($got -lt $len) { $n = $ns.Read($pay, $got, $len - $got); if ($n -le 0) { $tcp.Close(); return $null }; $got += $n }

        $ir = New-Object uint16[] 26
        for ($i = 0; $i -lt 26; $i++) { $ir[$i] = [uint16](($pay[$i*2] -shl 8) -bor $pay[$i*2+1]) }

        $tcp.Close()

        function ToF([uint16]$u0, [uint16]$u1) {
            $b = [byte[]]@([byte]($u0 -shr 8), [byte]($u0 -band 255), [byte]($u1 -shr 8), [byte]($u1 -band 255))
            $v = [BitConverter]::ToSingle($b, 0)
            if ([Single]::IsNaN($v) -or [Single]::IsInfinity($v)) { return 0 }
            return [Math]::Round($v, 2)
        }

        return [PSCustomObject]@{
            Mode  = [int]$ir[0]
            State = [int]$ir[1]
            Power = [int]$ir[2]
            Prog  = ToF $ir[10] $ir[11]
            X     = ToF $ir[12] $ir[13]
            Y     = ToF $ir[14] $ir[15]
            Z     = ToF $ir[16] $ir[17]
            F     = ToF $ir[18] $ir[19]
        }
    } catch { return $null }
}

function Get-2DCutRect {
    $p = Get-Process -Name "2DCutAhead2.0" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($p -and $p.MainWindowHandle -ne [IntPtr]::Zero) {
        $r = New-Object BtnTrackerWin+RECT
        if ([BtnTrackerWin]::GetWindowRect($p.MainWindowHandle, [ref]$r)) {
            $sc = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
            $wr = [System.Drawing.Rectangle]::FromLTRB($r.Left, $r.Top, $r.Right, $r.Bottom)
            return [System.Drawing.Rectangle]::Intersect($wr, $sc)
        }
    }
    return [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
}

function Get-2DCutDialogs {
    $res = @()
    $p = Get-Process -Name "2DCutAhead2.0" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $p) { return $res }
    $pid2d = $p.Id
    $mainHwnd = $p.MainWindowHandle
    try {
        $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Window)
        $wins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
        foreach ($w in $wins) {
            try {
                if ($w.Current.ProcessId -eq $pid2d -and $w.Current.NativeWindowHandle -ne [int]$mainHwnd) {
                    $res += $w
                }
            } catch {}
        }
        if ($mainHwnd -ne [IntPtr]::Zero) {
            $root = [System.Windows.Automation.AutomationElement]::FromHandle($mainHwnd)
            $sub = $root.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
            foreach ($w in $sub) { $res += $w }
        }
    } catch {}
    return $res
}

function Dump-DialogControls($winEl) {
    $lines = New-Object System.Collections.Generic.List[string]
    try {
        $title = $winEl.Current.Name
        $br = $winEl.Current.BoundingRectangle
        $lines.Add("  [POPUP] Title='$title' Rect=($([int]$br.Left),$([int]$br.Top),$([int]$br.Width)x$([int]$br.Height))")
        $all = $winEl.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        $cnt = 0
        foreach ($el in $all) {
            if ($cnt -ge 60) { break }
            try {
                $ct = $el.Current.ControlType.ProgrammaticName -replace '^ControlType\.',''
                if ($ct -in @('Button','Edit','RadioButton','CheckBox','ComboBox','MenuItem','TabItem')) {
                    $nm = $el.Current.Name
                    $aid = $el.Current.AutomationId
                    $r = $el.Current.BoundingRectangle
                    if ($r.Width -gt 4 -and $r.Height -gt 4) {
                        $cx = [int]($r.Left + $r.Width / 2)
                        $cy = [int]($r.Top + $r.Height / 2)
                        $lines.Add("    - [$ct] Name='$nm' Id='$aid' Center=($cx,$cy) Size=$([int]$r.Width)x$([int]$r.Height)")
                        $cnt++
                    }
                }
            } catch {}
        }
    } catch {}
    return $lines
}

function Show-Menu {
    Clear-Host
    Write-Host "========================================================================" -ForegroundColor Cyan
    Write-Host "  BO GHI LOG RIENG TUNG NUT — 2DCutAhead2.0 (Remote & Man hinh CAD)" -ForegroundColor Cyan
    Write-Host "  Thu muc luu log: $OutDir" -ForegroundColor DarkGray
    Write-Host "========================================================================" -ForegroundColor Cyan
    Write-Host ""
    Write-Host "  --- NHOM 1: BANG DIEU KHIEN (Tab Dieu khien / Remote vat ly) ---" -ForegroundColor Yellow
    foreach ($b in ($Buttons | Where-Object { $_.Group -eq "DIEU KHIEN" })) {
        Write-Host ("   [{0,2}] {1}" -f $b.Id, $b.Name)
    }
    Write-Host ""
    Write-Host "  --- NHOM 2: MAN HINH & QUY TRINH CAT (Tab Man hinh) ---" -ForegroundColor Green
    foreach ($b in ($Buttons | Where-Object { $_.Group -eq "MAN HINH" })) {
        Write-Host ("   [{0,2}] {1}" -f $b.Id, $b.Name)
    }
    Write-Host ""
    Write-Host "   [99] Nhap ten nut/chuc nang khac tuy y" -ForegroundColor Magenta
    Write-Host "   [ 0] Thoat" -ForegroundColor Red
    Write-Host "========================================================================" -ForegroundColor Cyan
}

while ($true) {
    Show-Menu
    $choice = Read-Host "Chon so thu tu nut ban sap thao tac (vd: 9, 4, 23...)"
    if ($choice -eq "0" -or $choice -eq "q" -or $choice -eq "Q") { break }

    $selCode = ""
    $selName = ""
    $num = 0
    if ([int]::TryParse($choice, [ref]$num)) {
        if ($num -eq 99) {
            $custom = Read-Host "Nhap ten nut (khong dau, vd: TaoHinhVuong)"
            if ([string]::IsNullOrWhiteSpace($custom)) { continue }
            $selCode = ($custom -replace '[^a-zA-Z0-9_-]','_')
            $selName = $custom
        } else {
            $item = $Buttons | Where-Object { $_.Id -eq $num } | Select-Object -First 1
            if (-not $item) { Write-Host "So khong hop le!" -ForegroundColor Red; Start-Sleep -Seconds 1; continue }
            $selCode = ("{0:D2}_{1}" -f $item.Id, $item.Code)
            $selName = $item.Name
        }
    } else {
        continue
    }

    $note = Read-Host "Ghi chu ngan (Enter de bo qua, vd: 'Bam tren Remote' hoac 'Bam tren 2DCut')"
    $stamp = Get-Date -Format "yyyyMMdd_HHmmss"
    $logFile = Join-Path $OutDir ("${selCode}_${stamp}.txt")

    # Baseline before recording
    $startLogPos = 0
    if (Test-Path $AheadLog) { $startLogPos = (Get-Item $AheadLog).Length }
    $snapBefore = Read-ModbusSnap
    $seenDlgs = New-Object 'System.Collections.Generic.HashSet[string]'
    foreach ($d in (Get-2DCutDialogs)) { try { [void]$seenDlgs.Add($d.Current.Name + "|" + $d.Current.NativeWindowHandle) } catch {} }

    $events = New-Object System.Collections.Generic.List[string]
    $startTime = Get-Date

    Write-Host ""
    Write-Host ">>> [DANG GHI] $selName" -ForegroundColor Red
    Write-Host ">>> Hay chuyen sang 2DCutAhead2.0 hoac bam tren Remote vat ly ngay bay gio!" -ForegroundColor Yellow
    Write-Host ">>> Khi thao tac XONG nut nay, quay lai cua so nay va bam phim [ENTER] de DUNG GHI." -ForegroundColor Cyan

    # Clear buffered keys
    while ([Console]::KeyAvailable) { [void][Console]::ReadKey($true) }

    $prevLmb = $false
    $prevMode = if ($snapBefore) { $snapBefore.Mode } else { -1 }
    $prevState = if ($snapBefore) { $snapBefore.State } else { -1 }
    $prevX = if ($snapBefore) { $snapBefore.X } else { 0 }
    $prevY = if ($snapBefore) { $snapBefore.Y } else { 0 }
    $prevZ = if ($snapBefore) { $snapBefore.Z } else { 0 }
    $tick = 0

    while ($true) {
        if ([Console]::KeyAvailable) {
            $k = [Console]::ReadKey($true)
            if ($k.Key -eq [ConsoleKey]::Enter) { break }
        }

        $nowStr = Get-Date -Format "HH:mm:ss.fff"

        # 1. Detect left mouse click on 2DCutAhead2.0
        $lmbDown = (([BtnTrackerWin]::GetAsyncKeyState(0x01) -band 0x8000) -ne 0)
        if ($lmbDown -and -not $prevLmb) {
            $pt = New-Object BtnTrackerWin+POINT
            [BtnTrackerWin]::GetCursorPos([ref]$pt) | Out-Null
            $wr = Get-2DCutRect
            $dxL = $pt.X - $wr.Left
            $dxR = $wr.Right - $pt.X
            $dyT = $pt.Y - $wr.Top
            $events.Add("[$nowStr] MOUSE_CLICK Screen=($($pt.X),$($pt.Y)) RelLeft=($dxL,$dyT) RelRight=(R-$dxR,T+$dyT)")
        }
        $prevLmb = $lmbDown

        # 2. Poll Modbus every ~150ms for Mode/State/Coord changes
        $tick++
        if ($tick % 3 -eq 0) {
            $s = Read-ModbusSnap
            if ($s) {
                $changed = ($s.Mode -ne $prevMode) -or ($s.State -ne $prevState) -or
                           ([Math]::Abs($s.X - $prevX) -ge 0.5) -or ([Math]::Abs($s.Y - $prevY) -ge 0.5) -or ([Math]::Abs($s.Z - $prevZ) -ge 0.2)
                if ($changed) {
                    $events.Add("[$nowStr] MODBUS Mode=$($s.Mode) State=$($s.State) X=$($s.X) Y=$($s.Y) Z=$($s.Z) F=$($s.F) Pow=$($s.Power) Prog=$($s.Prog)%")
                    $prevMode = $s.Mode; $prevState = $s.State; $prevX = $s.X; $prevY = $s.Y; $prevZ = $s.Z
                }
            }
        }

        # 3. Detect newly opened dialogs/popups every ~400ms
        if ($tick % 8 -eq 0) {
            foreach ($d in (Get-2DCutDialogs)) {
                try {
                    $sig = $d.Current.Name + "|" + $d.Current.NativeWindowHandle
                    if ($seenDlgs.Add($sig)) {
                        $events.Add("[$nowStr] NEW_DIALOG_OPENED:")
                        foreach ($dl in (Dump-DialogControls $d)) { $events.Add($dl) }
                    }
                } catch {}
            }
        }

        Start-Sleep -Milliseconds 50
    }

    $endTime = Get-Date
    $snapAfter = Read-ModbusSnap

    # Read new AheadLog.txt delta
    $aheadDelta = New-Object System.Collections.Generic.List[string]
    if (Test-Path $AheadLog) {
        try {
            $fs = New-Object System.IO.FileStream($AheadLog, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, [System.IO.FileShare]::ReadWrite)
            if ($fs.Length -gt $startLogPos) {
                [void]$fs.Seek($startLogPos, [System.IO.SeekOrigin]::Begin)
                $sr = New-Object System.IO.StreamReader($fs, [System.Text.Encoding]::UTF8)
                while ($null -ne ($line = $sr.ReadLine())) {
                    if ($line -match 'OPCWrite@|ThriftOp@') { continue }
                    $aheadDelta.Add($line)
                }
                $sr.Close()
            }
            $fs.Close()
        } catch {}
    }

    # Write final per-button log file
    $out = New-Object System.Collections.Generic.List[string]
    $out.Add("========================================================================")
    $out.Add("BUTTON CODE : $selCode")
    $out.Add("BUTTON NAME : $selName")
    $out.Add("USER NOTE   : $note")
    $out.Add("START TIME  : $($startTime.ToString('yyyy-MM-dd HH:mm:ss.fff'))")
    $out.Add("END TIME    : $($endTime.ToString('yyyy-MM-dd HH:mm:ss.fff'))")
    if ($snapBefore) { $out.Add("MODBUS BEFORE: Mode=$($snapBefore.Mode) State=$($snapBefore.State) X=$($snapBefore.X) Y=$($snapBefore.Y) Z=$($snapBefore.Z) F=$($snapBefore.F)") }
    if ($snapAfter)  { $out.Add("MODBUS AFTER : Mode=$($snapAfter.Mode) State=$($snapAfter.State) X=$($snapAfter.X) Y=$($snapAfter.Y) Z=$($snapAfter.Z) F=$($snapAfter.F)") }
    $out.Add("========================================================================")
    $out.Add("")
    $out.Add("--- [1] SU KIEN CHUOT / MODBUS / HOP THOAI POPUP ($($events.Count) dong) ---")
    foreach ($e in $events) { $out.Add($e) }
    $out.Add("")
    $out.Add("--- [2] TIN HIEU NOI BO AHEADLOG.TXT ($($aheadDelta.Count) dong) ---")
    foreach ($a in $aheadDelta) { $out.Add($a) }

    [System.IO.File]::WriteAllLines($logFile, $out, [System.Text.Encoding]::UTF8)

    Write-Host ""
    Write-Host "[OK] Da luu log rieng: $logFile" -ForegroundColor Green
    Write-Host "     (Su kien UI/Modbus: $($events.Count) dong | AheadLog: $($aheadDelta.Count) dong)" -ForegroundColor DarkGray
    Start-Sleep -Seconds 1
}
