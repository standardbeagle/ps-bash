# SdkRunspaceSetup.ps1
#
# Runspace setup script dot-sourced by SdkRunspace.Create after the runspace
# is opened. Imports PsBash.Cmdlets.dll so Invoke-BashSource and the hook
# cmdlets are available without triggering the slow $PSModulePath auto-loading
# scan.
#
# Canonical module-load path (REFACTOR-5): PsBash.Cmdlets.dll is embedded as a
# manifest resource in PsBash.Core and extracted by ModuleExtractor alongside
# PsBash.psm1. SdkRunspace.Create computes that one deterministic path via
# ModuleExtractor.GetCmdletsDllPath and hands it to this script. There is no
# probe — no Get-Module -ListAvailable, no beside-host-binary search. Both of
# those probe styles had a host-startup deadlock history on Windows pwsh 7.x
# SDK (commits f18bedd, 6f264eb) that wedged even simple `echo hi` invocations.
# A known-path Import-Module has no such surface area.
#
# Inputs (session-state variables set by the C# caller BEFORE dot-source):
#   $PsBashCmdletsDllPath  - absolute path to the extracted PsBash.Cmdlets.dll
#                            (string). When the file exists it is imported;
#                            when it does not (e.g. an older Core build with
#                            no embedded cmdlets, or extraction skipped) the
#                            script is a silent no-op so host startup never
#                            blocks on a missing optional dependency.
#
# Outputs: none (the Cmdlets module is imported into the runspace).

# Cmdlets DLL is normally pre-registered in the InitialSessionState by
# SdkRunspace.Create — when that succeeded the C# side sets
# $PsBashCmdletsAlreadyLoaded = $true and the entire probe+import block
# below is skipped (host startup #9: saves ~300 ms cold-runspace JIT cost
# for the first Get-Command call plus the Import-Module body).
# The fallback path stays for callers that bypass ISS pre-reg — e.g. a
# third-party SDK runspace that dot-sources this script directly.
if (-not $PsBashCmdletsAlreadyLoaded -and
    $PsBashCmdletsDllPath -and (Test-Path $PsBashCmdletsDllPath) -and
    -not (Get-Command Invoke-BashBasename -CommandType Cmdlet -ErrorAction SilentlyContinue)) {
    Import-Module $PsBashCmdletsDllPath -Force -ErrorAction SilentlyContinue -DisableNameChecking
}

# RC-8c: bash-style unknown-command handling.
#
# Bash semantics:
#   - Unknown command → exit code 127.
#   - stderr message "bash: <name>: command not found" — suppressible by `2>/dev/null`.
#   - Shell continues to next statement (unless `set -e`).
#
# PowerShell default: CommandNotFoundException is a terminating .NET exception that
# does NOT set $LASTEXITCODE, and the resulting ErrorRecord is written at a scope
# that the transpiled `2>$null` on a simple command does not suppress.
#
# Fix: install a CommandNotFoundAction handler at the runspace level. When PS fails
# to resolve a command, we substitute a scriptblock that:
#   1. Writes a bash-formatted error to the (redirectable) error stream via Write-Error.
#   2. Sets $global:LASTEXITCODE = 127 so `$?` and subsequent `echo $?` see 127.
# The substitute runs in place of the missing command, so `2>$null` on the simple
# command still applies to the Write-Error output — `2>/dev/null` correctly silences it.
#
# Before giving up, the handler attempts a discovery-based module auto-load (see
# Resolve-BashAutoloadModule). The SDK host runspace deliberately bypasses the normal
# module auto-loader (RegisterSdkCmdlets, to dodge a Windows PowerShell v5 PSSnapIn
# TypeLoadException — see SdkRunspace.cs and docs/solutions/), and a side effect is that
# *alias*-triggered auto-load never fires: `Test-NetConnection` resolves but its alias
# `tnc` does not, even though plain `pwsh` resolves both. The recovery path restores
# parity — and because the index is case-insensitive, it also resolves wrong-cased names
# the cold PowerShell auto-load cache would miss. Genuine unknowns still fall through to
# the bash-style "command not found" so `2>/dev/null` semantics are preserved.

