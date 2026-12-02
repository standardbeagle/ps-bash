# Fixture and commands for the page's output blocks. Run with ../run.ps1 core-concepts.
# The page's first line creates a fresh, uniquely named folder under the temp directory and enters it.
. $CapRun '$dir = Join-Path ([IO.Path]::GetTempPath()) "ps-bash-demo-$(Get-Random)"'
. $CapRun 'Set-Location (New-Item -ItemType Directory $dir -ErrorAction Stop)'
$root = $PWD.Path
. $CapRun "mkdir src; Set-Content notes.txt 'buy milk', 'call the vet'; Set-Content README.md '# Core concepts demo'"
. $CapRun '$big = ls -l | grep -v total | sort -k5 -rn | head -n 1; $big.Name; $big.SizeBytes'
. $CapRun 'ls -l | grep README | cut -c1-10 | ForEach-Object { $_.GetType().FullName; $_ }'
. $CapRun '"listing: $(ls -l notes.txt)"'
. $CapRun 'ls -l | Where-Object SizeBytes -gt 20 | Select-Object Name, SizeBytes'
"=== listing after mkdir"
. $CapRun 'mkdir --par -v a/b'
. $CapRun 'ls -l'
Set-Location $env:TEMP; Remove-Item -Recurse -Force $root
