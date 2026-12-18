param(
    [string]$ServerDir = $PSScriptRoot
)
$ErrorActionPreference = 'Stop'
$taskName = '2DCutAheadRemoteServer'
$autoBat = Join-Path $ServerDir 'Start_Server_Auto.bat'
$user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name

# Build clean Start-Process argument that handles spaces in folder path safely
$psCmd = "Start-Process -FilePath '$autoBat' -WorkingDirectory '$ServerDir' -WindowStyle Minimized"
$psArg = "-NoProfile -WindowStyle Hidden -Command `"$psCmd`""

$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument $psArg -WorkingDirectory $ServerDir
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet `
    -AllowStartIfOnBatteries `
    -DontStopIfGoingOnBatteries `
    -StartWhenAvailable `
    -ExecutionTimeLimit (New-TimeSpan -Days 0) `
    -MultipleInstances IgnoreNew

Register-ScheduledTask `
    -TaskName $taskName `
    -Action $action `
    -Trigger $trigger `
    -Principal $principal `
    -Settings $settings `
    -Description 'Tu dong bat 2DCutAhead2.0 Remote Bridge Server (Admin) khi khoi dong Windows' `
    -Force | Out-Null

Write-Host "[OK] Da dang ky Task Scheduler: $taskName (User: $user)" -ForegroundColor Green
Write-Host "[OK] Duong dan: $autoBat" -ForegroundColor Cyan
