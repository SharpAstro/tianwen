# Waits for the first R7 seed to leave training: every 30 minutes, asks fetch-batch.ps1 for each of the two jobs' state
# and exits (printing every job's state) once a job is no longer active or its task has completed. Unlike R6's watcher
# (<experiments>/r6/watch-r6-seeds.ps1, of which this is a copy with R7's jobs), a task still waiting for its node
# ("task: active", also what a low-priority node's preemption returns it to) or preparing counts as training, since this
# one starts while the pools are still allocating. Reads only; the fetch also downloads the weights once the container
# holds them. Stop file: <experiments>/r7/watch-r7-seeds.stop
#   pwsh -NoProfile -File <experiments>/r7/watch-r7-seeds.ps1 [-Skip r7baz0,...]   (jobs already ended)
param([string[]]$Skip = @())
$MachinePaths = "$env:TIANWEN_REPO/training/denoise/machine-paths.ps1"
$Skip = @($Skip | ForEach-Object { $_ -split ',' })   # pwsh -File hands "a,b" over as one string
$jobs = @(@('r7baz0', 'r7b_synth32twgm_s0'), @('r7baz1', 'r7b_synth32twgm_s1'))
$fetch = "$env:TIANWEN_REPO/training/azure/fetch-batch.ps1"
for ($i = 0; $i -lt 120; $i++) {
    if (Test-Path "$(& $MachinePaths experiments)/r7/watch-r7-seeds.stop") { 'stop file found'; exit 2 }
    $done = $false
    $report = foreach ($j in $jobs) {
        if ($Skip -contains $j[0]) { continue }
        $out = & pwsh -NoProfile -File $fetch -Tag $j[0] -Name $j[1] -FetchTo "$(& $MachinePaths experiments)/r7/batch-peek" 2>&1 | ForEach-Object { "$_" }
        $jobLine = $out | Where-Object { $_ -like 'job:*' } | Select-Object -First 1
        $taskLine = $out | Where-Object { $_ -like 'task:*' } | Select-Object -First 1
        $step = $out | Where-Object { $_ -match '^\s*step ' } | Select-Object -Last 1
        $training = $taskLine -like 'task: running*' -or $taskLine -like 'task: active*' -or $taskLine -like 'task: preparing*'
        if (-not $jobLine -or $jobLine -notlike 'job: active*' -or -not $training) { $done = $true }
        "$($j[0]): $jobLine | $taskLine | $step"
    }
    "$(Get-Date -Format 'MM-dd HH:mm')"; $report
    if ($done) { 'a seed left training'; exit 0 }
    Start-Sleep -Seconds 1800
}
'gave up after 60 hours'; exit 1
