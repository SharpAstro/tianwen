# Waits for the running generator (pid given) to stop at its session boundary, clears the stop file and starts the
# eighth version (teacher-plates8.sh: the rule "med" = teacher_combine.py --off med, then fill-digs, no core
# protection, plates under E:/tianwen-scratch/h4/teacher-med). The owner loosened the purity guard on 2026-11-28, so
# the teacher is the form that takes every compact star any member found off the bright nebula.
# Detached from the PowerShell tool; log restart-generator.log.
param([Parameter(Mandatory)] [int]$OldPid)
$log = 'C:/temp/e2/h4/restart-generator.log'
function Say([string]$m) { "$(Get-Date -Format o) $m" | Add-Content $log }
Say "waiting for pid $OldPid"
$deadline = (Get-Date).AddHours(6)
while (Get-Process -Id $OldPid -ErrorAction SilentlyContinue) {
    if ((Get-Date) -gt $deadline) { Say "pid $OldPid still running after 6 hours; giving up"; return }
    Start-Sleep -Seconds 10
}
Remove-Item 'C:/temp/e2/h4/teacher.stop' -ErrorAction SilentlyContinue
$p = Start-Process -FilePath 'C:\Program Files\Git\bin\bash.exe' -ArgumentList 'C:/temp/e2/h4/teacher-plates8.sh' -NoNewWindow -PassThru `
    -RedirectStandardOutput 'C:/temp/e2/h4/teacher-plates8.out' -RedirectStandardError 'C:/temp/e2/h4/teacher-plates8.err'
Say "started teacher-plates8.sh as pid $($p.Id)"
$p.Id | Set-Content 'C:/temp/e2/h4/teacher-plates8.pid'
