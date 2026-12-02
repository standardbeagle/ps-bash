# Fixture and commands for commands/file-listing.mdx (ls, find, stat, tree, du). Run with ../run.ps1 file-listing.
# Bash blocks run through the ps-bash release ($PsBashExe); PowerShell blocks through the Gallery module.
$root = Join-Path $env:TEMP "doccap-file-listing-$(Get-Random)"
New-Item -ItemType Directory $root -Force | Out-Null
$demo = Join-Path $root 'demo'
New-Item -ItemType Directory $demo, "$demo/src", "$demo/tests" -Force | Out-Null
Set-Location $demo
# A file of exactly $n bytes: 64-byte lines of 'x' ending in LF, the last line cut to fit.
function New-Sized([string]$path, [int]$n) {
  $line = ('x' * 63) + "`n"
  $text = ($line * [math]::Ceiling($n / 64)).Substring(0, $n)
  [IO.File]::WriteAllText((Join-Path $demo $path), $text)
}
New-Sized README.md 1084
New-Sized install.ps1 2600
New-Sized setup.ps1 700
New-Sized src/build.ps1 2048
New-Sized src/PsBash.psd1 512
New-Sized src/PsBash.psm1 150000
New-Sized src/PsBash.Format.ps1xml 4096
New-Sized tests/run.Tests.ps1 300
# Every entry, the folder and its parent modified at the same fixed time.
$when = [datetime]'2026-11-02 09:30:00'
Get-ChildItem $root -Recurse -Force | ForEach-Object { $_.LastWriteTime = $when }
(Get-Item $root).LastWriteTime = $when

function Invoke-Sh([string]$c) { "`$ $c"; & $PsBashExe -c $c 2>&1 | ForEach-Object { "$_" }; "[exit $LASTEXITCODE]" }

"=== ls"
Invoke-Sh 'ls -la'
Invoke-Sh 'ls -lSh'
. $CapRun '$f = ls -l README.md'
. $CapRun '$f.Name'
. $CapRun '$f.SizeBytes'
. $CapRun '$f.Permissions'
. $CapRun '$files = ls -l | Where-Object Name; $files.Count'
. $CapRun '$scripts = ls -l | grep ''\.ps1$'' | sort -k5 -n'
. $CapRun '$scripts[-1].SizeBytes'
"=== find"
Invoke-Sh "find . -name '*.ps1' | sort"
Invoke-Sh 'find . -type f -size +1M'
Invoke-Sh 'find . -type f -size +100k'
Invoke-Sh "find . -type f -printf '%s\t%p\n' | sort -n | tail -n 3"
. $CapRun '$big = find . -type f -size +100k'
. $CapRun '$big | ForEach-Object { "$($_.Name): $($_.SizeBytes) bytes" }'
"=== stat"
Invoke-Sh "stat -c '%s %a %A %F %n' README.md"
Invoke-Sh "stat --printf='%n\t%s\n' README.md src"
Invoke-Sh 'stat -t README.md'
Invoke-Sh 'stat README.md'
. $CapRun '$info = stat README.md'
. $CapRun '$info.OctalPerms'
. $CapRun '$info.MtimeEpoch'
"=== tree"
Invoke-Sh 'tree src'
Invoke-Sh "tree -L 2 -I 'node_modules|bin|obj' ."
Invoke-Sh 'tree -d --dirsfirst --noreport .'
. $CapRun '(tree . | Where-Object { $_.IsDirectory -and $_.Name }).Name'
"=== du"
Invoke-Sh 'du -sh .'
Invoke-Sh 'du -h -c -d 1 .'
Invoke-Sh 'du -d 1 . | sort -rn | head -n 5'
Invoke-Sh 'du -a . | sort -rn | head -n 10'
. $CapRun '(du -s src).SizeBytes'
. $CapRun 'du -a src | Where-Object { Test-Path $_.Path -PathType Leaf } | Sort-Object SizeBytes -Descending | Select-Object -First 5'
"=== bridge"
. $CapRun '$large = ls -l src | grep ''\.psm1$'' | sort -k5 -rn'
. $CapRun '$large[0].Name'
. $CapRun '$large[0].SizeBytes'
Set-Location $env:TEMP
Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
"=== END"
