# Fixture and commands for the page's output blocks. Run with ../run.ps1 object-types.
# The fixture is the page's setup block, line for line: a fresh, uniquely named folder under the
# temp directory, and a commit with a command-local git identity.
"=== FIXTURE"
# --- fixture as documented ---
$dir = Join-Path ([IO.Path]::GetTempPath()) "ps-bash-objects-$(Get-Random)"
Set-Location (New-Item -ItemType Directory $dir -ErrorAction Stop)
$root = $PWD.Path
New-Item -ItemType Directory proj/src/lib | Out-Null; Set-Location proj
Set-Content notes.txt "alpha`nbeta`ngamma`n" -NoNewline
Set-Content README.md "# demo`n`nA small project.`n" -NoNewline
Set-Content src/main.ps1 "function Get-Data {`n  return 42`n}`n" -NoNewline
Set-Content src/lib/util.ps1 "function Get-Util { 'x' }`n" -NoNewline
tar -cf ../proj.tar notes.txt src
cp README.md ../README.copy; gzip ../README.copy
git init -q -b main; git add .; git -c user.name=You -c user.email=you@example.com commit -qm 'Initial commit'
Add-Content notes.txt "delta`n" -NoNewline
# ---
$proj = (Get-Location).Path
"=== GIT"; git --version; git status --short
"=== BLOCK 1"
. $CapRun '$big = ls -l | grep -v total | sort -k5 -rn | head -n 1; $big.Name; $big.SizeBytes'
. $CapRun 'ls -l | grep README | Select-Object Name, SizeBytes, Permissions, LastModified'
"=== BLOCK 2"
. $CapRun 'ls -l | grep README | cut -c1-10 | ForEach-Object { $_.GetType().FullName; $_ }'
"=== BLOCK 3"
. $CapRun '"listing: $(ls -l notes.txt)"'
. $CapRun '[string](wc -l notes.txt)'
"=== BLOCK 4"
. $CapRun '(echo hi).GetType().FullName'
. $CapRun '(cat notes.txt)[0].GetType().FullName'
"=== BLOCK 5"
. $CapRun '$p = printf "abc"; $p.PSObject.TypeNames[0]; $p.NoTrailingNewline'
"=== BLOCK 6"
. $CapRun '$h = sha256sum notes.txt; $h.Algorithm; $h.Hash'
. $CapRun '$t = file README.md; $t.FileType; $t.MimeType'
"=== BLOCK 7"
. $CapRun 'Set-Location ~; (pwd).BashText'
Set-Location $proj
"=== BLOCK 8"
. $CapRun 'ls -l'
. $CapRun 'ls -l | Where-Object SizeBytes -gt 20 | Select-Object Name, SizeBytes'
"=== BLOCK 9"
. $CapRun 'find src -name "*.ps1" | Select-Object Path, Name, SizeBytes, IsDirectory'
"=== BLOCK 10"
. $CapRun 'stat notes.txt'
. $CapRun '$s = stat notes.txt; $s.OctalPerms; $s.Device.GetType().Name; $s.Blocks'
"=== BLOCK 11"
. $CapRun 'du -a src | Select-Object Path, SizeBytes, Size, Depth'
"=== BLOCK 12"
. $CapRun 'tree src'
. $CapRun 'tree src | Where-Object Name | Select-Object Name, Path, Depth, IsDirectory'
"=== BLOCK 13"
. $CapRun 'tar -tf ../proj.tar | Select-Object Name, BashText'
"=== BLOCK 14"
. $CapRun 'gzip -l ../README.copy.gz | Where-Object CompressedSize | Select-Object FileName, CompressedSize, UncompressedSize, Ratio'
"=== BLOCK 15"
. $CapRun '$m = mktemp -d; $m.PSObject.TypeNames[0]; Test-Path $m.Path -PathType Container'
"MKTEMP-PATH $($m.Path) / $($m.BashText)"
"=== BLOCK 16"
. $CapRun 'cat -n notes.txt | grep beta | Select-Object LineNumber, Content'
. $CapRun 'tail -n 1 notes.txt | Select-Object LineNumber, Content'
"=== BLOCK 17"
. $CapRun 'grep -rn function src'
. $CapRun 'grep -rn function src | Select-Object FileName, LineNumber, Line'
"=== BLOCK 18"
. $CapRun 'rg -n function src | Select-Object FileName, LineNumber, Line'
"=== BLOCK 19"
. $CapRun 'wc notes.txt README.md'
. $CapRun '(wc notes.txt README.md)[1] | Select-Object FileName, Lines, Words, Chars, MaxLineLength'
"=== BLOCK 20"
. $CapRun 'seq 1 3 | ForEach-Object { $_.Value * 10 }'
"=== BLOCK 21"
. $CapRun '$r = expr 6 "*" 7; $r.Value; $r.Value.GetType().Name'
. $CapRun '$r = expr substr hello 1 3; $r.Value; $r.Value.GetType().Name'
"=== BLOCK 22"
. $CapRun '$d = date; $d.DayOfWeek; $d.DateTime.GetType().Name; $d.Epoch.GetType().Name'
. $CapRun '(date +%Y-%m-%d).BashText'
"=== BLOCK 23"
. $CapRun 'ps -p $PID | Select-Object PID, ProcessName, MemoryMB, RSS, User'
"=== BLOCK 24"
. $CapRun 'env | Where-Object Name -eq HOME | Select-Object Name, Value, BashText'
"=== BLOCK 25"
. $CapRun '$t = time ls notes.txt; $t.Command; $t.ExitCode; $t.RealTime.GetType().Name; $t.BashText'
"=== BLOCK 26"
. $CapRun 'which ls git | Select-Object Command, Path, Type'
"=== BLOCK 27"
. $CapRun 'type cd git | Select-Object Command, Kind, BashText'
"=== BLOCK 28"
. $CapRun 'alias ll="ls -la"; alias gs="git status"; alias | Select-Object Name, Value'
"=== BLOCK 29"
. $CapRun 'Invoke-BashTrap "rm -f /tmp/lock" EXIT; Invoke-BashTrap | Select-Object Signal, Action, BashText'
"=== BLOCK 30"
. $CapRun 'ping -c 2 127.0.0.1 | Select-Object Seq, Address, Time, Status'
"=== BLOCK 31"
. $CapRun 'traceroute -m 1 127.0.0.1 | Select-Object Hop, Address, Time, Status | Format-List'
"=== BLOCK 32"
New-Item clip.mp4 | Out-Null
. $CapRun 'psgit status | Select-Object State, Path, Work, Staged'
. $CapRun 'psgit diff | Select-Object Path, Added, Deleted, Binary'
"=== BLOCK 33"
. $CapRun 'psav shot clip.mp4 --at 2 --dry-run | Select-Object Name, Kind, At, Status'
"=== END"
Set-Location $env:TEMP; Remove-Item -Recurse -Force $root
