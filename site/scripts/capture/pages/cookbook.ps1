# Fixture and commands for the page's output blocks. Run with ../run.ps1 cookbook.
# The page's first line creates a fresh, uniquely named folder under the temp directory and enters it.
$dir = Join-Path ([IO.Path]::GetTempPath()) "ps-bash-cookbook-$(Get-Random)"
Set-Location (New-Item -ItemType Directory $dir -ErrorAction Stop)
$root = $PWD.Path
mkdir -p src logs build data

Set-Content src/Deploy.ps1 @('param($Target)', '# TODO: validate $Target', 'Write-Host "deploying to $Target"')
Set-Content src/Tools.psm1 @('function Get-Thing { }', '# TODO: tests')
Set-Content src/Tools.psd1 "@{ ModuleVersion = '1.0' }"
Set-Content src/build.sh @('#!/bin/bash', 'echo building')
Set-Content src/README.txt 'Run Deploy.ps1 to deploy.'
Set-Content src/Deploy.ps1.bak 'old copy'
Set-Content src/steps1.md '1. build'

Set-Content logs/app.log @(
  '2026-11-02 09:15:01 ERROR db timeout'
  '2026-11-02 09:15:07 INFO started'
  '2026-11-02 09:16:30 ERROR db refused'
  '2026-11-03 14:22:01 ERROR auth expired'
  '2026-11-03 14:22:05 WARN slow query'
  '2026-11-03 14:22:09 ERROR db timeout')

Set-Content data/users.csv @('name,email,role', 'Alice,alice@example.com,admin',
                             'Bob,bob@example.com,dev', 'Carol,carol@example.com,admin')
Set-Content data/api.json '{"data":[{"name":"Alice","role":"admin"},{"name":"Bob","role":"dev"},{"name":"Carol","role":"admin"}]}'
Set-Content data/config.yml @('database:', '  host: db.example.com', '  port: 5432',
                              'features:', '  - search', '  - export')
Set-Content data/notes.txt @('the cat sat on the mat', 'the dog sat on the log')

# Two large files, and three temp files, two of them old
[IO.File]::WriteAllBytes("$PWD/data/export.bin", [byte[]]::new(3MB))
[IO.File]::WriteAllBytes("$PWD/build/bundle.js", [byte[]]::new(2MB))
Set-Content 'build/old cache.tmp' 'x'; Set-Content build/stale.tmp 'x'; Set-Content build/fresh.tmp 'x'
Get-Item 'build/old cache.tmp', build/stale.tmp |
  ForEach-Object { $_.LastWriteTime = (Get-Date).AddDays(-30) }
