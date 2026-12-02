# Shell-mode blocks: core-concepts (flag errors, a cmdlet at the end of a pipe, PSBASH_DEBUG
# transpiler output) and getting-started-shell (count-errors.sh). Run with ../run.ps1 shell-blocks.
$root = Join-Path $env:TEMP 'doccap-shell'; Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
New-Item -ItemType Directory $root | Out-Null; Set-Location $root
Set-Content notes.txt 'buy milk', 'call the vet'
function Invoke-Sh([string]$c) { "`$ $c"; & $PsBashExe -c $c 2>&1 | ForEach-Object { "$_" }; "[exit $LASTEXITCODE]" }

"=== core-concepts: how a cmdlet parses its flags"
Invoke-Sh "echo -e 'a\tb'; echo -E 'a\tb'"
Invoke-Sh 'grep --bogus x'
Invoke-Sh 'mkdir --context x'
Invoke-Sh 'mkdir --par -v a/b'

"=== core-concepts: where objects become text"
Invoke-Sh 'ls -l notes.txt | ConvertTo-Json'
$env:PSBASH_DEBUG = '1'
foreach ($c in 'head -n 3 notes.txt', 'ls -la | grep notes | sort -k5 -n', "echo -E 'a\tb'",
               'ls -l > list.txt', 'ls -l | findstr notes', 'ls -l | grep notes | ConvertTo-Json', 'echo "cwd=$(pwd)"') {
  "## $c"; & $PsBashExe -c $c 2>&1 | ForEach-Object { "$_" }
}
Remove-Item Env:PSBASH_DEBUG

"=== getting-started-shell: count-errors.sh"
New-Item -ItemType Directory logs | Out-Null
Set-Content logs/app.log '2026-11-02 ERROR db timeout', '2026-11-02 INFO started', '2026-11-03 ERROR db refused', '2026-11-03 ERROR auth expired'
@'
#!/usr/bin/env bash
set -euo pipefail

# grep -c prints the count and exits 0 when it found a match, 1 when it found
# none, and 2 when it could not read the file.
count_errors() {
  local n status=0
  n=$(grep -c ERROR "$1") || status=$?
  if (( status > 1 )); then
    return "$status"
  fi
  printf '%s\n' "$n"
}

for f in logs/*.log; do
  n=$(count_errors "$f")
  printf '%s: %s errors\n' "$f" "$n"
done
'@ | Set-Content count-errors.sh
& $PsBashExe count-errors.sh 2>&1 | ForEach-Object { "$_" }; "[exit $LASTEXITCODE]"

Set-Location $env:TEMP; Remove-Item -Recurse -Force $root
