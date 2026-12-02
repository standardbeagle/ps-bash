# Downloads the newest ps-bash release for Windows x64 into %TEMP%\psbash-doccap-shell,
# checks its SHA-256 against the release's .sha256 asset, and defines $PsBashExe.
# Shell-mode page scripts call: & $PsBashExe -c '<bash>'
$rel = Invoke-RestMethod https://api.github.com/repos/standardbeagle/ps-bash/releases/latest
$dir = Join-Path $env:TEMP "psbash-doccap-shell/$($rel.tag_name)"
$PsBashExe = Join-Path $dir 'ps-bash.exe'
if (-not (Test-Path $PsBashExe)) {
  $zip = $rel.assets | Where-Object name -like '*-win-x64.zip' | Select-Object -First 1
  $sum = $rel.assets | Where-Object name -eq "$($zip.name).sha256"
  $tmp = Join-Path $env:TEMP $zip.name
  Invoke-WebRequest $zip.browser_download_url -OutFile $tmp
  $expected = ([Text.Encoding]::ASCII.GetString((Invoke-WebRequest $sum.browser_download_url).Content) -split '\s+')[0]
  if ((Get-FileHash $tmp -Algorithm SHA256).Hash -ne $expected) { Remove-Item $tmp; throw "SHA-256 mismatch for $($zip.name)" }
  New-Item -ItemType Directory $dir -Force | Out-Null
  Expand-Archive $tmp $dir -Force; Remove-Item $tmp
}
"SHELL " + $rel.tag_name
