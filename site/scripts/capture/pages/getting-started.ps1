# Fixture and commands for the page's output blocks. Run with ../run.ps1 getting-started.
# The page's first two lines create a fresh, uniquely named folder under the temp directory and enter it.
$practice = Join-Path ([IO.Path]::GetTempPath()) "ps-bash-practice-$(Get-Random)"
Set-Location (New-Item -ItemType Directory $practice -ErrorAction Stop)
mkdir -p logs
Set-Content notes.txt 'alpha', 'TODO: write tests', 'beta'
Set-Content logs/app.log '2026-11-02 ERROR db timeout', '2026-11-02 INFO started',
                         '2026-11-03 ERROR db refused', '2026-11-03 ERROR auth expired'
Set-Content package.json '{"name":"practice","version":"1.2.0","deps":["jq","sed"]}'
. $CapRun 'ls -l'
. $CapRun 'grep -n ERROR logs/app.log'
. $CapRun "cat logs/app.log | grep ERROR | wc -l"
. $CapRun '$dir = ls -l | Where-Object IsDirectory'
. $CapRun '$dir.PSObject.TypeNames[0]'
. $CapRun '$dir.Name'
. $CapRun 'ls -l | Where-Object SizeBytes -gt 40 | ForEach-Object Name'
. $CapRun 'ls -l | grep json'
. $CapRun '(ls -l | grep json).PSObject.TypeNames[0]'
. $CapRun '(ls -l | grep json).SizeBytes'
. $CapRun '$m = grep -n ERROR logs/app.log'
. $CapRun '$m[0].PSObject.TypeNames[0]'
. $CapRun "`$m.LineNumber -join ','"
. $CapRun "`$m | Group-Object { `$_.Line.Split(' ')[3] } | Select-Object Count, Name"
. $CapRun "`$c = cat logs/app.log | grep ERROR | cut -d' ' -f4"
. $CapRun '$c'
. $CapRun '$c[0].GetType().FullName'
. $CapRun "cat logs/app.log | awk '`$2 == `"ERROR`" {print `$1}' | sort | uniq -c"
. $CapRun "cat package.json | jq -r '.deps[]'"
. $CapRun 'grep --help | head -n 2'
. $CapRun "printf '%s\n' a b > f; (Get-Content f).Count"
. $CapRun "du -sh *"
Set-Location ~; Remove-Item -Recurse -Force $practice
