# Fixture and commands for the page's output blocks. Run with ../run.ps1 index-hero.
$root = Join-Path $env:TEMP 'doccap-hero'; Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue; New-Item -ItemType Directory "$root/demo" | Out-Null; Set-Location $root
[IO.File]::WriteAllBytes("$root/demo/deploy.ps1", [byte[]](,[byte]35 * 301))
# build.ps1: a TODO line, then padding to 1205 bytes (LF line ends).
[IO.File]::WriteAllText("$root/demo/build.ps1", "# TODO: sign the output`n" + ('#' * 1180) + "`n")
Set-Content app.log '2026-11-02 09:14:03 ERROR DatabaseError connection refused',
  '2026-11-02 09:14:09 INFO Retrying', '2026-11-02 09:15:12 ERROR DatabaseError connection refused',
  '2026-11-02 11:02:44 ERROR TimeoutError upstream took 30s', '2026-11-02 13:40:00 ERROR AuthError token expired',
  '2026-11-02 16:20:31 ERROR DatabaseError deadlock detected', '2026-11-02 16:21:00 INFO Recovered'
Set-Content demo/README.md '# demo'
. $CapRun "ls -l demo | grep '\.ps1`$' | sort -k5 -n"
. $CapRun "`$f = ls -l demo | grep '\.ps1`$' | sort -k5 -n"
. $CapRun '$f[0].PSObject.TypeNames[0]'
. $CapRun '$f.Name'
. $CapRun '($f | Measure-Object SizeBytes -Sum).Sum'
. $CapRun '$m = grep -n TODO demo/build.ps1'
. $CapRun '$m.FileName, $m.LineNumber, $m.Line'
. $CapRun "cat app.log | grep ERROR | awk '{print `$4}' | sort | uniq -c | sort -rn"
. $CapRun "echo '{`"db`":`"postgres`",`"port`":5432}' | jq '.db'"
Set-Location $env:TEMP; Remove-Item -Recurse -Force $root