# Lazy command-name -> module index, built once from manifest metadata via
# Get-Module -ListAvailable (which reads manifests WITHOUT loading the modules, so it
# cannot trigger the PSSnapIn crash). Keyed case-insensitively (default hashtable).
$script:BashAutoloadIndex = $null
$script:BashAutoloadResolving = $false

function Get-BashAutoloadFingerprint {
    # Cheap (directory listing only, depth 2: module / version) change detector.
    $sb = [System.Text.StringBuilder]::new()
    [void]$sb.Append($env:PSModulePath).Append('|')
    foreach ($root in ($env:PSModulePath -split [IO.Path]::PathSeparator)) {
        if (-not $root -or -not [IO.Directory]::Exists($root)) { continue }
        try {
            foreach ($d in [IO.Directory]::EnumerateDirectories($root)) {
                [void]$sb.Append($d).Append(':').Append([IO.Directory]::GetLastWriteTimeUtc($d).Ticks).Append(';')
                try {
                    foreach ($v in [IO.Directory]::EnumerateDirectories($d)) {
                        [void]$sb.Append([IO.Directory]::GetLastWriteTimeUtc($v).Ticks).Append(',')
                    }
                } catch { }
            }
        } catch { }
    }
    $bytes = [Text.Encoding]::UTF8.GetBytes($sb.ToString())
    return [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).Substring(0, 24)
}

function Get-BashAutoloadIndexCached {
    $fp = Get-BashAutoloadFingerprint
    $shared = [System.AppContext]::GetData('PsBash.AutoloadIndex')
    if ($shared -and $shared.Fingerprint -eq $fp) { return $shared.Index }
    # Counted (not timed) by CommandNotFoundIndexTests: the index is made once per host, not once per runspace.
    [System.AppContext]::SetData('PsBash.AutoloadIndexLoads', [int]([System.AppContext]::GetData('PsBash.AutoloadIndexLoads')) + 1)

    # The host's temp dir, not the live TMP: a script's `tmp=x` is TMP on Windows (PsBash.Core.HostTempPath).
    $hostTemp = [PsBash.Core.HostTempPath]::Get()
    $file = Join-Path $hostTemp "ps-bash/autoload-index-$fp.json"
    # Like the transpile cache: with administrator rights on Windows the index is kept in this process only.
    $onDisk = [PsBash.Core.Platform.AdministratorRights]::OfThisProcess -eq $false
    $index = $null
    try {
        if ($onDisk -and [IO.File]::Exists($file)) {
            $index = @{}
            $obj = [IO.File]::ReadAllText($file) | ConvertFrom-Json -AsHashtable
            foreach ($k in $obj.Keys) { $index[$k] = $obj[$k] }
        }
    } catch { $index = $null }

    if ($null -eq $index) {
        $index = @{}
        foreach ($m in (Get-Module -ListAvailable -ErrorAction SilentlyContinue)) {
            # ExportedAliases/Functions/Cmdlets come from the manifest's explicit export
            # lists for manifest modules — no module load required. Aliases are the case
            # the normal auto-loader misses in this runspace.
            $names = @($m.ExportedAliases.Keys) + @($m.ExportedFunctions.Keys) + @($m.ExportedCmdlets.Keys)
            foreach ($n in $names) {
                if ($n -and -not $index.ContainsKey($n)) {
                    $index[$n] = $m.Name
                }
            }
        }
        if ($onDisk) {
            try {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file)) | Out-Null
                $tmp = "$file.$PID.tmp"
                [IO.File]::WriteAllText($tmp, ($index | ConvertTo-Json -Compress))
                [IO.File]::Move($tmp, $file, $true)
            } catch { }
        }
    }
    [System.AppContext]::SetData('PsBash.AutoloadIndex', [pscustomobject]@{ Fingerprint = $fp; Index = $index })
    return $index
}

