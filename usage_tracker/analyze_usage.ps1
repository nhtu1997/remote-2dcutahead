# Tong hop thong ke thao tac 2DCutAhead2.0 (tu usage_log.csv + lich su AheadLog)
param(
    [int]$HistoryDays = 15
)

$OutDir     = Split-Path -Parent $MyInvocation.MyCommand.Path
$CsvFile    = Join-Path $OutDir 'usage_log.csv'
$ReportFile = Join-Path $OutDir 'usage_summary.txt'
$LogDir     = 'C:\RaytoolSoftware\2DCutAhead2.0\Logs'

$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine("============================================================")
[void]$sb.AppendLine("  BAO CAO THONG KE THAO TAC 2DCutAhead2.0")
[void]$sb.AppendLine("  Thoi gian tao: $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')")
[void]$sb.AppendLine("============================================================")
[void]$sb.AppendLine("")

# Phan 1: Tu file theo doi truc tiep usage_log.csv
if (Test-Path $CsvFile) {
    $rows = Import-Csv $CsvFile -Encoding UTF8
    [void]$sb.AppendLine("[PHAN 1] DU LIEU THEO DOI TRUC TIEP (usage_log.csv): $($rows.Count) dong")
    if ($rows.Count -gt 0) {
        [void]$sb.AppendLine("  Tu: $($rows[0].Timestamp)  ->  Den: $($rows[-1].Timestamp)")
        [void]$sb.AppendLine("")

        [void]$sb.AppendLine("  --- Top Lenh dieu khien (Command) ---")
        $rows | Where-Object { $_.Category -eq 'Command' } |
            Group-Object { "$($_.Action) [$($_.Source)]" } |
            Sort-Object Count -Descending | Select-Object -First 25 |
            ForEach-Object { [void]$sb.AppendLine(("  {0,6}  {1}" -f $_.Count, $_.Name)) }

        [void]$sb.AppendLine("")
        [void]$sb.AppendLine("  --- Top Thao tac he thong & HMI ---")
        $rows | Where-Object { $_.Category -in @('Operation','HMI_Action') } |
            Group-Object Action |
            Sort-Object Count -Descending | Select-Object -First 25 |
            ForEach-Object { [void]$sb.AppendLine(("  {0,6}  {1}" -f $_.Count, $_.Name)) }

        [void]$sb.AppendLine("")
        [void]$sb.AppendLine("  --- Top Cua so / Hop thoai da mo tren 2DCutAhead2.0 ---")
        $rows | Where-Object { $_.Category -eq 'WindowFocus' } |
            Group-Object Action |
            Sort-Object Count -Descending | Select-Object -First 20 |
            ForEach-Object { [void]$sb.AppendLine(("  {0,6}  {1}" -f $_.Count, $_.Name)) }

        [void]$sb.AppendLine("")
        [void]$sb.AppendLine("  --- Top Canh bao / Loi (Alarm) ---")
        $rows | Where-Object { $_.Category -eq 'Alarm' } |
            Group-Object { "$($_.Action): $($_.Detail)" } |
            Sort-Object Count -Descending | Select-Object -First 15 |
            ForEach-Object { [void]$sb.AppendLine(("  {0,6}  {1}" -f $_.Count, $_.Name)) }
    } else {
        [void]$sb.AppendLine("  (Chua co du lieu moi - hay chay Start_Tracker.bat de bat dau ghi)")
    }
} else {
    [void]$sb.AppendLine("[PHAN 1] Chua co file usage_log.csv (hay chay Start_Tracker.bat)")
}

# Phan 2: Tu lich su AheadLog co san
[void]$sb.AppendLine("")
[void]$sb.AppendLine("============================================================")
[void]$sb.AppendLine("[PHAN 2] TONG HOP TU LICH SU AHEADLOG ($HistoryDays FILE GAN NHAT)")
[void]$sb.AppendLine("============================================================")

if (Test-Path $LogDir) {
    $files = Get-ChildItem (Join-Path $LogDir 'AheadLog*.txt') | Sort-Object LastWriteTime -Descending | Select-Object -First $HistoryDays
    $cmds = @{}
    $alarms = @{}
    foreach ($f in $files) {
        $sr = [System.IO.StreamReader]::new($f.FullName, [System.Text.Encoding]::UTF8)
        while (($line = $sr.ReadLine()) -ne $null) {
            if ($line.Contains('MachineStateAndCmd') -and $line -match 'Cmd:([^,\s]+),cmdSource([^\s]+)') {
                $k = "$($matches[1]) [$($matches[2])]"
                $cmds[$k] = $cmds[$k] + 1
            } elseif ($line.Contains('MachineWarnCommon@') -and $line -match 'MachineWarnCommon@[^@]+@(\d+)\|\d+\|Active\|(.+)$') {
                $k = "ID $($matches[1]): $($matches[2].Trim())"
                $alarms[$k] = $alarms[$k] + 1
            }
        }
        $sr.Close()
    }

    [void]$sb.AppendLine("  --- Top 25 Lenh dieu khien ---")
    $cmds.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 25 |
        ForEach-Object { [void]$sb.AppendLine(("  {0,6}  {1}" -f $_.Value, $_.Name)) }

    [void]$sb.AppendLine("")
    [void]$sb.AppendLine("  --- Top 15 Canh bao / Loi (Alarm) ---")
    $alarms.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 15 |
        ForEach-Object { [void]$sb.AppendLine(("  {0,6}  {1}" -f $_.Value, $_.Name)) }
}

[System.IO.File]::WriteAllText($ReportFile, $sb.ToString(), [System.Text.UTF8Encoding]::new($true))
Write-Host "Da tao bao cao tai: $ReportFile" -ForegroundColor Green
Get-Content $ReportFile -Encoding UTF8
