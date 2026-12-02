# Fixture and commands for commands/compression.mdx (gzip, gunzip, zcat, tar). Run with ../run.ps1 compression.
# Bash blocks run through the ps-bash release ($PsBashExe); PowerShell blocks through the Gallery module.
$root = Join-Path $env:TEMP "doccap-compression-$(Get-Random)"
New-Item -ItemType Directory $root -Force | Out-Null; Set-Location $root
function Write-Fixture([string]$path, [string[]]$lines) {
  $full = Join-Path $root $path
  New-Item -ItemType Directory (Split-Path $full) -Force | Out-Null
  [IO.File]::WriteAllText($full, ($lines -join "`n") + "`n")
}
Write-Fixture data.csv (@('id,value') + (1..100 | ForEach-Object { "$_,$($_ * $_)" }))
Write-Fixture readme.txt 'ps-bash demo archive', 'Built from src/ on 2026-11-02.'
Write-Fixture logs/app.log '09:15:01 ERROR db timeout', '09:15:07 INFO started', '09:16:30 ERROR db refused'
Write-Fixture logs/web.log 'GET / 200', 'GET /missing 404'
Write-Fixture logs.txt '09:15:01 ERROR db timeout', '09:15:07 INFO started', '09:16:30 ERROR db refused'
Write-Fixture access.log 'GET / 200', 'GET /about 200', 'GET /old 404', 'GET /favicon.ico 404', 'GET /api 500', 'GET /x 404'
Write-Fixture archive.txt 'kept'
Write-Fixture src/README.md '# demo', 'Run app.js with node.'
Write-Fixture src/app.js "console.log('app');"
Write-Fixture src/util.js 'module.exports = {};'
Write-Fixture src/app.test.ps1 'Describe app { }'
Write-Fixture release/bin/tool.sh '#!/bin/bash', 'echo tool'
Write-Fixture release/doc/notes.txt 'release notes'

function Invoke-Sh([string]$c) { "`$ $c"; & $PsBashExe -c $c 2>&1 | ForEach-Object { "$_" }; "[exit $LASTEXITCODE]" }

"=== FIXTURE (gzip files the examples read)"
Invoke-Sh 'gzip -c data.csv > backup.gz; gzip -c logs.txt > logs.gz; gzip -c archive.txt > archive.gz; gzip readme.txt access.log; tar -cf release.tar release; ls'
"=== gzip"
Invoke-Sh 'gzip -k data.csv'
Invoke-Sh 'ls -l data.csv*'
Invoke-Sh 'gzip -c data.csv | gzip -dc | wc -l'
Invoke-Sh "printf 'hello\nworld\n' | gzip -c | gzip -l"
Invoke-Sh 'gzip -r9 logs/'
Invoke-Sh 'ls logs'
Invoke-Sh 'gzip -t backup.gz && echo ok'
. $CapRun '$info = gzip -l backup.gz | Where-Object CompressedSize'
. $CapRun '$info.CompressedSize'
. $CapRun '$info.UncompressedSize'
. $CapRun '$info.Ratio'
. $CapRun 'gzip -l backup.gz'
"=== gunzip"
Invoke-Sh 'rm data.csv; gunzip data.csv.gz; ls data.csv*'
Invoke-Sh 'gunzip -k archive.gz; ls archive*'
Invoke-Sh "gunzip -c logs.gz | grep 'ERROR'"
"=== zcat"
Invoke-Sh 'zcat readme.txt.gz'
Invoke-Sh "zcat access.log.gz | grep '404' | wc -l"
Invoke-Sh 'gzip -k data.csv; cat data.csv.gz | zcat | head -n 5'
"=== tar"
Invoke-Sh 'tar -czf project.tar.gz src/'
Invoke-Sh 'tar xzf project.tar.gz -C out'
Invoke-Sh 'mkdir out; tar xzf project.tar.gz -C out; find out | sort'
Invoke-Sh 'tar -cf - src | tar -tf -'
Invoke-Sh 'tar -cvzf project2.tar.gz src/'
Invoke-Sh 'mkdir rel; cd rel; tar -xf ../release.tar --strip-components=1 release/bin; find . | sort'
Invoke-Sh "tar -czf release.tar.gz --exclude='*.test.ps1' src/; tar -tzf release.tar.gz"
Invoke-Sh 'tar -xOf project.tar.gz src/README.md'
. $CapRun '$entries = tar -tzf project.tar.gz'
. $CapRun '$entries | Where-Object { $_.BashText -like ''src/*.js'' } | ForEach-Object Name'
Set-Location $env:TEMP
Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
"=== END"
