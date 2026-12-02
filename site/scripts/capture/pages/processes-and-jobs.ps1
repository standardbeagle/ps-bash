# Fixture and commands for commands/processes-and-jobs.mdx. Run with ../run.ps1 processes-and-jobs.
# Bash blocks run through the ps-bash release ($PsBashExe); PowerShell blocks through the Gallery module.
# ps and time print machine-dependent values: the page shows excerpts.
$root = Join-Path $env:TEMP "doccap-processes-and-jobs-$(Get-Random)"
New-Item -ItemType Directory $root -Force | Out-Null; Set-Location $root
[IO.File]::WriteAllText("$root/server.sh", "#!/bin/bash`necho listening on 8080`nsleep 1`necho stopped`n")
[IO.File]::WriteAllText("$root/deploy.sh", "#!/bin/bash`necho deploying`n")
[IO.File]::WriteAllText("$root/big.txt", ((1..200000 | ForEach-Object { $_ % 5000 }) -join "`n") + "`n")

function Invoke-Sh([string]$c) { "`$ $c"; & $PsBashExe -c $c 2>&1 | ForEach-Object { "$_" }; "[exit $LASTEXITCODE]" }

"=== ps"
Invoke-Sh 'ps aux --sort=-rss | head -n 5'
. $CapRun '$top = ps aux --sort=-rss | head -n 1'
. $CapRun '$top.PID'
. $CapRun '$top.MemoryMB'
Invoke-Sh 'ps -p 1,$$ -o pid,user,rss,comm'
"=== kill"
Invoke-Sh "sleep 60 &`nkill `$!`nkill -l 15`nkill -l TERM`nkill -0 1234 2>/dev/null && echo running"
"=== nohup"
Invoke-Sh "nohup ./server.sh > server.log 2>&1 &`necho `"started `$!`""
# A detached ps-bash takes a few seconds to start its own host.
Start-Sleep -Seconds 10
Invoke-Sh 'cat server.log'
"=== timeout"
Invoke-Sh 'timeout 0.5 sleep 2; echo $?'
"=== flock"
Invoke-Sh "flock -n deploy.lock ./deploy.sh || echo `"deploy already running`""
"=== time"
Invoke-Sh 'time sort -u big.txt > /dev/null'
Invoke-Sh "TIMEFORMAT='%R s'; time sleep 0.5"
. $CapRun '$t = time sleep 2'
. $CapRun '$t.RealTime.TotalSeconds'
Set-Location $env:TEMP
Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
"=== END"