function Resolve-BashAutoloadModule {
    param([string]$Name)

    if ($null -eq $script:BashAutoloadIndex) {
        # PERF: `Get-Module -ListAvailable` costs ~8 s on a typical PSModulePath, and this
        # runspace is discarded after every `-c` command, so a per-runspace index made EVERY
        # command-not-found pay it. The index is therefore cached (1) process-wide in
        # AppContext data (shared by every pooled runspace of this host) and (2) on disk,
        # keyed by the module directories' names + timestamps (shared across host processes).
        $script:BashAutoloadIndex = Get-BashAutoloadIndexCached
    }

    if ($script:BashAutoloadIndex.ContainsKey($Name)) {
        # bash command names are case-sensitive. A bare word (no verb-noun dash) autoloads only an export spelled
        # exactly that way: `tnc` still finds Test-NetConnection's alias, but `should` no longer imports Pester
        # to run `Should` (a slow import, then a PowerShell error instead of "command not found").
        # Only reached on a case-insensitive hit, so the key scan is rare.
        if ($Name.IndexOf('-') -lt 0) {
            $exact = $false
            foreach ($k in $script:BashAutoloadIndex.Keys) { if ($k -ceq $Name) { $exact = $true; break } }
            if (-not $exact) { return $null }
        }
        return $script:BashAutoloadIndex[$Name]
    }
    return $null
}

# WSL: Windows drive directories appended to PATH (/etc/wsl.conf [interop] appendWindowsPath)
# make every command-not-found slow. PowerShell's own discovery lists each PATH directory with a
# wildcard BEFORE this handler runs, over the 9p mount: /mnt/c/Windows/System32 alone costs ~9 s
# per miss, 52 such entries cost ~80 s in plain pwsh. There is no cheap hook ahead of that
# search, so the user is told once per host process how to remove the cause.
function Get-BashWslPathHint {
    if (-not $IsLinux -or -not $env:WSL_DISTRO_NAME) { return $null }
    if ([System.AppContext]::GetData('PsBash.WslPathHintShown')) { return $null }
    $mnt = @($env:PATH -split ':' | Where-Object { $_ -match '^/mnt/[a-zA-Z]/' })
    if ($mnt.Count -eq 0) { return $null }
    [System.AppContext]::SetData('PsBash.WslPathHintShown', $true)
    return ("ps-bash: note: PATH has $($mnt.Count) Windows directories under /mnt, so each unknown command " +
            "scans them over the WSL file bridge and takes seconds. Set appendWindowsPath=false under " +
            "[interop] in /etc/wsl.conf, then run 'wsl --shutdown' (shown once per host).")
}

