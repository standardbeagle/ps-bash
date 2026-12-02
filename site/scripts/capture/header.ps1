# Loaded by run.ps1 before a page script. Imports the newest PsBash from the PowerShell Gallery
# out of a cache under %TEMP%, so an installed PsBash is never used or changed, and defines
#   . $CapRun 'command'
# which prints "PS> command" and the command's console output. It is dot-sourced, so the
# command runs in the page script's scope and its variables persist to the next line.
$ErrorActionPreference = 'Continue'
$cache = Join-Path $env:TEMP 'psbash-doccap'
$want = (Find-Module PsBash -Repository PSGallery).Version
$psd = Join-Path $cache "PsBash/$want/PsBash.psd1"
if (-not (Test-Path $psd)) {
  New-Item -ItemType Directory $cache -Force | Out-Null
  Save-Module PsBash -RequiredVersion $want -Path $cache -Repository PSGallery
}
Import-Module $psd -DisableNameChecking -Force
"MODULE " + (Get-Module PsBash).Version
$CapRun = { param([string]$__cmd) "PS> $__cmd"; (Invoke-Expression $__cmd 2>&1 | Out-String -Width 120).TrimEnd("`r", "`n") }
