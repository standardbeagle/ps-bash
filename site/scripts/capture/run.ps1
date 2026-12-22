<#
.SYNOPSIS
Re-runs the commands behind a docs page's output blocks on this machine.
.EXAMPLE
pwsh -NoProfile -File site/scripts/capture/run.ps1 cookbook > cookbook.out
Each page script builds its fixture in a fresh folder under the temp directory, runs the page's
commands through $CapRun, and removes the folder. The account name in the output is replaced
with "you", which is how the pages print it.
#>
param([Parameter(Mandatory)][string]$Page)
$script = Join-Path $PSScriptRoot "pages/$Page.ps1"
if (-not (Test-Path $script)) {
  throw "No page script $script. Pages: $((Get-ChildItem (Join-Path $PSScriptRoot pages) -Filter *.ps1).BaseName -join ', ')"
}
# Every page's fixture folder is made under TEMP and removed again.
. (Join-Path $PSScriptRoot '../../../scripts/paths.ps1')
$env:TEMP = $env:TMP = Get-TempFolder
$user = [regex]::Escape($env:USERNAME)
& {
  . (Join-Path $PSScriptRoot 'header.ps1')
  if ((Get-Content $script -Raw) -match '\$PsBashExe') { . (Join-Path $PSScriptRoot 'shell.ps1') }
  . $script
} 2>&1 | ForEach-Object { "$_" -replace "\b$user\b", 'you' }
