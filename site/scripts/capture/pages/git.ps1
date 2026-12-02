# Fixture and commands for the page's output blocks. Run with ../run.ps1 git.
$root = Join-Path $env:TEMP 'doccap-git'
Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
New-Item -ItemType Directory $root -Force | Out-Null; Set-Location $root
$env:GIT_AUTHOR_NAME='You'; $env:GIT_AUTHOR_EMAIL='you@example.com'; $env:GIT_COMMITTER_NAME='You'; $env:GIT_COMMITTER_EMAIL='you@example.com'
"=== FIXTURE"
New-Item -ItemType Directory app -Force | Out-Null; Set-Location app
git init -q -b main
Set-Content app.sh "echo hello`n" -NoNewline
git add .; git commit -qm 'Add app.sh'
git tag v0.1.0
Add-Content app.sh "echo second line`n" -NoNewline
git commit -qam 'Print a second line'
git tag -a v0.2.0 -m 'Second release'
git remote add origin https://example.com/you/app.git
git update-ref refs/remotes/origin/main HEAD~1
git branch --set-upstream-to=origin/main main | Out-Null
git branch feature/login
"=== GIT"; git --version
"=== CLEAN STATUS"
. $CapRun 'psgit status | Select-Object State, Path, Staged'
. $CapRun '(psgit status).Count'
. $CapRun '(psgit status | Where-Object State -ne branch).Count'
"=== CHANGES"
Add-Content app.sh "echo third line`n" -NoNewline
Set-Content notes.txt "todo`n" -NoNewline
Set-Content draft.txt "draft`n" -NoNewline
git add draft.txt
. $CapRun 'psgit status | Format-Table State, Path, Index, Work, Staged'
. $CapRun 'psgit status | Where-Object State -eq modified | ForEach-Object Path'
. $CapRun 'psgit diff'
. $CapRun 'psgit diff --cached | Select-Object Path, Added, Deleted'
"=== LOG"
. $CapRun 'psgit log | Select-Object ShortHash, Author, Subject'
. $CapRun 'psgit log -n 1 | Select-Object Hash, Date, Subject'
. $CapRun 'psgit log --oneline'
"=== BRANCH"
. $CapRun 'psgit branch | Format-Table Current, Name, Remote, Upstream, Tip, Subject'
. $CapRun 'psgit branch | Where-Object { -not $_.Remote } | ForEach-Object Name'
"=== TAG"
. $CapRun 'psgit tag'
"=== REMOTE"
. $CapRun 'psgit remote'
"=== STASH"
git stash push -q -m 'wip: third line'
. $CapRun 'psgit stash list'
. $CapRun 'psgit stash list | ForEach-Object Ref'
"=== PASSTHROUGH"
. $CapRun 'psgit rev-parse --abbrev-ref HEAD'
. $CapRun '(psgit rev-parse --abbrev-ref HEAD).GetType().FullName'
"=== DEFAULT VIEW"
. $CapRun 'psgit log'
"=== EXIT STATUS"
. $CapRun 'psgit log no-such-branch; "status $LASTEXITCODE"'
. $CapRun 'psgit show no-such-ref; "status $LASTEXITCODE"'
Set-Location $root
Remove-Item -Recurse -Force $root -ErrorAction SilentlyContinue
"=== END"