$ExecutionContext.InvokeCommand.CommandNotFoundAction = {
    param($CommandName, $EventArgs)
    # Skip if another handler already supplied a substitute.
    if ($EventArgs.StopSearch) { return }
    # Skip empty / null names (e.g. lookup probes from completion).
    if ([string]::IsNullOrEmpty($CommandName)) { return }

    # Discovery-based auto-load recovery. Guard against re-entrancy: building the index
    # and the Get-Command probe below must never recurse back into this handler.
    if (-not $script:BashAutoloadResolving) {
        $script:BashAutoloadResolving = $true
        try {
            # Candidates: the name as typed, plus the de-mangled noun when PowerShell's
            # bare-noun resolution prepended the default Get- verb (e.g. `tnc` -> `Get-tnc`).
            # A lower-case `get-` is PowerShell's own retry (see GetVerbFallbackGuard): only the word the script wrote
            # is a candidate there, never the Get- cmdlet (`Package x` must not import and run Get-Package).
            $candidates = if ($CommandName -cmatch '^get-(.+)$') { @($Matches[1]) }
                          elseif ($CommandName -match '^Get-(.+)$') { @($CommandName, $Matches[1]) }
                          else { @($CommandName) }

            foreach ($cand in $candidates) {
                $mod = Resolve-BashAutoloadModule $cand
                if ($mod) {
                    Import-Module $mod -ErrorAction SilentlyContinue -DisableNameChecking
                    $resolved = Get-Command $cand -ErrorAction SilentlyContinue | Select-Object -First 1
                    if ($resolved) {
                        $target = $resolved
                        $EventArgs.CommandScriptBlock = {
                            & $target @args
                        }.GetNewClosure()
                        $EventArgs.StopSearch = $true
                        return
                    }
                }
            }
        }
        finally {
            $script:BashAutoloadResolving = $false
        }
    }

    # No module supplies the command — bash-style "command not found".
    # Capture the name into the scriptblock closure so the substitute knows
    # which command was missing.
    #
    # De-mangle for the MESSAGE the same way the resolution candidates above do:
    # when PowerShell can't resolve a bare, verb-less token it retries with the
    # default `Get-` verb (`ll` -> `Get-ll`) and the handler is invoked with the
    # mangled name. ps-bash is a bash shell — the user typed `ll`, never `Get-ll`
    # — so a bash-style error must report the original token, otherwise a missing
    # `ll` prints the misleading `bash: Get-ll: command not found`. Strip a leading
    # `Get-` so the message matches what was typed.
    # Edge case (accepted): a user who literally types `Get-Foo` for a nonexistent
    # cmdlet sees `bash: Foo: command not found`. In a bash-emulation shell that
    # form is vanishingly rare, and parity for real bash commands is the priority.
    # (?s): a name with a newline (`$'a\nb'`) is de-mangled too; `.` stopped at the newline and `get-a` was reported.
    $name = if ($CommandName -match '(?s)^[Gg]et-(.+)$') { $Matches[1] } else { $CommandName }
    $wslHint = Get-BashWslPathHint
    # A word with a slash names a file: bash reports the exec error (No such file or directory 127, Is a directory
    # 126, File name too long 126), not "command not found".
    # The source prefix (`script.sh: line 5: `, `bash: line 1: ` under -c, `bash: ` interactive) is bash's, from the
    # one builder (ShellDiagnostic); the line is the one the emitted code recorded for the running statement.
    $prefix = 'bash: '
    try { $prefix = [PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) } catch { }
    # A name that does not print (`$'a\nb'`) is shown the way bash shows it: CommandNotFoundReport.NotFoundMessage.
    $msg = "${prefix}${name}: command not found"; $notFoundStatus = 127
    try {
        $report = [PsBash.Cmdlets.CommandNotFoundReport]::DescribeIn($name, [PsBash.Cmdlets.BashRuntime]::StartFolder($ExecutionContext.SessionState))
        $msg = $prefix + [string]$report[0]; $notFoundStatus = [int]$report[1]
    } catch { }   # the cmdlets assembly not loaded yet: keep "command not found"
    $EventArgs.CommandScriptBlock = {
        # The status first, kept as this pipeline stage's own: under `2>&1` the message is the stage's output, and a later
        # stage that has what it needs (`nosuchcmd 2>&1 | head -1`) stops this one inside that write, so a status set after
        # it was never set (PIPESTATUS `0 0`; bash `127 0`).
        $global:LASTEXITCODE = $notFoundStatus
        try { [PsBash.Cmdlets.InvokeBashPipeStageCommand]::NoteStatus($notFoundStatus) } catch { }   # cmdlets not loaded yet
        # Non-terminating whatever $ErrorActionPreference is (errexit sets Stop): `missing || fallback` must still run.
        Write-Error -Message $msg -Category ObjectNotFound -TargetObject $name -ErrorAction Continue
        if ($wslHint) { Write-Error -Message $wslHint -Category ResourceUnavailable -ErrorAction Continue }
    }.GetNewClosure()
    $EventArgs.StopSearch = $true
}.GetNewClosure()

# bash `$HOME` / `~` read this runspace's $HOME: the script-visible shell form, C:/Users/x (docs/specs/paths.md).
# The FileSystem provider's Home (PowerShell's own `~`) stays native. A per-request launcher home is applied again
# by SdkWorker.SyncHomeToEnvironment. By the cmdlet's type, not a module-qualified name (see PsEmitter, HOME=).
if ($IsWindows -and $HOME -and $HOME.Contains('\')) {
    try {
        & $ExecutionContext.InvokeCommand.GetCmdletByTypeName('Microsoft.PowerShell.Commands.SetVariableCommand') -Name HOME `
            -Value ([PsBash.Cmdlets.BashRuntime]::ToShellPath($HOME)) -Option ReadOnly,AllScope -Scope Global -Force
    } catch { }   # the cmdlets assembly not loaded: keep the native home
}

# OPTIND starts at 1 (getopts reads it; scripts print it).
if ($null -eq $env:OPTIND) { $env:OPTIND = '1' }