'=== FIXTURE DONE ==='
. $CapRun @'
find . -type f -size +1M
'@
. $CapRun @'
find . -type f -size +1M | Sort-Object SizeBytes -Descending | Select-Object Path, SizeBytes
'@
. $CapRun @'
(find . -type f -size +1M | Measure-Object SizeBytes -Sum).Sum / 1MB
'@
. $CapRun @'
du -h -d 1 . | sort -rh | head -n 4
'@
. $CapRun @'
du -d 1 . | Where-Object Depth -eq 1 | Sort-Object SizeBytes -Descending | Select-Object Path, SizeBytes, SizeHuman
'@
. $CapRun @'
du -sh *
'@
. $CapRun @'
find . -type f -mtime -7 | sort
'@
. $CapRun @'
find . -type f -mtime -7 | sort | Where-Object SizeBytes -gt 1MB | Select-Object Path, SizeBytes
'@
. $CapRun @'
ls src
'@
. $CapRun @'
ls src | grep '.ps1'
'@
. $CapRun @'
ls src | grep '\.ps1$'
'@
. $CapRun @'
ls src | grep -E '\.ps(d|m)?1$'
'@
. $CapRun @'
$scripts = ls src | grep -E '\.ps(d|m)?1$'
'@
. $CapRun @'
$scripts[0].PSObject.TypeNames[0]
'@
. $CapRun @'
$scripts | Select-Object Name, SizeBytes
'@
. $CapRun @'
($scripts | Measure-Object SizeBytes -Sum).Sum
'@
. $CapRun @'
find . -type f | sed 's/.*\.//' | sort | uniq -c | sort -rn
'@
. $CapRun @'
find . -type f | Group-Object { [IO.Path]::GetExtension($_.Name) } | Sort-Object Count, Name -Descending | Select-Object -First 3 Count, Name
'@
. $CapRun @'
find . -type f -name '*.tmp' -mtime +7
'@
. $CapRun @'
find . -type f -name '*.tmp' -mtime +7 -print0 | xargs -0 -r printf 'would remove: %s\n'
'@
. $CapRun @'
find . -type f -name '*.tmp' -mtime +7 -print0 | xargs -0 -r rm -f --
'@
. $CapRun @'
ls build
'@
. $CapRun @'
find . -type f -name '*.tmp' -mtime +7 -print0 | xargs -0 -r rm -f --; "status $LASTEXITCODE"
'@
. $CapRun @'
find src -name '*.ps*1' | tar -czf scripts.tar.gz -T -
'@
. $CapRun @'
tar -tzf scripts.tar.gz
'@
. $CapRun @'
find src -name '*.ps1' '-o' -name '*.psm1'
'@
. $CapRun @'
find src -type f -name '*.ps*1' | sort | xargs sha256sum | tee checksums.txt
'@
. $CapRun @'
sha256sum -c checksums.txt
'@
. $CapRun @'
Add-Content src/Tools.psd1 '# edited'
'@
. $CapRun @'
sha256sum -c checksums.txt; $LASTEXITCODE
'@
. $CapRun @'
grep ERROR logs/app.log | cut -d' ' -f1 | sort | uniq -c | sort -rn
'@
. $CapRun @'
awk '$3 == "ERROR" {print $4, $5}' logs/app.log | sort | uniq -c | sort -rn
'@
. $CapRun @'
$errors = grep -n ERROR logs/app.log
'@
. $CapRun @'
$errors
'@
. $CapRun @'
$errors | Group-Object { $_.Line.Split(' ')[0] } | Select-Object Count, Name, @{ n = 'Lines'; e = { $_.Group.LineNumber -join ',' } }
'@
. $CapRun @'
grep -rn TODO src
'@
. $CapRun @'
grep -rn TODO src | Select-Object FileName, LineNumber
'@
. $CapRun @'
cat data/notes.txt | tr -s ' ' '\n' | sort | uniq -c | sort -rn | head -n 4
'@
. $CapRun @'
wc data/notes.txt
'@
. $CapRun @'
wc data/notes.txt | Select-Object Lines, Words, Bytes, Chars, MaxLineLength, FileName
'@
. $CapRun @'
wc -l logs/app.log data/notes.txt | Select-Object FileName, Lines
'@
. $CapRun @'
jq '.data[] | .name' data/api.json
'@
. $CapRun @'
jq -r '.data[] | select(.role == "admin") | .name' data/api.json
'@
. $CapRun @'
$admins = jq -r '.data[] | select(.role == "admin") | .name' data/api.json
'@
. $CapRun @'
$admins.Count
'@
. $CapRun @'
xan search admin data/users.csv | xan select name,email
'@
. $CapRun @'
yq '.database.host' data/config.yml
'@
. $CapRun @'
yq -r '.database.host' data/config.yml
'@
. $CapRun @'
$dbHost = yq -r '.database.host' data/config.yml
'@
. $CapRun @'
$port   = yq -r '.database.port' data/config.yml
'@
. $CapRun @'
"${dbHost}:$port"
'@
# The page's `ps aux` blocks show no output, so they are not run here.
. $CapRun @'
ls src | sort -r | head -n 2 | ForEach-Object { $_.PSObject.TypeNames[0] }
'@
. $CapRun @'
cat -n data/notes.txt | Select-Object LineNumber, Content
'@
Set-Location $env:TEMP; Remove-Item -Recurse -Force $root
