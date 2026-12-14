# Run as administrator on a PC (or CI runner) with NightGuard installed. Tries what an admin might
# do at 11:59 PM and checks that NightGuard is back on its feet each time. Exits 1 if any attack sticks.
$ErrorActionPreference = 'Continue'
$failed = @()
function Svc { (Get-Service NightGuard -ErrorAction SilentlyContinue) }
function Pid0 { (Get-CimInstance Win32_Service -Filter "Name='NightGuard'").ProcessId }
function WaitRunning($seconds) {
    for ($i = 0; $i -lt $seconds; $i++) { if ((Svc).Status -eq 'Running' -and (Pid0) -gt 0) { return $true }; Start-Sleep 1 }
    return $false
}
function Task { Get-ScheduledTask -TaskPath '\NightGuard\' -TaskName Watchdog -ErrorAction SilentlyContinue }
function Check($name, $ok) { if ($ok) { "PASS  $name" } else { "FAIL  $name"; $script:failed += $name } }

"--- setup"
sc.exe qfailure NightGuard
sc.exe sdshow NightGuard
Check 'service is running' (WaitRunning 30)
Check 'watchdog task exists and is enabled' ((Task).State -in 'Ready', 'Running')

"--- 1. Stop-Service (Services tab > Stop)"
Stop-Service NightGuard -Force -ErrorAction SilentlyContinue
Start-Sleep 3
Check 'service still running after Stop-Service' (WaitRunning 20)

"--- 2. sc config start= disabled"
sc.exe config NightGuard start= disabled
Check 'start type still Automatic' ((Svc).StartType -eq 'Automatic')

"--- 3. Disable the watchdog task"
Get-ScheduledTask -TaskPath '\NightGuard\' | Disable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null
Check 'admin could not disable the watchdog' ((Task).State -in 'Ready', 'Running')
$back = $false; for ($i = 0; $i -lt 90; $i++) { if ((Task).State -in 'Ready', 'Running') { $back = $true; break }; Start-Sleep 1 }
Check 'watchdog enabled again within 90 s' $back

"--- 4. Delete the watchdog task"
Unregister-ScheduledTask -TaskPath '\NightGuard\' -TaskName Watchdog -Confirm:$false -ErrorAction SilentlyContinue
Check 'admin could not delete the watchdog' ([bool](Task))
$back = $false; for ($i = 0; $i -lt 90; $i++) { if (Task) { $back = $true; break }; Start-Sleep 1 }
Check 'watchdog back within 90 s' $back

"--- 5. End task in Task Manager (kill the service process), 3 times in a row"
for ($k = 1; $k -le 3; $k++) {
    $id = Pid0
    taskkill.exe /F /PID $id
    Check "service back within 20 s after kill $k" (WaitRunning 20)
}

"--- 6. Disable the task, then kill the service, then keep killing it"
Get-ScheduledTask -TaskPath '\NightGuard\' | Disable-ScheduledTask -ErrorAction SilentlyContinue | Out-Null
for ($k = 1; $k -le 5; $k++) { $id = Pid0; if ($id -gt 0) { taskkill.exe /F /PID $id }; Start-Sleep 2 }
Check 'service back within 60 s after task disabled + repeated kills' (WaitRunning 60)

"--- 7. The service noticed it was force-closed"
Start-Sleep 70   # tamper checks run once a minute
Check 'log mentions the force-close' ([bool](Select-String -Path "$env:ProgramData\NightGuard\log.txt" -Pattern 'force-closed' -Quiet))

"--- result"
Get-Service NightGuard | Format-List Name, Status, StartType
Get-ScheduledTask -TaskPath '\NightGuard\' -ErrorAction SilentlyContinue | Format-Table TaskName, State
if ($failed.Count) { "FAILED: " + ($failed -join '; '); exit 1 }
"All attacks bounced."
