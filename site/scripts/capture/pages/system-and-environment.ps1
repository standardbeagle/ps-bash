# Fixture and commands for commands/system-and-environment.mdx. Run with ../run.ps1 system-and-environment.
# Bash blocks run through the ps-bash release ($PsBashExe).
# env, hostname, id, uname and which print machine-dependent values: the page shows excerpts.
$root = Join-Path $env:TEMP "doccap-system-and-environment-$(Get-Random)"
New-Item -ItemType Directory $root -Force | Out-Null; Set-Location $root
[IO.File]::WriteAllText("$root/names.txt", "bob`nAlice`ncarol`nDave`n")

function Invoke-Sh([string]$c) { "`$ $c"; & $PsBashExe -c $c 2>&1 | ForEach-Object { "$_" }; "[exit $LASTEXITCODE]" }

"=== env"
Invoke-Sh 'env LANG=C sort names.txt'
Invoke-Sh "env | grep -c '^PS'"
"=== date"
Invoke-Sh "date -u -d @0; date -u -d @0 '+%F %T'"
Invoke-Sh "date -d '2025-12-25' +%A; date -d '2025-12-25 -1 day' +%F"
Invoke-Sh "touch -d '2024-03-01 12:00:00' notes.txt; date -r notes.txt '+%F %T'"
"=== identity"
Invoke-Sh 'whoami'
Invoke-Sh 'id -u -n'
Invoke-Sh 'uname -s'
Invoke-Sh 'uname -a'
Invoke-Sh 'which git; which ls grep'
"=== alias"
Invoke-Sh "alias ll='ls -la'`nalias ll`nunalias ll"
Set-Location $env:TEMP
Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
"=== END"
