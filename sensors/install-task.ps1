#Requires -Version 5.1
<#
.SYNOPSIS
  Registers (or removes) the logon task that runs the btop4win-sensors publisher elevated.
.DESCRIPTION
  The publisher needs admin rights to read the Super I/O and SMBus through PawnIO. A scheduled task with
  "highest privileges" starts it at logon without a UAC prompt; btop4win then reads the shared block unelevated.
  Registering such a task needs an elevated shell once.
.EXAMPLE
  .\install-task.ps1 -Exe C:\portable\btop4win\sensors\btop4win-sensors.exe
.EXAMPLE
  .\install-task.ps1 -Uninstall
#>
param(
    [string]$Exe,
    [int]$IntervalMs = 1000,
    [string]$TaskName = 'btop4win-sensors',
    [switch]$Uninstall,
    [switch]$NoStart
)
$ErrorActionPreference = 'Stop'

$principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'Run this script from an elevated PowerShell (registering a task with highest privileges requires admin).'
}

if ($Uninstall) {
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
        Stop-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue
        Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
        Write-Host "Removed task '$TaskName'."
    } else {
        Write-Host "Task '$TaskName' not found."
    }
    return
}

if (-not $Exe) { throw '-Exe is required.' }
$Exe = (Resolve-Path $Exe).Path
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name

$action = New-ScheduledTaskAction -Execute $Exe -Argument "--interval $IntervalMs" -WorkingDirectory (Split-Path $Exe)
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
$taskPrincipal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
    -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -StartWhenAvailable

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Principal $taskPrincipal -Settings $settings `
    -Description 'Publishes LibreHardwareMonitor sensor readings for btop4win (shared memory Global\btop4win-sensors).' -Force | Out-Null
Write-Host "Registered task '$TaskName' for $user -> $Exe --interval $IntervalMs"

if (-not $NoStart) {
    Start-ScheduledTask -TaskName $TaskName
    Start-Sleep -Seconds 3
    $info = Get-ScheduledTaskInfo -TaskName $TaskName
    Write-Host "Started; last result $($info.LastTaskResult) (267009 = running)."
}
