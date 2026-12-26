#Requires -Version 7.0

# ps-bash follows the computer's script policy (AppLocker, App Control): in a limited PowerShell session it does not load,
# rather than work in part (docs/specs/host-lifecycle-contract.md, "Script policy"; PsBash.Cmdlets.ScriptPolicy). First, and
# without a command: nothing the session defined takes part in the answer. An answer that cannot be had counts as limited:
# in a limited session the question itself is refused. PowerShell has the policy type on Windows only.
if (-not $(try {
            if ($IsWindows) { [string][System.Management.Automation.Security.SystemPolicy]::GetSystemLockdownPolicy() -in 'None', 'Audit' }
            else { $ExecutionContext.SessionState.LanguageMode -eq 'FullLanguage' }
        } catch { $false })) {
    throw "PsBash: this PowerShell session is limited, by the computer's script policy or by the program that opened it. ps-bash needs full PowerShell, so it does not load here. If you need it, ask whoever manages the computer."
    return # a session whose errors are silent goes on after a throw
}

# NOTE: StrictMode is intentionally NOT set at file scope (REFACTOR-6).
# File-scope `Set-StrictMode -Version Latest` is hazardous in a ~98-function
# library module:
#   1. Forward-reference traps fire at first CALL, not at definition
#      (cf. the Invoke-BashPwd $global:__PsBashCwd crash, commit 3378227).
#   2. A StrictMode trip during a function-body parse can silently abort the
#      rest of the parse pass, leaving later functions unregistered — the
#      leading hypothesis for the RC-3a partial-load gap.
#   3. Many runtime helpers legitimately index possibly-missing dictionary
#      keys or past-end array slots; under strict mode those throw.
# Instead, StrictMode is opted into per-function only where it catches real
# defects — currently the arg-parsing helpers ConvertFrom-BashArgs and
# New-FlagDefs, where strict mode catches typos in flag-definition tables.
# The ModulePartialLoadTests CI guard asserts the full advertised surface
# (FunctionsToExport / AliasesToExport) is Get-Command-resolvable.

# Probe for the companion PsBash.Cmdlets binary module. Many aliases now
# resolve to cmdlets in PsBash.Cmdlets.dll (REFACTOR-2 migrations). When this
# psm1 is loaded directly (e.g. CI Pester via Import-Module PsBash.psd1),
# the host-side load path that normally imports the dll is not in play, so
# we probe a few well-known relative locations. Silent no-op when absent —
# the host always supplies the dll via its own canonical extraction path.
# Skip the Import-Module probe when the host has already ISS-registered the
# PsBash.Cmdlets cmdlets (SdkRunspace.Create path). Probing by name is fast
# (single Get-Command lookup) and saves the ~300 ms Import-Module of a
# 1.5 MB binary module on every host cold start (#9). The probe path stays
# for Pester / standalone `Import-Module PsBash.psd1` callers that have not
# pre-registered.
# Probe order matters. The Runtime.dll variants are deployed by install-local.ps1
# into a real PSModulePath dir and are deliberately renamed from PsBash.Cmdlets.dll
# so that the user's pwsh maps a file path that the dev `dotnet build` output
# (src/PsBash.Cmdlets/bin/...) never writes to. Without this, a live pwsh session
# that has Import-Module PsBash loaded holds an exclusive open on bin/Debug/...DLL
# and the next build fails with MSB3027 ("file is locked by"). Prefer Runtime
# variants whenever they exist; fall back to bin/Debug only for fresh clones
# that have not run install-local.ps1 yet.
#
# Do not use Get-Command as the import guard: it autoloads installed modules from
# PSModulePath, which lets an older user-installed PsBash.Cmdlets shadow this
# source tree during local Pester runs.
#
# Module mode only. The host runs this psm1 as a script string, so $PSScriptRoot is empty: each Join-Path
# below raised "Cannot bind argument to parameter 'Path'" (7 error records per runspace build, ignored). The
# host pre-registers the cmdlets, and the check after this block still finds them.
$script:__psbashCmdletsDll = if ($PSScriptRoot) { @(
    # PSModulePath layout: PsBash and PsBash.Cmdlets are sibling modules.
    (Join-Path $PSScriptRoot '..' 'PsBash.Cmdlets' 'PsBash.Cmdlets.Runtime.dll')
    # PSGallery / dev-staged layout: companion DLL bundled inside the PsBash module dir.
    (Join-Path $PSScriptRoot 'PsBash.Cmdlets.Runtime.dll')
    (Join-Path $PSScriptRoot 'PsBash.Cmdlets.dll')
    # Dev fallback. WARNING: loading from here LOCKS the file against
    # subsequent dotnet builds. Run scripts/install-local.ps1 to deploy the
    # renamed Runtime.dll above and shake the lock loose.
    (Join-Path $PSScriptRoot '..' 'PsBash.Cmdlets' 'bin' 'Debug' 'net8.0' 'PsBash.Cmdlets.dll')
    (Join-Path $PSScriptRoot '..' 'PsBash.Cmdlets' 'bin' 'Release' 'net8.0' 'PsBash.Cmdlets.dll')
    (Join-Path $PSScriptRoot '..' 'PsBash.Cmdlets' 'bin' 'Debug' 'net10.0' 'PsBash.Cmdlets.dll')
    (Join-Path $PSScriptRoot '..' 'PsBash.Cmdlets' 'bin' 'Release' 'net10.0' 'PsBash.Cmdlets.dll')
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1 }
if ($script:__psbashCmdletsDll) {
    # -Global so the binary cmdlets are reachable via Get-Command after
    # Import-Module PsBash from any scope (Pester's psd1-import path is
    # the canonical failure mode this guards against).
    $script:__psbashLoadedCmdletsAssembly = [AppDomain]::CurrentDomain.GetAssemblies() |
        Where-Object { $_.GetName().Name -eq 'PsBash.Cmdlets' } |
        Select-Object -First 1
    $script:__psbashCmdletsDllResolved = (Resolve-Path -LiteralPath $script:__psbashCmdletsDll).Path
    if ((-not $script:__psbashLoadedCmdletsAssembly) -or
        ($script:__psbashLoadedCmdletsAssembly.Location -eq $script:__psbashCmdletsDllResolved)) {
        Import-Module $script:__psbashCmdletsDll -Global -ErrorAction SilentlyContinue
    }
}
# Loud failure: without PsBash.Cmdlets.dll the migrated commands (ls, cat, grep, …) AND the
# [PsBash.Cmdlets.BashRuntime] helpers this psm1 calls are all missing — a half-loaded,
# broken module. NEVER fail silently (the old `Install-Module PsBash` bug: aliases registered
# but `Invoke-BashLs` was "not recognized"). The host pre-registers the cmdlets via ISS, so
# this only fires for a genuinely incomplete module-mode install.
if ((-not $script:__psbashLoadedCmdletsAssembly) -and
    (-not (Get-Command Invoke-BashBasename -CommandType Cmdlet -ErrorAction Ignore))) {
    Write-Warning ("PsBash: companion binary module PsBash.Cmdlets.dll not found beside the module " +
        "('$PSScriptRoot'). Migrated commands (ls, cat, grep, …) will not work. The PsBash package " +
        "should bundle PsBash.Cmdlets.dll; reinstall, or run: Install-Module PsBash.Cmdlets.")
}

# Global state initialized here so bash functions can access these variables
# before any bash function runs. Positional params are cleared by `set --` and
# saved/restored by every emitted bash function that references $1..$9 / $@.
if (-not (Test-Path -LiteralPath Variable:global:BashPositional)) {
    $global:BashPositional = $null
}
# $0: the `-c` NAME / script path the launcher was given; unset -> the emitted $0 defaults to 'bash'.
if (-not (Test-Path -LiteralPath Variable:global:BashPositional0)) {
    $global:BashPositional0 = $null
}
# FUNCNAME: the shell functions on the call stack, innermost first (empty at top level). A shell function is a
# global function with no module; the runtime's own helpers belong to the PsBash module.
function Get-BashFuncNames {
    $names = @(Get-PSCallStack | Select-Object -Skip 1 | Where-Object {
        $c = $_.InvocationInfo.MyCommand
        $c -and $c.CommandType -eq 'Function' -and -not $c.Module -and $c.Name -and $c.Name -notlike 'Invoke-Bash*' -and $c.Name -ne 'prompt'
    } | ForEach-Object { $_.InvocationInfo.MyCommand.Name })
    # Inside a function run from a script FILE the outermost frame is the script itself, named main (empty at top
    # level). `bash -c` and the interactive shell have no such frame (BASH_SOURCE is empty there): FUNCNAME is just `f`.
    if ($names.Count -gt 0 -and @($global:BASH_SOURCE).Count -gt 0) { $names += 'main' }
    $names
}

# ${!ref}: the value of the variable NAMED by $ref. $Ref is the value of ref ($null when unset); $RefName is ref's own
# name (an array `ref` reads as its element 0); $Pos the positional parameters. The target is a variable name, a
# positional index, a special parameter (@ * # ?), or an array reference (`a[0]`, `a[@]`, `m[key]`).
# -NameOnly returns the plain variable name the target denotes (for ${!ref:=word}).
# The text of an indirect subscript (`ref='A["$k x"]'`) as a word: quotes removed, `$name` / `${name}` expanded outside
# single quotes, `\c` escaped. Only plain variable references expand; `$(...)` stays literal text (never executed).
function Expand-BashSubscriptWord([string]$Text) {
    $sb = [System.Text.StringBuilder]::new()
    $q = [char]0
    for ($i = 0; $i -lt $Text.Length; $i++) {
        $c = $Text[$i]
        if ($q -eq [char]"'") { if ($c -eq [char]"'") { $q = [char]0 } else { [void]$sb.Append($c) }; continue }
        if ($c -eq [char]"'" -and $q -eq [char]0) { $q = $c; continue }
        if ($c -eq [char]'"') { $q = if ($q -eq [char]'"') { [char]0 } else { $c }; continue }
        if ($c -eq [char]'\' -and $i + 1 -lt $Text.Length) { $i++; [void]$sb.Append($Text[$i]); continue }
        if ($c -eq [char]'$' -and $Text.Substring($i) -match '^\$(?:\{([A-Za-z_][A-Za-z0-9_]*)\}|([A-Za-z_][A-Za-z0-9_]*))') {
            $vn = if ($Matches[1]) { $Matches[1] } else { $Matches[2] }
            $i += $Matches[0].Length - 1
            $ev = [PsBash.Cmdlets.BashVariableLookup]::Scalar($ExecutionContext.SessionState, $vn)
            [void]$sb.Append([string]$ev)
            continue
        }
        [void]$sb.Append($c)
    }
    $sb.ToString()
}

function Get-BashIndirectValue {
    param([AllowNull()]$Ref, [string]$RefName, [object[]]$Pos = @(), [switch]$NameOnly, [int]$Line = 0)
    $refSet = $null -ne $Ref
    if ($null -eq $Ref -and $RefName -match '^([A-Za-z_][A-Za-z0-9_]*)\[') {
        # `${!a[1]}` / `${!a[@]-d}`: a missing element (or no elements) is an unset name, quietly; only an unset ARRAY
        # is "a[1]: invalid indirect expansion".
        $refSet = [PsBash.Cmdlets.BashVariableLookup]::IsSet($ExecutionContext.SessionState, $Matches[1])
        if ($refSet) { return $null }
    }
    elseif ($null -eq $Ref -and $RefName) {
        $rv = [PsBash.Cmdlets.BashVariableLookup]::ArrayHolder($ExecutionContext.SessionState, $RefName)
        if ($null -ne $rv) { $refSet = $true; $Ref = if ($rv -is [System.Collections.IDictionary]) { $rv['0'] } elseif ($rv -is [System.Collections.IList]) { $rv[0] } else { $rv } }
    }
    if ($null -eq $Ref -and $RefName -eq 'OPTIND') { $Ref = '1' }
    $n = [string]$Ref
    # A failed expansion abandons the command it is part of, status 1. The mark is this call's script position,
    # which echo (FileSystemHelpers.TakeExpansionFailed) matches against its own statement.
    $at = $MyInvocation
    if ($n -eq '') {
        # bash 5: `${!ref}` with ref unset is an error, with ref set to '' an invalid (empty) name; an empty array
        # (`arr=(); ${!arr}`) is neither.
        if (-not $refSet -and $RefName -and $RefName -ne 'OPTIND') {
            $global:LASTEXITCODE = 1
            Write-BashShellDiagnostic "${RefName}: invalid indirect expansion"
            if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard("${RefName}: ", 'invalid indirect expansion') }
            $global:__BashExpansionFailed = "$($at.ScriptLineNumber):$($at.OffsetInLine)"
        }
        elseif ($null -ne $Ref) {
            $global:LASTEXITCODE = 1
            Write-BashShellDiagnostic ": invalid variable name"
            if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard(': ', 'invalid variable name') }
            $global:__BashExpansionFailed = "$($at.ScriptLineNumber):$($at.OffsetInLine)"
        }
        return $null
    }
    # The store name (BashNameCase): the caller assigns or inspects the variable by it.
    if ($NameOnly) { return [PsBash.Core.BashNameCase]::ToStore(($n -replace '\[.*$', '')) }
    if ($n -match '^[0-9]+$') {
        if ([int]$n -eq 0) { return 'bash' }
        if ([int]$n -le $Pos.Count) { return [string]$Pos[[int]$n - 1] }
        return $null
    }
    if ($n -eq '@' -or $n -eq '*') { return ($Pos -join ' ') }
    if ($n -eq '#') { return [string]$Pos.Count }
    if ($n -eq '?') { return [string]$global:LASTEXITCODE }
    # An array bash computes (FUNCNAME, GROUPS, DIRSTACK, BASH_LINENO, ...: the one table, PsBuild.ShellArrayExpr):
    # element 0, unset when there is none (`${!v+set}` for FUNCNAME at top level is empty).
    $arrExpr = [PsBash.Core.Parser.PsBuild]::ShellArrayExpr($n)
    if ($arrExpr) {
        $av = & ([scriptblock]::Create($arrExpr))
        if ($av -is [System.Collections.IDictionary]) { return $av['0'] }
        # This function is a frame of the call stack too: without it, a stack that holds only the script's `main` is
        # the top level, where FUNCNAME is unset.
        $rest = @($av | Where-Object { $_ -ne 'Get-BashIndirectValue' })
        if ($n -eq 'FUNCNAME' -and $rest.Count -eq 1 -and $rest[0] -eq 'main') { return $null }
        $first = $rest[0]
        if ($null -eq $first) { return $null }
        return [string]$first
    }
    if ($n -eq 'OPTIND' -and $null -eq $env:OPTIND -and $null -eq (Get-Variable -Name OPTIND -ValueOnly -ErrorAction Ignore)) { return '1' }
    # A subscript that leaves a quote open (`a[1"]`) is no array reference: "invalid variable name" below.
    if ($n -match '^([A-Za-z_][A-Za-z0-9_]*)\[(.*)\]$' -and [PsBash.Cmdlets.BashSubscriptExpansion]::QuotesBalanced($Matches[2])) {
        $v = [PsBash.Cmdlets.BashVariableLookup]::ArrayHolder($ExecutionContext.SessionState, $Matches[1])
        $rawSub = $Matches[2]
        $sub = $rawSub.Trim('"', "'")
        if ($null -eq $v) { return $null }
        # `ref='a[$(cmd)]'`, `ref='a[${c:-1}]'`: bash expands the subscript as a word before using it, so the command
        # runs (bash's array subscript code execution); its output is the key, or the arithmetic index.
        if ([PsBash.Cmdlets.BashSubscriptExpansion]::NeedsWordExpansion($rawSub, $true)) {
            $word = [PsBash.Cmdlets.BashSubscriptExpansion]::Expand($ExecutionContext.InvokeCommand, $rawSub)
            if ($null -eq $word) {
                $global:LASTEXITCODE = 1
                $global:__BashExpansionFailed = "$($at.ScriptLineNumber):$($at.OffsetInLine)"
                Write-BashShellDiagnostic "${n}: bad substitution"
                if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard("${n}: ", 'bad substitution') }
                return $null
            }
            if ($v -is [System.Collections.IDictionary]) { return $v[$word] }
            $rawSub = $sub = $word
        }
        if ($v -is [System.Collections.IDictionary]) {
            # An assoc key is a word: its quotes are removed wherever they are (`assoc["al"e]` is key `ale`), and a
            # variable in it expands (`ref='A[$key]'`), except inside single quotes. A command substitution is not run.
            $sub = if ($rawSub.Contains('$')) { Expand-BashSubscriptWord $rawSub } else { [PsBash.Cmdlets.BashQuoteText]::RemoveQuotes($rawSub) }
            if ($sub -eq '@' -or $sub -eq '*') { return (@($v.Values) -join ' ') }
            return $v[$sub]
        }
        if ($sub -eq '@' -or $sub -eq '*') { return (@($v) -join ' ') }
        # An indexed subscript is arithmetic (`ref='a[i+1]'`); one that does not parse (`a[~+]`) fails the expansion.
        # Only a plain decimal skips the evaluator (`ref='a[010]'` is element 8): BashArithmeticParser.PlainDecimal.
        if ($null -ne ($i = [PsBash.Core.Parser.BashArithmeticParser, PsBash.Transpiler]::PlainDecimal($sub))) { }
        else {
            $global:LASTEXITCODE = 0
            $iv = Invoke-BashArith $rawSub
            if ($global:LASTEXITCODE -ne 0 -or $null -eq $iv) {
                $global:LASTEXITCODE = 1
                if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard("${n}: ", 'arithmetic error') }
                $global:__BashExpansionFailed = "$($at.ScriptLineNumber):$($at.OffsetInLine)"
                return $null
            }
            $i = [long]$iv
        }
        $all = @($v); if ($i -lt 0) { $i += $all.Count }; if ($i -ge 0 -and $i -lt $all.Count) { return $all[$i] }
        return $null
    }
    if ($n -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') {
        # bash: `${!a}` with a='bad var name' is "invalid variable name"; the command is abandoned with status 1.
        $global:LASTEXITCODE = 1
        Write-BashShellDiagnostic "${n}: invalid variable name"
        if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard("${n}: ", 'invalid variable name') }
        $global:__BashExpansionFailed = "$($at.ScriptLineNumber):$($at.OffsetInLine)"
        return $null
    }
    # Variables bash computes on each read (the emitter inlines a direct `$RANDOM` etc. the same way); $Line is the
    # bash line of the statement doing the expansion, for LINENO.
    switch -CaseSensitive ($n) {
        'LINENO' { if ($Line -gt 0) { return [string]$Line } }
        'RANDOM' { return [string](Get-Random -Maximum 32768) }
        'SECONDS' { return [string][PsBash.Cmdlets.BashRuntime]::Seconds($ExecutionContext.SessionState) }
        'EPOCHSECONDS' { return [string][DateTimeOffset]::UtcNow.ToUnixTimeSeconds() }
        'EPOCHREALTIME' { $us = [long](([DateTimeOffset]::UtcNow - [DateTimeOffset]::UnixEpoch).Ticks / 10); return ('{0}.{1:D6}' -f [long][math]::Floor($us / 1000000), ($us % 1000000)) }
        'SRANDOM' { return [string][System.BitConverter]::ToUInt32([System.Security.Cryptography.RandomNumberGenerator]::GetBytes(4), 0) }
        'BASHPID' { return [string][PsBash.Cmdlets.BashRuntime]::BashPid($ExecutionContext.SessionState) }
        'BASH_SUBSHELL' { return [string][PsBash.Cmdlets.BashRuntime]::SubshellDepth($ExecutionContext.SessionState) }
        'BASHOPTS' { return [PsBash.Cmdlets.InvokeBashShoptCommand]::BashOpts() }
        'SHELLOPTS' { return & ([scriptblock]::Create([PsBash.Core.Parser.PsBuild]::ShellOptsExpr)) }
        { $_ -eq 'UID' -or $_ -eq 'EUID' } { return [string]$(if ($IsWindows) { [long][System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value.Split('-')[-1] } else { [long](id -u) }) }
    }
    # One chain: the shell variable, or element 0 of the array the name holds (environment-model.md section 8).
    [PsBash.Cmdlets.BashVariableLookup]::Scalar($ExecutionContext.SessionState, $n)
}

# A failed word expansion that does not end a script (a bad substitution): report it, status 1, and mark the command
# abandoned (the mark is this call's script position, as Get-BashIndirectValue sets it). Under bash -c the rest of the
# command string is discarded, so the shell ends as for a parameter error.
function Write-BashExpansionError([string]$Prefix, [string]$Message) {
    # Inside a line scope (PsBuild.DiscardLineScope) bash's DISCARD: the rest of this input line is dropped, status 1,
    # and the shell reads the next line (a -c string too).
    if ([PsBash.Cmdlets.BashLineDiscard]::Armed) {
        Write-BashShellDiagnostic "${Prefix}${Message}"
        throw [PsBash.Cmdlets.BashParamErrorException]::Discard($Prefix, $Message)
    }
    if ($env:PSBASH_DASH_C -eq '1') {
        $pe = [PsBash.Cmdlets.BashParamErrorException]::Reported($Prefix, $Message)
        Write-Error -Message ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + $pe.Message) -ErrorAction Continue
        throw $pe
    }
    $at = $MyInvocation
    $global:LASTEXITCODE = 1
    $global:__BashExpansionFailed = "$($at.ScriptLineNumber):$($at.OffsetInLine)"
    # bash also drops the rest of the input line: the commands after this one on its line are guarded by this mark
    # (PsBuild.UnlessGlobFailed, which a failglob error sets too); the next line clears it.
    $global:__BashFailGlob = $true
    Write-BashShellDiagnostic "${Prefix}${Message}"
    return $null
}

# `/tmp/x` where /tmp names no folder (PsBuild.TempDirExpr). Never an empty text: `/tmp/x` would then be `/x`. So the line
# or the shell ends here, before the command the word belongs to runs.
function Stop-BashWithoutTmp([string]$What = '/tmp') {
    $global:LASTEXITCODE = 1
    Write-BashShellDiagnostic "${What}: $([PsBash.Cmdlets.BashRuntime]::NoTmpMessage)"
    if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard("${What}: ", 'no folder') }
    throw [PsBash.Cmdlets.BashParamErrorException]::NoTmpEnd()
}

# `~` where there is no home folder: no HOME, and an account the system does not know (PsBuild.Home). As for /tmp above.
function Stop-BashWithoutHome {
    $global:LASTEXITCODE = 1
    Write-BashShellDiagnostic "~: no home folder: set HOME"
    if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard('~: ', 'no home folder') }
    throw [PsBash.Cmdlets.BashParamErrorException]::NoHomeEnd()
}

# A shell diagnostic on stderr with bash's source prefix (`t.sh: line 3: `, `bash: line 1: ` under -c, `bash: `
# interactive): ShellDiagnostic.Prefix, the one rule. REGRESSION: the expansion errors here spelled a bare "bash: ".
function Write-BashShellDiagnostic([string]$Message) {
    # A variable is named by its bash name, not its store name (`path: unbound variable`; BashNameCase.ToBashText).
    Write-BashHostStderr ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + [PsBash.Core.BashNameCase]::ToBashText($Message))
}

# `b[-5]=x`: bash's "bad array subscript", naming the element as written; status 1 and, like an expansion error, the
# rest of the input line is dropped (a line scope ends it; otherwise the line mark guards the commands after it).
function Write-BashBadSubscript([string]$Written) {
    $global:LASTEXITCODE = 1
    Write-BashShellDiagnostic "${Written}: bad array subscript"
    if ([PsBash.Cmdlets.BashLineDiscard]::Armed) { throw [PsBash.Cmdlets.BashParamErrorException]::Discard("${Written}: ", 'bad array subscript') }
    $global:__BashFailGlob = $true
}

# A word with a control character as bash's xtrace shows it: $'...' with \a \b \t \n \v \f \r \E escapes and \ooo for
# the other control characters (bash ansic_quote).
function ConvertTo-BashAnsiCQuoted([string]$s) {
    $sb = [System.Text.StringBuilder]::new("`$'")
    foreach ($c in $s.ToCharArray()) {
        $code = [int]$c
        switch ($code) {
            7 { [void]$sb.Append('\a') } 8 { [void]$sb.Append('\b') } 9 { [void]$sb.Append('\t') } 10 { [void]$sb.Append('\n') }
            11 { [void]$sb.Append('\v') } 12 { [void]$sb.Append('\f') } 13 { [void]$sb.Append('\r') } 27 { [void]$sb.Append('\E') }
            39 { [void]$sb.Append("\'") } 92 { [void]$sb.Append('\\') }
            default {
                if ($code -lt 32 -or $code -eq 127) { [void]$sb.Append('\' + [Convert]::ToString($code, 8).PadLeft(3, '0')) }
                else { [void]$sb.Append($c) }
            }
        }
    }
    [void]$sb.Append("'")
    $sb.ToString()
}

# One traced word as bash's xtrace shows it: bare when made of safe characters, otherwise single-quoted.
function ConvertTo-BashXtraceWord([string]$s) {
    if ($s -match '^[A-Za-z0-9_./:+@%=,^~-]+$') { $s }
    elseif ($s -match '[\x01-\x1f\x7f]') { ConvertTo-BashAnsiCQuoted $s }
    else { "'" + $s.Replace("'", "'\''") + "'" }
}

# set -x: the "+ cmd args" line bash prints on stderr before a command. Each argument is one source word's FIELDS, the
# words the command runs with (PsEmitter.XtraceFields): a scalar is one field, an array its elements, so a word that
# expanded to nothing (`$unset`, an empty "$@") shows nothing and a split `$x` shows each field. An assignment comes as
# @{ n = NAME; v = VALUE } and shows as NAME=VALUE (an empty value bare: `v=`). A command left with no word at all
# prints no line, as in bash. The emitter calls this only in scripts that mention set -x.
function Write-BashXtrace {
    if (-not $global:__BashXtrace) { return }
    $words = foreach ($a in $args) {
        if ($a -is [System.Collections.IDictionary]) {
            $v = [string]$a['v']
            $a['n'] + '=' + $(if ($v.Length -eq 0) { '' } else { ConvertTo-BashXtraceWord $v })
            continue
        }
        foreach ($w in @($a)) { if ($null -ne $w) { ConvertTo-BashXtraceWord ([string]$w) } }
    }
    $words = @($words)
    if ($words.Count -eq 0) { return }
    # A diverted reserved-name variable traces under its bash name (`+ path=abc`, not its store name; BashNameCase).
    Write-BashHostStderr ([PsBash.Core.BashNameCase]::ToBashText('+ ' + ($words -join ' ')))
}

# A command word that is only known at run time (`"$@"`, `$cmd`, `"$tool"`) is looked up as bash does: a shell
# function, then a builtin / ps-bash command (`false`, `true`, `echo`, `test` are not PowerShell commands of
# those names), then whatever PowerShell can find (a program on PATH). Returns something `&` can call.
function Resolve-BashCommand {
    param([string]$Name, [object[]]$Words, [switch]$Fed, [switch]$Piped, [switch]$KeepStatus, [int]$LoopMode = -1, [switch]$ForRunner)
    # A stale eval-return flag (an `eval return` at the top level leaves it) must not make the command about to run
    # look like a `return` to the check after it (PsEmitter.EmitStatement).
    $global:__BashEvalReturn = $false
    if ($Fed -or $Piped -or $PSBoundParameters.ContainsKey('Words')) {
        # -Words: an unquoted name (`$SUDO rm f`, `$CC -c x.c`) after word splitting. None: the next operand is the
        # command, and with no operand nothing runs. More than one: the rest lead the operands.
        # -Fed: the command is inside a compound command's stdin scope; it gets that stdin only if it reads stdin.
        # -Piped: the command is a pipe stage (`echo x | $c`); it gets the pipe only if it reads stdin (the block's piped branch).
        # The block is created unbound so it runs in the caller's scope, as the resolved command itself would.
        $w = @(if ($PSBoundParameters.ContainsKey('Words')) { $Words } else { $Name })
        # When nothing runs, the status is the last command substitution's, else 0. This runs before the operands
        # expand (their substitutions set it after); -KeepStatus: the words came from a substitution that already did.
        if ($w.Count -eq 0 -and -not $KeepStatus) { $global:LASTEXITCODE = 0 }
        if (-not $Fed -and -not $Piped -and $w.Count -eq 1) { return Resolve-BashCommand -Name ([string]$w[0]) -LoopMode $LoopMode }
        # -ForRunner: the caller is Invoke-BashNative (PsBuild.ProgramRunner), which starts a program itself. It
        # is given the program and the words that lead its operands, not a block.
        if ($ForRunner -and -not $Fed -and $w.Count -gt 0) {
            $c = Resolve-BashCommand -Name ([string]$w[0]) -LoopMode $LoopMode
            if ($c -is [string] -and (Get-Command -Name ([WildcardPattern]::Escape($c)) -ErrorAction Ignore | Select-Object -First 1) -is [System.Management.Automation.ApplicationInfo]) {
                return , @(@($c) + @($w | Select-Object -Skip 1))
            }
        }
        # -Fed: the block feeds the command, and starts a program the same way.
        $body = if ($ForRunner -and $Fed) { $script:BashDynamicCommandBody.Replace('& $__bc @__bargs', 'Invoke-BashNative -ExactOutput -- $__bc @__bargs') } else { $script:BashDynamicCommandBody }
        # The words are bash DATA: each is a PowerShell literal made by PsBuild.SingleQuote, the one quoting primitive (it
        # doubles U+2018-U+201B too; doubling only ' let `c='a’;Write-Host x;’b'; echo | "$c"` run Write-Host).
        $pre = foreach ($x in $w) { [PsBash.Core.Parser.PsBuild, PsBash.Transpiler]::SingleQuote([string]$x) }
        return [scriptblock]::Create('$__bw = @(' + ($pre -join ', ') + ') + @($args); $__blm = ' + $LoopMode + '; $__bfed = ' + $(if ($Fed) { '$true' } else { '$false' }) + "`n" + $body)
    }
    if ($Name -eq '') {
        # `"$empty"` / `''` as a command: bash looks up the empty name and does not find it.
        return {
            Write-Error -Message ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + ': command not found') -Category ObjectNotFound -ErrorAction Continue
            $global:LASTEXITCODE = 127
        }
    }
    if ($null -eq $Name -or $Name.Contains('/') -or $Name.Contains('\')) { return $Name }
    if ($Name -eq '[') {
        # [ ... ]: the closing bracket is not an operand of test.
        return { $a = @($args); if ($a.Count -gt 0 -and $a[-1] -eq ']') { $a = @($a | Select-Object -First ($a.Count - 1)) }; Invoke-BashTest @a }
    }
    # A command word that came from an expansion (`$cmd`) is never alias-expanded in bash, and an alias runs here
    # as a global function of its name: skip that function, so `cmd=myalias; $cmd` is the command, or not found.
    $isAlias = $global:BashUserAliases -and $global:BashUserAliases.ContainsKey($Name)
    if (-not $isAlias -and ($__fn = Get-Command -Name ([WildcardPattern]::Escape($Name)) -CommandType Function -ErrorAction Ignore)) {
        # A bash function starts with PsBuild.FunctionPrologue (the rule DeclarePrinter.IsBashFunction applies): return the
        # function itself. By name, `&` takes a PowerShell alias first, so `ls() {...}; f=ls; "$f"` and `"ls"` ran
        # Invoke-BashLs; and the old marker test never matched, so `cd() {...}; f=cd; $f` ran the cd builtin.
        if ($__fn.Definition -and $__fn.Definition.StartsWith([PsBash.Core.Parser.PsBuild, PsBash.Transpiler]::FunctionPrologue, [StringComparison]::Ordinal)) { return $__fn }
        # Any other function of the name is PowerShell's, not a bash function, and never shadows a builtin or a ps-bash
        # command: with none of those it is what `return $Name` below reaches. REGRESSIONS: `c=help; $c cd` ran PowerShell's
        # help; on Windows, whose PowerShell has `mkdir` and `more` functions, `c=mkdir; echo x | $c d` returned the bare
        # name, the run-time body took it for a function, which reads stdin, and piped the record into Invoke-BashMkdir
        # ("The input object cannot be bound", status 1). Guard: Host.Tests DynamicCommandTableGuardTests.
    }
    # A builtin the emitter implements (`eval`, `.`, `set`, `exec`, `local`, `exit`, ...; BashBuiltins.RunAsSource, the one
    # table): run as the static command `NAME 'op'...`, transpiled and run here, so `c=eval; $c 'x=1'` is `eval 'x=1'`.
    # The lookup by Get-Command alone said "eval: command not found" (and `set` reached PowerShell's Set-Variable).
    if (($__bb = 'PsBash.Core.Parser.BashBuiltins, PsBash.Transpiler' -as [type]) -and $__bb::RunAsSource.Contains($Name)) {
        return [scriptblock]::Create([PsBash.Core.Parser.PsBuild, PsBash.Transpiler]::BuiltinAsSourceScript($Name))
    }
    switch -CaseSensitive ($Name) {
        'true'  { return { $global:LASTEXITCODE = 0 } }
        ':'     { return { $global:LASTEXITCODE = 0 } }
        'false' { return { $global:LASTEXITCODE = 1 } }
        # `b=builtin; $b declare f=$x`: Invoke-BashCommand peels the wrapper and runs the rest past functions
        # (a declaration through the run-time eval, its operands already split).
        'builtin' { return { if ($args.Count -eq 0) { $global:LASTEXITCODE = 0 } else { $__psbash_argv = [string[]]$args; Invoke-BashCommand 'builtin' @__psbash_argv } } }
        # `b=break; $b`, `c=continue; $c`: what loop control does at the call site (-LoopMode, PsEmitter.NamesLoopControl:
        # 0 the keyword, which leaves the loop the command sits in; 1 bash's warning, no loop in reach; 2 end the
        # subshell) or, not given, the mode eval/source text inherited (PsBuild.RunTimeLoopControl). A bare `break`
        # with no loop in reach ended the whole script.
        { $_ -ceq 'break' -or $_ -ceq 'continue' } {
            $__lc = [PsBash.Core.Parser.PsBuild, PsBash.Transpiler]::RunTimeLoopControl($Name)
            if ($LoopMode -ge 0) { $__lc = [PsBash.Core.Parser.PsBuild, PsBash.Transpiler]::LoopModeSet($LoopMode) + $__lc }
            return [scriptblock]::Create($__lc)
        }
        # `r=return; $r 99`: the status, then the eval-return flag; the emitter checks it after a run-time command in
        # a function (PsEmitter.EmitStatement) and returns from there. At the top level there is nothing to return from.
        'return' {
            return {
                $st = if ($args.Count -gt 0) { [string]$args[0] } else { $null }
                if ($null -ne $st -and $st -notmatch '^-?[0-9]+$') {
                    Write-Error -Message ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + 'return: ' + $st + ': numeric argument required') -ErrorAction Continue
                    $global:LASTEXITCODE = 2
                } elseif ($null -ne $st) { $global:LASTEXITCODE = (([long]$st % 256) + 256) % 256 }
                if ([PsBash.Cmdlets.VarFrameStack]::Current.Depth -eq 0) {
                    Write-Error -Message ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + "return: can only ``return' from a function or sourced script") -ErrorAction Continue
                    $global:LASTEXITCODE = 2
                    return
                }
                $global:__BashEvalReturn = $true
            }
        }
    }
    $cmd = Get-Command -Name ('Invoke-Bash' + [WildcardPattern]::Escape($Name)) -CommandType Cmdlet, Function -ErrorAction Ignore
    if ($cmd) { return $cmd.Name }
    # A name the emitter maps under another command's name (`egrep` is Invoke-BashGrep -E, `gawk` Invoke-BashAwk): the
    # static table's command (PsEmitter.RunTimeMappedCommand), not a program of that name or "command not found".
    if (($__pe = 'PsBash.Core.Parser.PsEmitter, PsBash.Transpiler' -as [type]) -and ($__mapped = $__pe::RunTimeMappedCommand($Name))) { return [scriptblock]::Create($__mapped) }
    if ($isAlias) {
        $app = Get-Command -Name ([WildcardPattern]::Escape($Name)) -CommandType Application -ErrorAction Ignore | Select-Object -First 1
        if ($app) { return $app.Source }
        return {
            Write-Error -Message ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + [PsBash.Cmdlets.CommandNotFoundReport]::NotFoundMessage($Name)) -Category ObjectNotFound -TargetObject $Name -ErrorAction Continue
            $global:LASTEXITCODE = 127
        }.GetNewClosure()
    }
    return $Name
}

# Builtins a non-interactive bash on this host can only refuse or report (bash 5.2's own messages and statuses), so
# every `compgen -b` name is a command, also through `"$@"` (Resolve-BashCommand finds Invoke-Bash<Name>). There is no
# line editor (bind), no job control (suspend), no login shell (logout) and no builtin help text (help names it only).
function Write-BashBuiltinError([string]$Message, [int]$Status) {
    Write-Error -Message $Message -ErrorAction Continue
    $global:LASTEXITCODE = $Status
}
function Invoke-BashEnable {
    $optErr = [PsBash.Cmdlets.BashRuntime]::BuiltinOptionError('enable', [string[]]@($args), 'adnpsf', 'f', [PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0))
    if ($null -ne $optErr) { Write-BashHostStderr $optErr; $global:LASTEXITCODE = 2; return }
    $names = [PsBash.Core.Parser.BashBuiltins, PsBash.Transpiler]::Names
    $ops = @($args | Where-Object { -not "$_".StartsWith('-') })
    if ($ops.Count -eq 0) { foreach ($n in ($names | Sort-Object { $_ } -CaseSensitive)) { "enable $n" }; $global:LASTEXITCODE = 0; return }
    $global:LASTEXITCODE = 0
    foreach ($n in $ops) { if (-not $names.Contains("$n")) { Write-BashBuiltinError "enable: ${n}: not a shell builtin" 1 } }
}
function Invoke-BashCaller {
    # The frame arrays the shell keeps (ShellCaller has the rule). With no frame at all (`bash -c 'caller -Q'`) bash
    # fails before it reads its words; in a script or a function an option word (`-1` too) is the usage error.
    $lineNo = [string[]]@([PsBash.Cmdlets.VarFrameStack]::BashLineNo($global:BASH_SOURCE))
    if ($lineNo.Count -eq 0) { $global:LASTEXITCODE = 1; return }
    $prefix = [PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0)
    if ($args.Count -gt 0) {
        $optErr = [PsBash.Cmdlets.BashRuntime]::BuiltinOptionError('caller', [string[]]@($args), '', '', $prefix)
        if ($null -ne $optErr) { Write-BashHostStderr $optErr; $global:LASTEXITCODE = 2; return }
    }
    # An object, not a string: PowerShell hands a string parameter "" for $null, and no operand is not an empty one.
    $operand = if ($args.Count -gt 0) { [string]$args[0] } else { $null }
    $r = [PsBash.Cmdlets.ShellCaller]::Report($lineNo, [string[]]@(Get-BashFuncNames),
        [string[]]@([PsBash.Cmdlets.VarFrameStack]::BashSource($global:BASH_SOURCE)), $operand)
    if ($null -ne $r.Error) { Write-BashHostStderr ($prefix + $r.Error); Write-BashHostStderr ([PsBash.Cmdlets.ShellCaller]::Usage) }
    if ($null -ne $r.Output) { Emit-BashLine -Text ($r.Output + "`n") }
    $global:LASTEXITCODE = $r.Status
}
function Invoke-BashDisown {
    $optErr = [PsBash.Cmdlets.BashRuntime]::BuiltinOptionError('disown', [string[]]@($args), 'ahr', '', [PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0))
    if ($null -ne $optErr) { Write-BashHostStderr $optErr; $global:LASTEXITCODE = 2; return }
    $ids = @($args | Where-Object { -not "$_".StartsWith('-') })
    if ($ids.Count -eq 0) { $ids = @('current') }
    foreach ($id in $ids) { Write-BashBuiltinError "disown: ${id}: no such job" 1 }
}
function Invoke-BashBind {
    $prefix = [PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0)
    Write-BashHostStderr ($prefix + 'bind: warning: line editing not enabled')
    $optErr = [PsBash.Cmdlets.BashRuntime]::BuiltinOptionError('bind', [string[]]@($args), 'lpsvPSVXmfqurx', 'mfqurx', $prefix)
    if ($null -ne $optErr) { Write-BashHostStderr $optErr; $global:LASTEXITCODE = 2; return }
    $global:LASTEXITCODE = 0
}
function Invoke-BashSuspend {
    if ($args -contains '--help') { 'suspend: suspend [-f]'; '    Suspend shell execution.'; $global:LASTEXITCODE = 2; return }
    Write-BashBuiltinError 'suspend: cannot suspend: no job control' 1
}
function Invoke-BashLogout { Write-BashBuiltinError "logout: not login shell: use ``exit'" 1 }
# The rest of Resolve-BashCommand's -Words / -Fed block, given $__bw (every word: the command, then its operands) and
# $__bfed, $__blm (the -LoopMode). Its operands are $__bargs, never $__bp: that name marks a bash function's scope
# (PsBuild.FunctionPrologue, found by PsBuild.PublishParkedLocals). A user function reads stdin like a program; a ps-bash command reads it per StdinReaders, the rule the
# emitter applies to a literal command name. A command that does not read stdin is never piped to: a cmdlet with no
# pipeline-input parameter fails to bind a record, and on an empty pipeline it never runs at all.
$script:BashDynamicCommandBody = @'
if ($__bw.Count -eq 0) { return }
$__bn = [string]$__bw[0]
$__bc = Resolve-BashCommand -Name $__bn -LoopMode $__blm
$__bargs = @($__bw | Select-Object -Skip 1)
if ($__bc -is [string]) { $__bc = Resolve-BashProgram $__bc $__bargs }
$__bfn = $__bc -is [System.Management.Automation.FunctionInfo] -or ($__bc -is [string] -and $__bc -ceq $__bn -and $__bn -ne '' -and
        (Get-Command -Name ([WildcardPattern]::Escape($__bn)) -CommandType Function -ErrorAction Ignore))
if ($__bfed -and $__bfn) {
    # A function is not piped to: its readers take from the scope's cursor themselves, a line at a time, as when it is
    # called by name. Piped, it was handed EVERYTHING left (`c=f; { $c; $c; } < in` gave the second call nothing).
    & $__bc @__bargs
} elseif ($__bfed) {
    # StdinReaders.Plan, the one decision a literal name gets too (PsEmitter.EmitSimpleFed): a program (or a name not
    # found) has the stdin as its process stdin, never a feed piped in, which waited for a first record - `$PY -c ...`
    # hung under an open, silent launcher stdin.
    $__bplan = $(if ($__bsr = 'PsBash.Core.Parser.StdinReaders' -as [type]) { [string]$__bsr::Plan($__bn, [string[]]$__bargs) } else { 'ProcessStdin' })
    if ($__bplan -eq 'Pipe') {
        & { $__psbash_q = $global:__BashStdIn; $__psbash_r = $null; while ($__psbash_q -and $__psbash_q.TryDequeue([ref]$__psbash_r)) { $__psbash_r } } | Invoke-BashNative -PipedInput -- $__bc @__bargs
    } elseif ($__bplan -eq 'ProcessStdin' -and $__bn -ne '') {
        $__psbash_native_stdin = Enter-BashNativeStdin $__bn
        try { & $__bc @__bargs } finally { Exit-BashNativeStdin $__psbash_native_stdin }
    } else { & $__bc @__bargs }
} elseif ($MyInvocation.ExpectingInput) {
    # Piped (`echo x | $c`): the same StdinReaders rule. A command that does not read stdin drains it and runs; piped a
    # record, a cmdlet with no pipeline-input parameter failed to bind it and never ran (`c="seq 2"; echo x | $c`).
    # A function reads stdin like a program, whatever its name (`cat() {...}; echo x | "cat"`).
    $__bread = $__bfn -or $(if ($__bsr = 'PsBash.Core.Parser.StdinReaders' -as [type]) { $__bsr::ShouldFeed($__bn, [string[]]$__bargs) } else { $true })
    if ($__bread) { $input | & $__bc @__bargs } else { $null = @($input); & $__bc @__bargs }
}
else { & $__bc @__bargs }
'@

# OPTIND starts at 1 (getopts reads it; scripts print it); the host setup script does the same before the first command.
if ($null -eq $env:OPTIND) { $env:OPTIND = '1' }

# BASH_SOURCE: the script file (and, while `source` runs, the sourced files above it); empty for `-c`.
if (-not (Test-Path -LiteralPath Variable:global:BASH_SOURCE)) {
    $global:BASH_SOURCE = @()
}

# --- Error Mode ---
# Controls how errors are reported:
#   'Bash'       — errors go to stderr via [Console]::Error, no PS error records,
#                   $global:LASTEXITCODE set on every failure (default)
#   'PowerShell' — errors use Write-Error (PS error records with stack traces)
$script:BashErrorMode = 'Bash'

function Set-BashErrorMode {
    param([ValidateSet('Bash','PowerShell')][string]$Mode)
    $script:BashErrorMode = $Mode
}

function Write-BashStderrRecord {
    # The record writer behind Write-BashHostStderr. It is a SEPARATE function on purpose:
    # PowerShell sets $? = $false for the command that writes an error record, so if the
    # public writer wrote it, `echo x >&2 || echo fb` would run fb and `$?` would read 1.
    # A record written by a function the caller's command CALLS leaves the caller's $? true.
    [CmdletBinding()]
    param([string]$Text, [switch]$NoNewline)
    # A bash stderr line never terminates anything, whatever the caller's preference.
    $ErrorActionPreference = 'Continue'
    # `printf x >&2` / `echo -n x >&2` write no newline: mark the record so every consumer (host STDERR
    # frame, `2> f`, `2>&1`) writes exactly the text — the rule is [PsBash.Core.StderrRecord]::Payload.
    $target = if ($NoNewline) { [PsBash.Cmdlets.BashRuntime]::StderrNoTrailingNewlineMarker } else { $null }
    $PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new(
        [System.IO.IOException]::new($Text), 'BashError', 'NotSpecified', $target))
}

function Write-BashHostStderr {
    <#
    .SYNOPSIS
        Write bash stderr text: the target of `cmd >&2` (piped) and of Write-BashError in
        Bash error mode (-Message).
    .DESCRIPTION
        Emitted as an ErrorRecord on PowerShell's error stream — the same channel every
        cmdlet diagnostic uses — so bash redirection applies to it: `f 2>/dev/null` (2>$null)
        silences it, `2>&1` merges it into stdout, `2> file` writes it (Invoke-BashRedirect
        -ErrorPath), and `$(…)` does not capture it. Unredirected, the host's SdkWorker delivers
        each record inline, in order with stdout, as a STDERR frame (the host's own fd 2 is
        detached, so this is its only stderr path). It used to call $Host.UI.WriteErrorLine,
        which NO redirection can see: `{ echo e >&2; } 2>/dev/null` still printed `e`.
        Writing stderr is not a failure in bash: $? stays true, $LASTEXITCODE is untouched
        (see Write-BashStderrRecord).
    #>
    param(
        [Parameter(Position = 0)][string]$Message,
        [Parameter(ValueFromPipeline)]$InputObject
    )
    process {
        if ($PSBoundParameters.ContainsKey('InputObject')) {
            if ($null -ne $InputObject) {
                # The record's exact bytes (the one record -> bytes rule): `echo $'a\n' >&2` writes a\n\n.
                Write-BashStderrRecord -Text ([PsBash.Cmdlets.BashRuntime]::RecordBytes($InputObject)) -NoNewline
            }
        } elseif ($PSBoundParameters.ContainsKey('Message')) {
            Write-BashStderrRecord -Text $Message
        }
    }
}

function Write-BashError {
    <#
    .SYNOPSIS
        Emit a bash-style error to stderr and set $global:LASTEXITCODE.
        In PowerShell mode, falls back to Write-Error.
    #>
    param(
        [Parameter(Mandatory)][string]$Message,
        [int]$ExitCode = 1
    )
    $global:LASTEXITCODE = $ExitCode
    if ($script:BashErrorMode -eq 'Bash') {
        Write-BashHostStderr $Message
    } else {
        Write-Error -Message $Message -ErrorAction Continue
    }
}

# --- Platform Detection ---

function Get-BashPlatform {
    [CmdletBinding()]
    [OutputType([string])]
    param()

    if ($IsWindows) { return 'Windows' }
    if ($IsLinux)   { return 'Linux' }
    if ($IsMacOS)   { return 'macOS' }
    return 'Unknown'
}

# --- Process Substitution Helper ---

function Invoke-ProcessSub {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [scriptblock]$Command,
        # The reader reads text (`grep x < <(cat f)`): f's byte-order mark is left out, as on a pipe.
        [switch]$AsText
    )

    $subDir = [System.IO.Path]::Combine(([PsBash.Cmdlets.BashRuntime]::ScratchDir() ?? (Stop-BashWithoutTmp 'process substitution')), 'ps-bash', 'proc-sub')
    [void][System.IO.Directory]::CreateDirectory($subDir)

    # The consumer reads $tmp during the same command and nothing deletes it after,
    # so in a long-lived daemon host these files accumulate unbounded. Best-effort
    # reap any older than a few minutes — well past the lifetime of the command that
    # created them, so an in-flight substitution is never swept out from under a reader.
    # Only psub-* files: mktemp's default directory is this one too, and a script's
    # mktemp file is its own to delete (an older one was reaped mid-script).
    try {
        $cutoff = [DateTime]::UtcNow.AddMinutes(-5)
        foreach ($old in [System.IO.Directory]::EnumerateFiles($subDir, 'psub-*')) {
            try {
                if ([System.IO.File]::GetLastWriteTimeUtc($old) -lt $cutoff) {
                    [System.IO.File]::Delete($old)
                }
            } catch { }
        }
    } catch { }

    $tmp = [System.IO.Path]::Combine($subDir, 'psub-' + [System.IO.Path]::GetRandomFileName())
    $writer = $null
    try {
        # STREAM the producer into the file: each record is encoded (exact bytes, \n boundary unless the
        # record is unterminated — the worker serializer's rule) and written as it is produced, so the
        # whole output is never collected. The consumer still starts after the producer finishes.
        $writer = [PsBash.Cmdlets.ProcessSubFileWriter]::new($tmp, $AsText)
        & $Command | ForEach-Object { $writer.Add($_) }
        $writer.Dispose()
        $writer = $null
        # The script sees this word (`wc -l <(cmd)` prints it): a shell path, C:/..., never C:\... (paths.md).
        return [PsBash.Cmdlets.BashRuntime]::ToShellPath($tmp)
    }
    catch {
        if ($null -ne $writer) { $writer.Dispose() }
        # Not Remove-Item: a `\` or `[` in the temp folder's name leaves the file behind.
        try { [System.IO.File]::Delete($tmp) } catch { }
        throw
    }
}

# An empty file for an output process substitution (`cmd > >(body)`): cmd writes it, body then reads it.
# The emitted code deletes it after body ran; Invoke-ProcessSub's reaper sweeps any left behind.
function New-BashProcessSubPath {
    $subDir = [System.IO.Path]::Combine(([PsBash.Cmdlets.BashRuntime]::ScratchDir() ?? (Stop-BashWithoutTmp 'process substitution')), 'ps-bash', 'proc-sub')
    [void][System.IO.Directory]::CreateDirectory($subDir)
    $tmp = [System.IO.Path]::Combine($subDir, 'psub-' + [System.IO.Path]::GetRandomFileName())
    [System.IO.File]::WriteAllBytes($tmp, [byte[]]@())
    return [PsBash.Cmdlets.BashRuntime]::ToShellPath($tmp)   # a word the script sees, like Invoke-ProcessSub's
}

# RC-8a: Invoke-ProcessSubSource was migrated from this psm1 to a binary
# cmdlet in PsBash.Cmdlets (InvokeProcessSubSourceCommand.cs). As a psm1
# function it introduced a script function scope, so source <(...) env vars
# and function defs landed in the function/module scope and were discarded
# on return. Cmdlets do not push a script scope frame, so
# InvokeCommand.InvokeScript(useNewScope:false) from the cmdlet targets the
# eval pipeline's scope — exactly where bash 'source' wants the names to land.

# String-capture variant: runs the producer scriptblock and returns its
# combined bash text output as a single string. Useful for consumers that
# need the raw bash text (e.g. eval <(...)).
function Invoke-ProcessSubString {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [scriptblock]$Command
    )
    $output = & $Command
    $sb = [System.Text.StringBuilder]::new()
    foreach ($item in $output) {
        [void]$sb.Append((Get-BashText -InputObject $item).TrimEnd("`r`n"))
        [void]$sb.Append("`n")
    }
    return $sb.ToString().TrimEnd("`n")
}

# placeholder — activated by T10c when emitter routes mapped-command consumers here
# Pipeline-object variant: runs the producer scriptblock and yields its
# output objects directly into the pipeline. Useful when the consumer is
# a ps-bash mapped command that accepts pipeline objects (e.g. sort, uniq).
# Currently unused by EmitProcessSub (which always emits Invoke-ProcessSub for
# the temp-file path). T10c will teach the emitter to route mapped-command
# consumers through this function so typed pipeline objects survive the seam.
function Invoke-ProcessSubPipeline {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [scriptblock]$Command
    )
    & $Command
}

# --- Centralized File I/O Helpers ---

function Read-BashFileBytes {
    <#
    .SYNOPSIS
        Read a file as text with CRLF normalization.
        Uses [IO.File]::ReadAllText() which handles BOM detection internally.
        Returns $null and writes a bash-style error on failure.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [string]$Command
    )

    $Path = [PsBash.Cmdlets.BashRuntime]::NormalizeWindowsPath($Path)
    try {
        $rawText = [PsBash.Cmdlets.BashRuntime]::ReadRawText($Path)
    } catch {
        $normalized = [PsBash.Cmdlets.BashRuntime]::ToShellPath($Path)
        $ex = $_.Exception
        $inner = $ex.InnerException
        $isNotFound = ($ex -is [System.IO.FileNotFoundException]) -or
                      ($ex -is [System.IO.DirectoryNotFoundException]) -or
                      ($inner -is [System.IO.FileNotFoundException]) -or
                      ($inner -is [System.IO.DirectoryNotFoundException])
        $msg = if ($isNotFound) { 'No such file or directory' } else { $ex.Message }
        Write-BashError -Message "${Command}: ${normalized}: ${msg}"
        return $null
    }

    $rawText -replace "`r`n", "`n"
}

function Open-BashFileReader {
    <#
    .SYNOPSIS
        Open a StreamReader for a file with BOM-aware UTF-8 decoding.
        Returns $null and writes a bash-style error on failure.
    #>
    [CmdletBinding()]
    [OutputType([System.IO.StreamReader])]
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [string]$Command
    )

    $Path = [PsBash.Cmdlets.BashRuntime]::NormalizeWindowsPath($Path)
    try {
        $fs = [System.IO.FileStream]::new(
            $Path,
            [System.IO.FileMode]::Open,
            [System.IO.FileAccess]::Read,
            [System.IO.FileShare]::Read,
            4096,
            [System.IO.FileOptions]::SequentialScan
        )
    } catch {
        $normalized = [PsBash.Cmdlets.BashRuntime]::ToShellPath($Path)
        $ex = $_.Exception
        $inner = $ex.InnerException
        $isNotFound = ($ex -is [System.IO.FileNotFoundException]) -or
                      ($ex -is [System.IO.DirectoryNotFoundException]) -or
                      ($inner -is [System.IO.FileNotFoundException]) -or
                      ($inner -is [System.IO.DirectoryNotFoundException])
        $msg = if ($isNotFound) { 'No such file or directory' } else { $ex.Message }
        Write-BashError -Message "${Command}: ${normalized}: ${msg}"
        return $null
    }

    # Skip UTF-8 BOM if present
    $bom = [byte[]]::new(3)
    $read = $fs.Read($bom, 0, 3)
    $hasBom = ($read -ge 3 -and $bom[0] -eq 0xEF -and $bom[1] -eq 0xBB -and $bom[2] -eq 0xBF)
    if (-not $hasBom -and $read -gt 0) {
        $null = $fs.Seek(0, 'Begin')
    }

    $encoding = [PsBash.Cmdlets.BashRuntime]::RawEncoding
    [System.IO.StreamReader]::new($fs, $encoding, $false)
}

function Read-BashFileStreaming {
    <#
    .SYNOPSIS
        Stream lines from a file one at a time via the pipeline.
        No string[] allocation — each line is yielded individually.
        Caller must handle $null return (file not found).
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [string]$Command,

        [int]$MaxLines = 0
    )

    $reader = Open-BashFileReader -Path $Path -Command $Command
    if ($null -eq $reader) { return }

    try {
        $emitted = 0
        while ($null -ne ($line = $reader.ReadLine())) {
            $line
            $emitted++
            if ($MaxLines -gt 0 -and $emitted -ge $MaxLines) { break }
        }
    } finally {
        $reader.Dispose()
    }
}

function Read-BashFileLines {
    <#
    .SYNOPSIS
        Read a file into an array of lines (no trailing newlines on each line).
        Returns $null and writes a bash-style error on failure.
        Uses streaming internally to avoid triple materialization.
    #>
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [string]$Command
    )

    $reader = Open-BashFileReader -Path $Path -Command $Command
    if ($null -eq $reader) { return $null }

    try {
        $lines = [System.Collections.Generic.List[string]]::new()
        while ($null -ne ($line = $reader.ReadLine())) {
            $lines.Add($line)
        }
        # Write-Output -NoEnumerate prevents PowerShell from unwrapping a single-element array
        # to a scalar when the caller assigns the result to a variable. Without this, a file
        # with one line returns a plain string that lacks .Count under Set-StrictMode.
        Write-Output -NoEnumerate $lines.ToArray()
    } finally {
        $reader.Dispose()
    }
}

function Write-BashFileText {
    <#
    .SYNOPSIS
        Write text to a file. Returns $true on success, $false on failure.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Text,

        [Parameter(Mandatory)]
        [string]$Command,

        [switch]$Append
    )

    try {
        [PsBash.Cmdlets.BashRuntime]::WriteRawText($Path, $Text, [bool]$Append)
        return $true
    } catch {
        $normalized = [PsBash.Cmdlets.BashRuntime]::ToShellPath($Path)
        Write-BashError -Message "${Command}: ${normalized}: $($_.Exception.Message)"
        return $false
    }
}

function Get-BashItem {
    <#
    .SYNOPSIS
        Wrapper around Get-Item -LiteralPath -Force with error handling.
        Returns $null and writes a bash-style error on failure.
    #>
    [CmdletBinding()]
    [OutputType([System.IO.FileSystemInfo])]
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [string]$Command,

        [Parameter()]
        [string]$Verb = 'cannot access'
    )

    try {
        # The runtime path policy (/tmp → the caller's temporary folder, unix drive paths) — as every cmdlet resolver,
        # so `find $d` (d=/tmp) walks the directory `cat $d/f` reads. Errors keep the typed $Path.
        $native = [PsBash.Cmdlets.BashRuntime]::MapPath($Path)
        # A name Get-Item would read as another one ('\' off Windows; a quoted ~ or drive name in transpiled bash) or look
        # up in the folder before, after a cd the location could not follow.
        if ([PsBash.Cmdlets.BashRuntime]::MisreadsName($ExecutionContext.SessionState, $native)) { [PsBash.Cmdlets.BashRuntime]::LiteralItem($ExecutionContext.SessionState, $native) }
        else { Get-Item -LiteralPath $native -Force -ErrorAction Stop }
    } catch {
        $normalized = [PsBash.Cmdlets.BashRuntime]::ToShellPath($Path)
        $ex = $_.Exception
        $inner = $ex.InnerException
        $isNotFound = ($ex -is [System.IO.FileNotFoundException]) -or
                      ($ex -is [System.IO.DirectoryNotFoundException]) -or
                      ($inner -is [System.IO.FileNotFoundException]) -or
                      ($inner -is [System.IO.DirectoryNotFoundException]) -or
                      ($ex.GetType().Name -eq 'ItemNotFoundException') -or
                      ($ex.Message -match 'Cannot find path|does not exist|cannot find the path')
        $msg = if ($isNotFound) { 'No such file or directory' } else { $ex.Message }
        Write-BashError -Message "${Command}: ${Verb} '${normalized}': ${msg}"
        return $null
    }
}

function Get-BashTestItem {
    <#
    .SYNOPSIS
        The item a file comparison ([ a -nt b ], -ot, -ef) reads: Get-Item -LiteralPath -Force, $null when nothing is
        there. A name Get-Item would read as another one (BashRuntime.MisreadsName) is looked up as written.
    #>
    param([Parameter(Position = 0)] $Path)
    if ($Path -is [string] -and [PsBash.Cmdlets.BashRuntime]::MisreadsName($ExecutionContext.SessionState, $Path)) {
        try { return [PsBash.Cmdlets.BashRuntime]::LiteralItem($ExecutionContext.SessionState, $Path) } catch { return $null }
    }
    Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
}

function Test-BashPath {
    <#
    .SYNOPSIS
        The emitted unary file tests: [ -e x ], [ -f x ] (-PathType Leaf), [ -d x ] (-PathType Container),
        [ -s x ] (-NonEmpty), [ -h x ] / [ -L x ] (-Link).
    .DESCRIPTION
        Test-Path / Get-Item on the literal name: the shell has expanded an unquoted pattern, so [ -e 'q[b]' ] is not
        true because of a file qb. A name PowerShell's provider would read as another one (BashRuntime.MisreadsName) is
        answered by Invoke-BashTest.
    #>
    param(
        [Parameter(Position = 0)] $Path,
        [string]$PathType = 'Any',
        [switch]$NonEmpty,
        [switch]$Link
    )
    if ($Path -is [string] -and [PsBash.Cmdlets.BashRuntime]::MisreadsName($ExecutionContext.SessionState, $Path)) {
        $op = if ($Link) { '-h' } elseif ($NonEmpty) { '-s' } elseif ($PathType -eq 'Leaf') { '-f' } elseif ($PathType -eq 'Container') { '-d' } else { '-e' }
        $saved = $global:LASTEXITCODE
        $null = Invoke-BashTest $op $Path
        $ok = $global:LASTEXITCODE -eq 0
        $global:LASTEXITCODE = $saved
        return $ok
    }
    if ($Link) { return [bool]((Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue).Attributes -band [System.IO.FileAttributes]::ReparsePoint) }
    if ($NonEmpty) { return ((Test-Path -LiteralPath $Path -PathType Leaf) -and ((Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue).Length -gt 0)) }
    Test-Path -LiteralPath $Path -PathType $PathType
}

function Read-BashFileRaw {
    <#
    .SYNOPSIS
        Read a file as raw bytes. Returns $null and writes a bash-style error on failure.
    #>
    [CmdletBinding()]
    [OutputType([byte[]])]
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [string]$Command
    )

    try {
        [System.IO.File]::ReadAllBytes($Path)
    } catch {
        $normalized = [PsBash.Cmdlets.BashRuntime]::ToShellPath($Path)
        Write-BashError -Message "${Command}: ${normalized}: $($_.Exception.Message)"
        return $null
    }
}

function Write-BashFileRaw {
    <#
    .SYNOPSIS
        Write raw bytes to a file. Returns $true on success, $false on failure.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)]
        [string]$Path,

        [Parameter(Mandatory)]
        [byte[]]$Data,

        [Parameter(Mandatory)]
        [string]$Command
    )

    try {
        [System.IO.File]::WriteAllBytes($Path, $Data)
        return $true
    } catch {
        $normalized = [PsBash.Cmdlets.BashRuntime]::ToShellPath($Path)
        Write-BashError -Message "${Command}: ${normalized}: $($_.Exception.Message)"
        return $false
    }
}

# --- BashObject Factory ---

function Add-BashArray {
    # `a+=(x)`. The emitter calls BashIndexedArray.Append directly; this stays for scripts written against the module.
    param($Current, $Items)
    return ,[PsBash.Cmdlets.BashIndexedArray]::Append($Current, $Items)
}

function ConvertTo-BashIntegerArray {
    <#
    .SYNOPSIS
        The elements an array write stores under the integer attribute (`declare -ai a=(1+1 x*2)`, `a+=(…)`,
        `read -a`, `mapfile`): each element's text evaluated as arithmetic, in order, after every word was expanded
        (bash). A list stays a list; an indexed (sparse) or associative table is converted in place and returned.
        An element that is no expression is a failed WORD: inside a line scope the rest of the line is dropped, as
        bash drops it. -KeepStatus: the status is the command's own (`read`, `mapfile`), unless an element failed.
        -Before: the array before a builtin that writes some elements only (`mapfile -O N`): an element still equal to
        its old value was not written and is left alone (bash converts only what is assigned). Under `set -u` an
        unbound name ends the command (Assert-BashArithBound).
    #>
    param($__psbashItems, [Alias('KeepStatus')][switch]$__psbashKeepStatus, [Alias('Before')]$__psbashBefore)
    $__psbashStatus = $global:LASTEXITCODE
    $global:__BashExpansionFailed = $false
    if ($__psbashItems -is [System.Collections.IDictionary]) {
        foreach ($__psbashK in @($__psbashItems.Keys)) {
            if ($null -ne $__psbashBefore -and (Test-BashElementKept $__psbashBefore $__psbashK $__psbashItems[$__psbashK])) { continue }
            $__psbashItems[$__psbashK] = [string]$(Invoke-BashArith ([string]$__psbashItems[$__psbashK]))
            Assert-BashArithBound
        }
        if ($__psbashKeepStatus -and -not $global:__BashExpansionFailed) { $global:LASTEXITCODE = $__psbashStatus }
        return $__psbashItems
    }
    if ($null -eq $__psbashItems) { return $null }
    $__psbashI = 0
    $__psbashOut = [object[]]@(foreach ($__psbashV in @($__psbashItems)) {
        if ($null -ne $__psbashBefore -and (Test-BashElementKept $__psbashBefore $__psbashI $__psbashV)) { $__psbashV }
        else { [string]$(Invoke-BashArith ([string]$__psbashV)); Assert-BashArithBound }
        $__psbashI++
    })
    if ($__psbashKeepStatus -and -not $global:__BashExpansionFailed) { $global:LASTEXITCODE = $__psbashStatus }
    return ,$__psbashOut
}

function Test-BashElementKept {
    # ConvertTo-BashIntegerArray -Before: element KEY of BEFORE (a list, an indexed table, or a scalar as element 0)
    # has the text VALUE, so the builtin did not write it. KEY is a number already (an indexed table's key or a
    # list position), never text.
    param($__psbashBefore, $__psbashKey, $__psbashValue)
    $__psbashOld = if ($__psbashBefore -is [System.Collections.IDictionary]) { $__psbashBefore[$__psbashKey] }
        elseif ($__psbashBefore -is [array]) { if ($__psbashKey -lt $__psbashBefore.Count) { $__psbashBefore[$__psbashKey] } }
        elseif ($__psbashKey -eq 0) { $__psbashBefore }
    return $null -ne $__psbashOld -and [string]$__psbashOld -ceq [string]$__psbashValue
}

function Assert-BashArithBound {
    # After an integer attribute's Invoke-BashArith: under `set -u` an unbound name was reported (the cmdlet set
    # $global:__BashUnbound) and ends the command, as the emitted PsBuild.ArithNounsetGuard does (bash 5.2: a script exits 1).
    if ($global:__BashUnbound) {
        $__psbashUn = $global:__BashUnbound
        $global:__BashUnbound = $null
        throw [PsBash.Cmdlets.BashParamErrorException]::Reported($__psbashUn + ': ', 'unbound variable')
    }
}

function Get-BashIntegerElement {
    <#
    .SYNOPSIS
        The value an integer array's element write stores (Set-BashElement -Integer): VALUE as arithmetic, and for
        `a[i]+=v` the element's old value as arithmetic plus it (bash evaluates the old value first). $null when an
        expression failed: outside a line scope the failure is marked and nothing is stored (inside one it drops the line).
        Under `set -u` an unbound name ends the command (Assert-BashArithBound).
    #>
    param($__psbashOld, $__psbashNew, [Alias('Append')][switch]$__psbashAppend)
    $global:__BashExpansionFailed = $false
    if ($__psbashAppend) {
        $__psbashO = [string]$(Invoke-BashArith ([string]$__psbashOld)); Assert-BashArithBound
        if ($global:__BashExpansionFailed) { return $null }
    }
    $__psbashN = [string]$(Invoke-BashArith ([string]$__psbashNew)); Assert-BashArithBound
    if ($global:__BashExpansionFailed) { return $null }
    if (-not $__psbashAppend) { return $__psbashN }
    $__psbashSum = [string]$(Invoke-BashArith "($__psbashO)+($__psbashN)")
    if ($global:__BashExpansionFailed) { return $null }
    return $__psbashSum
}

function Set-BashElement {
    <#
    .SYNOPSIS
        `name[key]=value` / `name[key]+=value`. An associative array (hashtable) is keyed by the string; an indexed
        array evaluates the subscript as ARITHMETIC (`a[i+1]`, `a[$n]`), and an index past the end pads the gap
        (a PowerShell array cannot be indexed past its Count). Returns the array/table to assign back.
        -Integer: the array has the integer attribute (`declare -ai`): the value is evaluated as arithmetic AFTER
        the subscript (`a[i++]=i` stores 1 at 0), and `+=` adds it to the element's value (Get-BashIntegerElement).
    #>
    param($__psbashTarget, [string]$__psbashKey, $__psbashValue, [Alias('Append')][switch]$__psbashAppend,
        # The element as the script wrote it (`b[$i]`), which a bad subscript is reported as.
        [Alias('Written')][string]$__psbashWritten,
        [Alias('Integer')][switch]$__psbashInteger)
    if (-not $__psbashWritten) { $__psbashWritten = "[${__psbashKey}]" }
    $__psbashSparse = $__psbashTarget -is [PsBash.Cmdlets.BashSparseArray]
    if ($__psbashTarget -is [System.Collections.IDictionary] -and -not $__psbashSparse) {
        if ($__psbashInteger) {
            $__psbashValue = Get-BashIntegerElement $__psbashTarget[$__psbashKey] $__psbashValue -Append:$__psbashAppend
            if ($null -eq $__psbashValue) { return $__psbashTarget }
            $__psbashAppend = $false
        }
        $__psbashTarget[$__psbashKey] = if ($__psbashAppend) { "$($__psbashTarget[$__psbashKey])$__psbashValue" } else { $__psbashValue }
        return $__psbashTarget
    }
    $__psbashIdx = 0L
    # Evaluated as a WORD (`$(`): a failed subscript discards the rest of the line, as in bash (`a[1/0]=x; echo no`
    # prints nothing); outside a line scope it marks the expansion failed and nothing is assigned.
    # Only a plain decimal skips the evaluator (`a[010]=x` is element 8): BashArithmeticParser.PlainDecimal.
    if ($null -ne ($__psbashPlain = [PsBash.Core.Parser.BashArithmeticParser, PsBash.Transpiler]::PlainDecimal($__psbashKey))) { $__psbashIdx = $__psbashPlain }
    else {
        $global:__BashExpansionFailed = $false
        $__psbashIdx = [long]$(Invoke-BashArith $__psbashKey -Subscript)
        if ($global:__BashExpansionFailed) { return $__psbashTarget }
    }
    if ($__psbashSparse) {
        $__psbashAt = $__psbashTarget.Resolve($__psbashIdx)
        if ($null -eq $__psbashAt) { Write-BashBadSubscript $__psbashWritten; return $__psbashTarget }
        if ($__psbashInteger) {
            $__psbashValue = Get-BashIntegerElement $__psbashTarget[$__psbashAt] $__psbashValue -Append:$__psbashAppend
            if ($null -eq $__psbashValue) { return $__psbashTarget }
            $__psbashAppend = $false
        }
        $__psbashTarget[$__psbashAt] = if ($__psbashAppend) { "$($__psbashTarget[$__psbashAt])$__psbashValue" } else { $__psbashValue }
        return $__psbashTarget
    }
    # Dense: a persistent vector, so the write costs O(log32 n) and the caller's copy (a subshell's, a saved scope's)
    # is left as it was. It used to copy the whole array per write, which made an `a[i]=v` loop O(n^2).
    $__psbashVec = [PsBash.Cmdlets.BashIndexedArray]::ToVector($__psbashTarget)
    if ($__psbashIdx -lt 0) { $__psbashIdx += $__psbashVec.Count }
    if ($__psbashIdx -lt 0) { Write-BashBadSubscript $__psbashWritten; return ,$__psbashVec }
    if ($__psbashInteger) {
        $__psbashValue = Get-BashIntegerElement $(if ($__psbashIdx -lt $__psbashVec.Count) { $__psbashVec[[int]$__psbashIdx] }) $__psbashValue -Append:$__psbashAppend
        if ($null -eq $__psbashValue) { return ,$__psbashVec }
        $__psbashAppend = $false
    }
    if ($__psbashIdx -gt $__psbashVec.Count) {
        # A gap: a dense array cannot hold it, so the array becomes a sparse one.
        $__psbashSp = [PsBash.Cmdlets.BashSparseArray]::FromList($__psbashVec)
        $__psbashSp[$__psbashIdx] = if ($__psbashAppend) { "$($__psbashValue)" } else { $__psbashValue }
        return $__psbashSp
    }
    return ,[PsBash.Cmdlets.BashIndexedArray]::SetElement($__psbashVec, $__psbashIdx, $__psbashValue, [bool]$__psbashAppend)
}

function Set-BashDisplayProperty {
    # Normalizes BashText by stripping any trailing \n.
    # ToString() is now provided at the type level via Update-TypeData (module init),
    # so per-object ScriptMethod is no longer needed.
    # REFACTOR-2 Phase 2: trailing-\n normalization delegates to the shared C#
    # helper [PsBash.Cmdlets.BashRuntime]::NormalizeBashText.
    param([PSCustomObject]$Object)
    if ($Object.BashText) {
        $Object.BashText = [PsBash.Cmdlets.BashRuntime]::NormalizeBashText($Object.BashText)
    }
    $Object
}

function New-BashObject {
    # REFACTOR-2 Phase 2: thin wrapper delegating to the shared AOT-safe C#
    # helper [PsBash.Cmdlets.BashRuntime]::NewBashObject. The helper reproduces
    # the exact contract: TextOutput fast path returns a plain string; the
    # typed / NoTrailingNewline path returns a PSObject with PSTypeName +
    # BashText (+ optional NoTrailingNewline / Command note properties).
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$BashText,

        [Parameter()]
        [string]$TypeName = 'PsBash.TextOutput',

        [switch]$NoTrailingNewline,

        [string]$Command
    )

    [PsBash.Cmdlets.BashRuntime]::NewBashObject(
        $BashText, $TypeName, [bool]$NoTrailingNewline, $Command)
}

function Emit-BashLine {
    # Splits text on newlines and emits one BashObject per line.
    # Matches bash semantics: stdout is a byte stream, \n is a record boundary.
    # Sources (printf, echo -e, heredocs) call this for text output.
    # New-BashObject stays unchanged for typed objects (LsEntry, CatLine, PsEntry).
    # Accepts -Text parameter (direct call) or pipeline input (heredoc piping).
    # REFACTOR-2 Phase 2: line-splitting delegates to the shared C# helper
    # [PsBash.Cmdlets.BashRuntime]::EmitBashLines.
    param([string]$Text, [string]$Command)
    $pipelineInput = @($input)
    if (-not $Text -and $pipelineInput.Count -gt 0) {
        $Text = $pipelineInput -join "`n"
    }
    if (-not $Text) { return }
    foreach ($obj in [PsBash.Cmdlets.BashRuntime]::EmitBashLines($Text, $Command)) {
        $obj
    }
}

# --- Glob Expansion ---

function Resolve-BashGlob {
    # Expands glob patterns in file operands, matching bash behavior.
    # Literal paths pass through unchanged. Patterns with *, ?, or a [..] character
    # class are resolved. Returns expanded list of file paths.
    param([string[]]$Paths)
    $resolved = [System.Collections.Generic.List[string]]::new()
    foreach ($p in $Paths) {
        # `\*` names no drive root: a name that begins with a backslash matches nothing (one rule, in C#).
        if ($p -match '[*?[]' -and [PsBash.Cmdlets.BashGlobText]::BeginsNameWithBackslash($p)) { $resolved.Add($p); continue }
        # Runtime safety net: on Windows, map unix-style drive paths
        # (/c/.., /mnt/c/..) and native drive variants (c:/..) to a native
        # Windows path via the SAME shared mapper the transpiler uses, so a
        # direct/interactive user who types a unix path gets the file they
        # meant instead of one resolved against C:\c\.. . Routed through the
        # BashRuntime forwarder (NOT a direct [PsBash.Core.WindowsPath]
        # reference): that Transpiler type is not always loaded in a psm1-only
        # runspace (e.g. isolated Pester), but the Cmdlets static always is.
        # No-op off-Windows.
        $p = [PsBash.Cmdlets.BashRuntime]::NormalizeWindowsPath($p)
        # *, ?, or a [..] character class → glob. A lone unmatched '[' resolves to
        # nothing and falls through as a literal path (bash treats it literally too).
        if ($p -match '[*?[]') {
            $expanded = @(if ([PsBash.Cmdlets.BashRuntime]::MisreadsName($ExecutionContext.SessionState, $p)) {
                [PsBash.Cmdlets.BashRuntime]::ResolvedProviderPaths($ExecutionContext.SessionState, $p)
            } else { Resolve-Path -Path $p -ErrorAction SilentlyContinue | ForEach-Object { $_.Path } })
            if ($expanded.Count -eq 0) {
                # No matches — pass through literally so the caller can emit its own error
                $resolved.Add($p)
            } else {
                foreach ($e in $expanded) { $resolved.Add($e) }
            }
        } else {
            # Resolve relative paths against PowerShell's $PWD (not .NET CurrentDirectory). An EMPTY
            # operand stays empty: PowerShell resolves '' to the current directory (FileSystemHelpers.ProviderPath).
            $resolved.Add($(if ($p -eq '') { '' } else { [PsBash.Cmdlets.BashRuntime]::UnresolvedProviderPath($ExecutionContext.SessionState, $p) }))
        }
    }
    $resolved
}

# --- Arg Parser ---

function ConvertFrom-BashArgs {
    # REFACTOR-2 Phase 2: thin wrapper delegating to the shared AOT-safe C#
    # helper [PsBash.Cmdlets.BashRuntime]::ConvertFromBashArgs. The helper
    # reproduces the exact contract: -- ends flags, recognized long flags,
    # bundled short flags, an unrecognized bundle char turns the whole token
    # into an operand. The return shape is the same @{ Flags; Operands }
    # hashtable callers already destructure (Flags is an ordinal
    # Dictionary[string,bool]; Operands is a List[string]).
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [AllowEmptyString()]
        [string[]]$Arguments,

        [Parameter(Mandatory)]
        [System.Collections.IDictionary]$FlagDefs
    )

    $parsed = [PsBash.Cmdlets.BashRuntime]::ConvertFromBashArgs($Arguments, $FlagDefs)
    @{
        Flags    = $parsed.Flags
        Operands = $parsed.Operands
    }
}

# --- Escape Sequence Processing ---

function Expand-EscapeSequences {
    # REFACTOR-2 Phase 2: thin wrapper delegating to the shared AOT-safe C#
    # helper [PsBash.Cmdlets.BashRuntime]::ExpandEscapeSequences. The helper
    # reproduces the exact sentinel-based two-pass scheme (\\ -> NUL sentinel
    # -> expand \n\t\r\a\b\f\v -> restore sentinel to literal backslash).
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Text
    )

    [PsBash.Cmdlets.BashRuntime]::ExpandEscapeSequences($Text)
}

# --- Case-sensitive flag dictionary helper ---

function New-FlagDefs {
    # REFACTOR-2 Phase 2: thin wrapper delegating to the shared AOT-safe C#
    # helper [PsBash.Cmdlets.BashRuntime]::NewFlagDefs, which builds the same
    # ordinal Dictionary[string,string] from a flat flag/description entry list
    # and throws on an odd-length list.
    [CmdletBinding()]
    [OutputType([System.Collections.Generic.Dictionary[string,string]])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [AllowEmptyCollection()]
        [string[]]$Entries
    )

    [PsBash.Cmdlets.BashRuntime]::NewFlagDefs($Entries)
}

# --- echo Command ---
# REFACTOR-2 Phase 1b note: Invoke-BashEcho was NOT migrated to a binary
# cmdlet. echo's bash flags -e / -n / -E prefix-match PowerShell common
# parameters (-ErrorAction etc.) under PSCmdlet parameter binding — `-e`
# binds ambiguously and never reaches a ValueFromRemainingArguments param.
# The psm1 `param()` form (no [CmdletBinding()]) takes no common parameters,
# so $args receives -e/-n/-E literally. echo therefore stays a psm1 function.
# (Invoke-BashPrintf and Invoke-BashPwd, which have no colliding short flags,
# WERE migrated — see PsBash.Cmdlets/InvokeBashPrintfCommand.cs / InvokeBashPwdCommand.cs.)

# --- echo Command ---
# Invoke-BashEcho migrated to a binary cmdlet
# (PsBash.Cmdlets/InvokeBashEchoCommand.cs). The emitter force-quotes -e/-E so
# they reach the cmdlet's Arguments with case intact (the binder cannot
# disambiguate them); the `Set-Alias echo -> Invoke-BashEcho` below resolves to
# the cmdlet.

# --- printf Command ---
# REFACTOR-2 Phase 1b: Invoke-BashPrintf migrated to a binary cmdlet
# (PsBash.Cmdlets/InvokeBashPrintfCommand.cs). The psm1 no longer defines it;
# the `Set-Alias printf -> Invoke-BashPrintf` line below resolves to the cmdlet.

# --- Human-readable Size Formatter ---

function Format-BashSize {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [long]$Bytes
    )

    if ($Bytes -lt 1024) {
        return "$Bytes"
    }

    $units = @('K', 'M', 'G', 'T', 'P')
    $value = [double]$Bytes
    $unitIdx = -1

    while ($value -ge 1024 -and $unitIdx -lt ($units.Count - 1)) {
        $value /= 1024
        $unitIdx++
    }

    if ($value -ge 10) {
        $rounded = [System.Math]::Ceiling($value)
        return "{0}{1}" -f $rounded, $units[$unitIdx]
    }
    $rounded = [System.Math]::Ceiling($value * 10) / 10
    return "{0:F1}{1}" -f $rounded, $units[$unitIdx]
}

# --- Bash Date Formatter ---

function Format-BashDate {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [datetime]$Date
    )

    $now = [datetime]::Now
    $sixMonthsAgo = $now.AddMonths(-6)

    $month = $Date.ToString('MMM', [System.Globalization.CultureInfo]::InvariantCulture)
    $day = $Date.Day.ToString().PadLeft(2)

    if ($Date -lt $sixMonthsAgo -or $Date -gt $now) {
        return "$month $day  $($Date.Year)"
    }
    $time = $Date.ToString('HH:mm')
    return "$month $day $time"
}

# --- Unix File Mode to Permission String ---

function ConvertTo-PermissionString {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [int]$Mode
    )

    $sb = [System.Text.StringBuilder]::new(9)
    $bits = @(
        @(256, 'r'), @(128, 'w'), @(64, 'x'),
        @(32, 'r'),  @(16, 'w'),  @(8, 'x'),
        @(4, 'r'),   @(2, 'w'),   @(1, 'x')
    )
    foreach ($pair in $bits) {
        if ($Mode -band $pair[0]) {
            [void]$sb.Append($pair[1])
        } else {
            [void]$sb.Append('-')
        }
    }
    $sb.ToString()
}

# --- ls Provider Architecture ---
# ls is a binary cmdlet as of REFACTOR-2 Phase 1d (InvokeBashLsCommand.cs).
# It owns Tier 2 -- the real-filesystem hot path (System.IO streaming, no
# Get-ChildItem / Get-Acl) -- entirely in C#. Tiers 1 and 3 stay here in psm1
# because both touch module-scoped state the cmdlet cannot reach:
#   Tier 1. Custom providers -- user-registered handlers for synthetic paths
#           ($script:BashLsProviders, registered via Register-BashLsProvider).
#   Tier 3. PS provider fallback -- Get-ChildItem for Registry:, Cert:,
#           Variable:, custom PSDrives, etc.
# The cmdlet calls the Get-BashLsProviderEntries shim below for any target
# that is not a real filesystem directory or file.
#
# Register a custom provider:
#   Register-BashLsProvider -Name 'MyProvider' -Detect { param($path) $path.StartsWith('myfs:') } -List { param($path,$flags) <yield LsEntry objects> }

$script:BashLsProviders = [System.Collections.Generic.List[hashtable]]::new()

function Register-BashLsProvider {
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Detect,   # ($path) -> $true if this provider handles it
        [Parameter(Mandatory)][scriptblock]$List       # ($path, $flags) -> LsEntry objects
    )
    $script:BashLsProviders.Add(@{ Name = $Name; Detect = $Detect; List = $List })
}

# Build an LsEntry from a real System.IO.FileSystemInfo — no Get-Acl, no Get-ChildItem.
function Get-LsEntryFromFsi {
    [OutputType([PSCustomObject])]
    param([Parameter(Mandatory)][System.IO.FileSystemInfo]$Item)

    $attrs    = $Item.Attributes
    $isDir    = $Item -is [System.IO.DirectoryInfo]
    $isLink   = [bool]($attrs -band [System.IO.FileAttributes]::ReparsePoint)
    $typeChar = if ($isDir) { 'd' } elseif ($isLink) { 'l' } else { '-' }

    if ($IsWindows) {
        # Derive permissions from attributes — no ACL call (avoids Get-Acl latency and reserved-name failures)
        $ro    = [bool]($attrs -band [System.IO.FileAttributes]::ReadOnly)
        $execExts = '.exe','.bat','.cmd','.ps1','.sh','.com'
        $isExec = $isDir -or ($execExts -contains $Item.Extension.ToLowerInvariant())
        $r = 'r'; $w = if ($ro) { '-' } else { 'w' }; $x = if ($isExec) { 'x' } else { '-' }
        $perm = "$typeChar$r$w$x$r-$x$r-$x"
        $owner = $env:USERNAME; $group = $env:USERNAME
    } else {
        $mode = [int]$Item.UnixFileMode
        $perm = "$typeChar$(ConvertTo-PermissionString -Mode $mode)"
        $owner = ''; $group = ''; $links = 1
        # lstat in-process + the per-id name cache (what the ls cmdlet does): this helper builds an entry per
        # listed item for custom ls providers, and a `stat` child per call made each entry cost a process spawn.
        $st = [Activator]::CreateInstance([PsBash.Core.Platform.PosixStatInfo])   # an out struct needs a value, not $null
        if ([PsBash.Core.Platform.PosixStat]::Current -ne [PsBash.Core.Platform.StatLayout]::Unsupported) {
            if ([PsBash.Core.Platform.PosixStat]::TryLStat($Item.FullName, [ref]$st)) {
                $n = $null
                $owner = if ([PsBash.Core.Platform.AccountNames]::TryUserName($st.Uid, [ref]$n)) { $n } else { "$($st.Uid)" }
                $group = if ([PsBash.Core.Platform.AccountNames]::TryGroupName($st.Gid, [ref]$n)) { $n } else { "$($st.Gid)" }
                $links = [int][Math]::Min($st.LinkCount, [int]::MaxValue)
            }
        } else {
            $statArgs = if ($IsMacOS) { @('-f','%Su %Sg',$Item.FullName) } else { @('-c','%U %G',$Item.FullName) }
            $statOut = & ([PsBash.Cmdlets.BashRuntime]::SystemToolPath('stat')) @statArgs 2>$null
            if ($statOut) { $parts = $statOut -split ' ',2; $owner = $parts[0]; $group = $parts[1] }
        }
    }

    [PSCustomObject]@{
        PSTypeName   = 'PsBash.LsEntry'
        Name         = $Item.Name
        FullPath     = $Item.FullName
        IsDirectory  = $isDir
        IsSymlink    = $isLink
        SizeBytes    = if ($isDir) { 4096L } else { ([System.IO.FileInfo]$Item).Length }
        Permissions  = $perm
        LinkCount    = if ($IsWindows) { 1 } else { $links }
        Owner        = $owner
        Group        = $group
        LastModified = $Item.LastWriteTime
        BashText     = ''
    }
}

# Build a best-effort LsEntry from any PSItem (Registry key, Cert, custom PSDrive item, etc.)
function Get-LsEntryFromPsItem {
    [OutputType([PSCustomObject])]
    param([Parameter(Mandatory)]$Item)

    $name  = if ($Item.PSChildName) { $Item.PSChildName } elseif ($Item.Name) { $Item.Name } else { "$Item" }
    $isDir = [bool]$Item.PSIsContainer
    $size  = if ($Item.PSObject.Properties['Length']) { [long]$Item.Length } else { 0L }
    $mtime = if ($Item.PSObject.Properties['LastWriteTime']) { $Item.LastWriteTime } else { [datetime]::MinValue }
    $perm  = if ($isDir) { 'dr-xr-xr-x' } else { '-r--r--r--' }

    [PSCustomObject]@{
        PSTypeName   = 'PsBash.LsEntry'
        Name         = $name
        FullPath     = if ($Item.PSPath) { $Item.PSPath } else { $name }
        IsDirectory  = $isDir
        IsSymlink    = $false
        SizeBytes    = $size
        Permissions  = $perm
        LinkCount    = 1
        Owner        = ''
        Group        = ''
        LastModified = $mtime
        BashText     = ''
    }
}

# Kept for backward-compat callers outside of ls (find, stat).
function Get-BashFileInfo {
    [CmdletBinding()]
    [OutputType([PSCustomObject])]
    param([Parameter(Mandatory)][System.IO.FileSystemInfo]$Item)
    Get-LsEntryFromFsi -Item $Item
}

# --- Format ls -l line ---

function Format-LsLine {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [PSCustomObject]$Entry,

        [Parameter()]
        [switch]$HumanReadable
    )

    $size = if ($HumanReadable) {
        (Format-BashSize -Bytes $Entry.SizeBytes).PadLeft(4)
    } else {
        $Entry.SizeBytes.ToString().PadLeft(8)
    }

    $date = Format-BashDate -Date $Entry.LastModified

    "{0} {1} {2} {3} {4} {5} {6}" -f `
        $Entry.Permissions,
        $Entry.LinkCount,
        $Entry.Owner,
        $Entry.Group,
        $size,
        $date,
        $Entry.Name
}

# --- ls Grid Formatting ---

function Get-LsDisplayName {
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [PSCustomObject]$Entry
    )

    $name = $Entry.Name
    if ($Entry.IsDirectory) {
        $name += '/'
    }
    $name
}

function Format-LsGrid {
    [CmdletBinding()]
    [OutputType([string[]])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [AllowEmptyCollection()]
        [string[]]$Names,

        [Parameter()]
        [int]$TerminalWidth = 80
    )

    if ($Names.Count -eq 0) { return @() }
    if ($Names.Count -eq 1) { return @($Names[0]) }

    $columnGap = 2
    $maxNameLen = 0
    foreach ($n in $Names) {
        if ($n.Length -gt $maxNameLen) { $maxNameLen = $n.Length }
    }

    $bestCols = 1
    $bestColWidths = @($maxNameLen)

    $maxPossibleCols = [Math]::Max(1, [Math]::Floor($TerminalWidth / ($columnGap + 1)))
    if ($maxPossibleCols -gt $Names.Count) { $maxPossibleCols = $Names.Count }

    for ($tryCol = $maxPossibleCols; $tryCol -ge 2; $tryCol--) {
        $rows = [Math]::Ceiling($Names.Count / $tryCol)
        $colWidths = [int[]]::new($tryCol)

        for ($c = 0; $c -lt $tryCol; $c++) {
            $widest = 0
            for ($r = 0; $r -lt $rows; $r++) {
                $idx = $r + $c * $rows
                if ($idx -lt $Names.Count -and $Names[$idx].Length -gt $widest) {
                    $widest = $Names[$idx].Length
                }
            }
            $colWidths[$c] = $widest
        }

        $totalWidth = 0
        for ($c = 0; $c -lt $tryCol; $c++) {
            $totalWidth += $colWidths[$c]
            if ($c -lt $tryCol - 1) { $totalWidth += $columnGap }
        }

        if ($totalWidth -le $TerminalWidth) {
            $bestCols = $tryCol
            $bestColWidths = $colWidths
            break
        }
    }

    $rows = [Math]::Ceiling($Names.Count / $bestCols)
    $lines = [System.Collections.Generic.List[string]]::new()

    for ($r = 0; $r -lt $rows; $r++) {
        $parts = [System.Text.StringBuilder]::new()
        for ($c = 0; $c -lt $bestCols; $c++) {
            $idx = $r + $c * $rows
            if ($idx -ge $Names.Count) { break }
            $name = $Names[$idx]
            if ($c -lt $bestCols - 1) {
                $padded = $name.PadRight($bestColWidths[$c] + $columnGap)
                [void]$parts.Append($padded)
            } else {
                [void]$parts.Append($name)
            }
        }
        $lines.Add($parts.ToString())
    }

    $lines.ToArray()
}

# --- ls Command ---

# Invoke-BashLs migrated to a binary cmdlet in PsBash.Cmdlets.dll
# (REFACTOR-2 Phase 1d -- InvokeBashLsCommand.cs). It is the final leaf of
# REFACTOR-2 Phase 1. The psm1 no longer defines Invoke-BashLs or its ls-only
# helper Test-IsExecutable; the cmdlet reimplements the pure helper web
# (Get-LsEntryFromFsi / ConvertTo-PermissionString / Format-BashSize /
# Format-BashDate / Format-LsLine / Test-IsExecutable) in C# and owns Tier 2
# (the real-filesystem hot path) plus the uniform sort + format pass. The
# Set-Alias 'ls' line below resolves to the cmdlet. ls's short flags
# (-l -a -A -h -R -S -t -r -1 -p -d -F -i -s) do not prefix-collide with any
# PowerShell common parameter, so no explicit SwitchParameter was needed.
#
# Tier 1 (custom $script:BashLsProviders) and Tier 3 (PS-provider fallback:
# Registry:, Cert:, custom PSDrives) reference module-scoped psm1 state a
# binary cmdlet cannot reach, so they stay here behind the Get-BashLsProviderEntries
# shim, which the cmdlet calls for any target that is not a real filesystem
# directory or file. The shim returns raw, unsorted, unformatted PsBash.LsEntry
# objects; the cmdlet sorts and formats every tier uniformly.

function Get-BashLsProviderEntries {
    # Tier 1 + Tier 3 of the ls strategy, kept in psm1 because both reference
    # module-scoped state ($script:BashLsProviders) or PS-provider cmdlets.
    # Emits raw PsBash.LsEntry objects (BashText left empty -- the binary
    # cmdlet formats them). On a target that resolves to nothing anywhere,
    # emits a bash-style error via Write-BashError -ExitCode 2 and yields
    # nothing, exactly as the original Invoke-BashLs did.
    [OutputType('PsBash.LsEntry')]
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$Target,
        # The operand as the user wrote it: a name of a custom provider's own (docker:x) is not a path.
        [string]$Typed = $Target,
        [switch]$ShowHidden,
        [switch]$Recursive,
        [switch]$DirOnly
    )

    # Tier 1: custom provider.
    foreach ($cp in $script:BashLsProviders) {
        $name = if (& $cp.Detect $Target) { $Target } elseif ($Typed -cne $Target -and (& $cp.Detect $Typed)) { $Typed } else { $null }
        if ($null -ne $name) {
            $flags = @{ Long = $false; Hidden = [bool]$ShowHidden; Recursive = [bool]$Recursive }
            foreach ($e in (& $cp.List $name $flags)) { $e }
            return
        }
    }

    # Tier 3: PS provider fallback (Registry:, Cert:, custom PSDrives).
    # Not for a name Get-Item would misread: in bash `Env:` is a file name, and after a cd the location could not follow
    # a relative name would be looked up in the folder before.
    $psItem = $null
    if (-not [PsBash.Cmdlets.BashRuntime]::MisreadsName($ExecutionContext.SessionState, $Target)) {
        try { $psItem = Get-Item -LiteralPath $Target -Force -ErrorAction Stop } catch { }
    }

    if ($null -ne $psItem) {
        if ($psItem.PSIsContainer -and -not $DirOnly) {
            $children = Get-ChildItem -LiteralPath $Target -Force -ErrorAction SilentlyContinue
            foreach ($child in $children) {
                if (-not $ShowHidden -and $child.Name[0] -eq '.') { continue }
                Get-LsEntryFromPsItem -Item $child
            }
        } else {
            Get-LsEntryFromPsItem -Item $psItem
        }
        return
    }

    # Not found anywhere: emit an ERROR RECORD (not Write-BashError, whose Bash mode writes straight to
    # the host and is immune to `2>/dev/null`). The binary cmdlet captures it with an inner 2>&1 and
    # re-reports it through its own error stream, naming the operand as typed.
    Write-Error -Message "ls: cannot access '$Target': No such file or directory" -ErrorAction Continue
}

# --- cat Command ---

# Invoke-BashCat migrated to a binary cmdlet in PsBash.Cmdlets.dll
# (REFACTOR-2 Phase 1c — InvokeBashCatCommand.cs). The psm1 no longer defines
# this function; the cmdlet is the sole implementation and the Set-Alias 'cat'
# line below resolves to it. cat's -n/-b/-s/-E/-T flags do not collide with any
# PowerShell common-parameter prefix, so a clean PSCmdlet migration was safe.

# --- File Redirect Helper ---
# Invoke-BashRedirect migrated to a binary cmdlet
# (PsBash.Cmdlets/InvokeBashRedirectCommand.cs). The emitter pipes stdout into
# `Invoke-BashRedirect -Path file [-Append]` for > / >> redirects; -Path/-Append
# are PowerShell-style flags that bind directly to the cmdlet.

# --- BashText Extraction Helper ---

function Get-BashText {
    # REFACTOR-2 Phase 2: thin wrapper delegating to the shared AOT-safe C#
    # helper [PsBash.Cmdlets.BashRuntime]::GetBashText: null -> '', string ->
    # itself, an object exposing a BashText property -> that value, otherwise
    # the object's ToString().
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)]
        [AllowNull()]
        $InputObject
    )

    [PsBash.Cmdlets.BashRuntime]::GetBashText($InputObject)
}

# --- grep Command ---

# Invoke-BashGrep migrated to binary cmdlet PsBash.Cmdlets.InvokeBashGrepCommand (REFACTOR-2 Phase 4 follow-on). Set-Alias 'grep' below resolves to that cmdlet.

# --- Human-Numeric Comparator ---

function ConvertFrom-HumanNumeric {
    [CmdletBinding()]
    [OutputType([double])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Value
    )

    $trimmed = $Value.Trim()
    if ($trimmed -eq '') { return 0.0 }

    $multipliers = @{
        'K' = 1024.0
        'M' = 1048576.0
        'G' = 1073741824.0
        'T' = 1099511627776.0
        'P' = 1125899906842624.0
    }

    if ($trimmed -cmatch '^([0-9]*\.?[0-9]+)\s*([KMGTP])$') {
        $num = [double]$Matches[1]
        $suffix = $Matches[2]
        return $num * $multipliers[$suffix]
    }

    $parsed = 0.0
    if ([double]::TryParse($trimmed, [ref]$parsed)) {
        return $parsed
    }
    return 0.0
}

# --- Version Comparator ---

function Compare-Version {
    [CmdletBinding()]
    [OutputType([int])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Left,

        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Right
    )

    $leftParts = $Left -split '[.\-]'
    $rightParts = $Right -split '[.\-]'
    $max = [System.Math]::Max($leftParts.Count, $rightParts.Count)

    for ($i = 0; $i -lt $max; $i++) {
        $lp = if ($i -lt $leftParts.Count) { $leftParts[$i] } else { '0' }
        $rp = if ($i -lt $rightParts.Count) { $rightParts[$i] } else { '0' }

        $ln = 0; $rn = 0
        $lIsNum = [int]::TryParse($lp, [ref]$ln)
        $rIsNum = [int]::TryParse($rp, [ref]$rn)

        if ($lIsNum -and $rIsNum) {
            if ($ln -ne $rn) { return ($ln - $rn) }
        } else {
            $cmp = [string]::Compare($lp, $rp, [System.StringComparison]::Ordinal)
            if ($cmp -ne 0) { return $cmp }
        }
    }
    return 0
}

# --- Month Comparator ---

function ConvertFrom-MonthName {
    [CmdletBinding()]
    [OutputType([int])]
    param(
        [Parameter(Mandatory)]
        [AllowEmptyString()]
        [string]$Value
    )

    $monthMap = @{
        'jan' = 1; 'feb' = 2; 'mar' = 3; 'apr' = 4
        'may' = 5; 'jun' = 6; 'jul' = 7; 'aug' = 8
        'sep' = 9; 'oct' = 10; 'nov' = 11; 'dec' = 12
    }

    $trimmed = $Value.Trim().ToLower()
    if ($trimmed.Length -ge 3) {
        $key = $trimmed.Substring(0, 3)
        if ($monthMap.ContainsKey($key)) { return $monthMap[$key] }
    }
    return 0
}

# --- sort Command ---

# Invoke-BashSort migrated to a binary cmdlet in PsBash.Cmdlets.dll
# (REFACTOR-2 follow-on — InvokeBashSortCommand.cs). The psm1 no longer
# defines this function; the cmdlet is the sole implementation and the
# Set-Alias 'sort' line below resolves to it. sort's -c, -d, and -V flags
# prefix-collide with -Confirm / -Debug / -Verbose; they are declared as
# explicit SwitchParameter C / D / V on the cmdlet so the binder routes the
# bare tokens by exact-name match. -t SEP / -k POS value-bearing flags and
# -r / -n / -u / -f / -h / -M / -b / -s short flags (plus bundled forms) all
# stay in $Arguments and are recovered by the manual scan, byte-for-byte
# against the psm1 oracle.

# --- head Command ---

# Invoke-BashHead migrated to a binary cmdlet in PsBash.Cmdlets.dll
# (REFACTOR-2 Phase 1c — InvokeBashHeadCommand.cs). The psm1 no longer defines
# this function; the cmdlet is the sole implementation and the Set-Alias 'head'
# line below resolves to it. head's -n/-c flags do not collide with any
# PowerShell common-parameter prefix, so a clean PSCmdlet migration was safe.

# --- tail Command ---

# Invoke-BashTail migrated to a binary cmdlet in PsBash.Cmdlets.dll
# (REFACTOR-2 Phase 1c — InvokeBashTailCommand.cs). The psm1 no longer defines
# this function; the cmdlet is the sole implementation and the Set-Alias 'tail'
# line below resolves to it. tail's -n/-c/-f/-s flags do not collide with any
# PowerShell common-parameter prefix, so a clean PSCmdlet migration was safe.
# The -f follow path is implemented in C# via FileInfo polling (Thread.Sleep),
# honoring PSCmdlet.Stopping for Ctrl-C — parity with the psm1 Start-Sleep loop.

# --- wc Command ---

# Invoke-BashWc migrated to a binary cmdlet in PsBash.Cmdlets.dll
# (REFACTOR-2 Phase 1c — InvokeBashWcCommand.cs). The psm1 no longer defines
# this function; the cmdlet is the sole implementation and the Set-Alias 'wc'
# line below resolves to it. wc's -l/-w/-c flags do not collide with any
# PowerShell common-parameter prefix, so a clean PSCmdlet migration was safe.

# Invoke-BashFind migrated to a binary cmdlet in PsBash.Cmdlets.dll
# (REFACTOR-2 Phase 3 follow-on - InvokeBashFindCommand.cs). The psm1 no
# longer defines this function; the cmdlet is the sole implementation and
# the Set-Alias 'find' line below resolves to it. find's predicate flags
# (-name -type -size -maxdepth -mtime -empty -print0 -exec) are full words
# that do not prefix-collide with any PowerShell common parameter, so a
# clean PSCmdlet migration was safe. Get-BashFileInfo stays in psm1 because
# Invoke-BashStat (still a psm1 function) depends on it; the find cmdlet
# duplicates the relevant slice in C# (BuildFileInfo).

# --- stat Command ---

# Invoke-BashStat MIGRATED to a binary cmdlet (REFACTOR-2 Phase 4 follow-on).
# See src/PsBash.Cmdlets/InvokeBashStatCommand.cs. The psm1 function (and its
# Format-StatString helper) is intentionally removed: a script function would
# shadow the cmdlet of the same name. The `Set-Alias stat` line below still
# resolves because PsBash.Cmdlets.dll registers the cmdlet before this module
# runs. The psm1 Get-BashFileInfo helper remains because other psm1 functions
# (e.g. Invoke-BashDu pre-migration callers, out-of-tree callers) still
# reference it.

# Invoke-BashCp / Mv / Rm / Mkdir / Rmdir migrated to binary cmdlets (REFACTOR-2):
# see InvokeBashCp/Mv/Rm/Mkdir/RmdirCommand.cs and FileSystemHelpers.cs in PsBash.Cmdlets.

# Invoke-Bashtouch+ln migrated to binary cmdlet (REFACTOR-2): see InvokeBash*Command.cs in PsBash.Cmdlets.


# --- ps Command ---


# Invoke-BashPs MIGRATED to a binary cmdlet (REFACTOR-2 follow-on).
# See src/PsBash.Cmdlets/InvokeBashPsCommand.cs. The psm1 function definition
# is intentionally removed: a script function would shadow the cmdlet of the
# same name (PowerShell function precedence > cmdlet). The `Set-Alias ps ->
# Invoke-BashPs` line below still resolves because Import-Module of
# PsBash.Cmdlets.dll registers the cmdlet before this module runs.

# --- awk Command ---
# Migrated to a binary cmdlet: src/PsBash.Cmdlets/InvokeBashAwkCommand.cs, backed
# by a real recursive-descent AWK interpreter (AwkInterpreter / AwkLexer /
# AwkParser / AwkMachine / AwkValue / AwkPrintf). The psm1 function web
# (Invoke-BashAwk, ConvertFrom-AwkProgram, Split-AwkFields, Read-AwkBlock,
# Test-AwkPattern, Resolve-AwkExpression, Expand-AwkString, Invoke-AwkAction,
# Split-AwkStatements, Split-AwkFuncArgs, Format-AwkPrintf, Resolve-AwkStringFunc)
# was a regex/string-scan approximation; the C# port closes the five differential
# parity gaps it could not express (field string-concat, += accumulation,
# index() in print position, split() into an array, if/else). psm1's Set-Alias
# 'awk' line below resolves to the cmdlet.

# --- cut Command ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashCutCommand.cs (REFACTOR-2 follow-on).

# tr -> InvokeBashTrCommand.cs (REFACTOR-2 follow-on, see PsBash.Cmdlets/InvokeBashTrCommand.cs)

# --- uniq Command --- migrated to InvokeBashUniqCommand.cs (REFACTOR-2 follow-on)

# --- rev Command --- migrated to InvokeBashRevCommand.cs (REFACTOR-2 follow-on)

# --- nl Command --- migrated to InvokeBashNlCommand.cs (REFACTOR-2 follow-on)

# --- diff Command --- migrated to InvokeBashDiffCommand.cs (REFACTOR-2 follow-on)

# comm Command: migrated to InvokeBashCommCommand.cs (REFACTOR-2 follow-on).

# column Command: migrated to InvokeBashColumnCommand.cs (REFACTOR-2 follow-on).

# --- join Command ---
# Migrated to binary cmdlet in src/PsBash.Cmdlets/InvokeBashJoinCommand.cs

# --- paste Command ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashPasteCommand.cs (REFACTOR-2 follow-on).

# --- tee Command ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashTeeCommand.cs (REFACTOR-2 follow-on).

# Invoke-BashLess / Invoke-BashMore migrated to binary cmdlets
# (PsBash.Cmdlets.dll: InvokeBashLessCommand / InvokeBashMoreCommand).
# REFACTOR-2 follow-on. The Set-Alias lines below resolve to the cmdlets.

# --- xargs Command ---

# Invoke-BashXargs migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashXargsCommand.cs (REFACTOR-2 follow-on).

# --- jq Command ---

# JSON string-literal escape (backslash, quote, control chars) + surrounding quotes.
# Shared by string values AND object keys — keys were previously quoted WITHOUT
# escaping, so a key containing " or \ produced invalid JSON.
function ConvertTo-JqJsonStringLiteral {
    param([string]$s)
    $escaped = $s -replace '\\', '\\' -replace '"', '\"' -replace "`n", '\n' -replace "`r", '\r' -replace "`t", '\t' -replace "`b", '\b' -replace "`f", '\f'
    # Any remaining control char (< 0x20) has no short JSON escape -- emit \uXXXX
    # so the result stays valid JSON instead of embedding a raw control byte.
    if ($escaped -match '[\x00-\x1f]') {
        $sb = [System.Text.StringBuilder]::new($escaped.Length)
        foreach ($ch in $escaped.ToCharArray()) {
            $code = [int]$ch
            if ($code -lt 0x20) {
                $sb.Append(('\u{0:x4}' -f $code)) | Out-Null
            } else {
                $sb.Append($ch) | Out-Null
            }
        }
        $escaped = $sb.ToString()
    }
    return "`"$escaped`""
}

function ConvertTo-JqJson {
    param([object]$Value, [bool]$Compact, [bool]$SortKeys, [bool]$RawOutput)

    if ($null -eq $Value) { return 'null' }

    if ($Value -is [bool]) {
        if ($Value) { return 'true' } else { return 'false' }
    }
    if ($Value -is [int] -or $Value -is [long] -or $Value -is [decimal]) {
        # Invariant culture: a comma-decimal locale would otherwise render "$Value"
        # as e.g. "1,5" (invalid JSON).
        return $Value.ToString([System.Globalization.CultureInfo]::InvariantCulture)
    }
    if ($Value -is [double]) {
        return $Value.ToString('R', [System.Globalization.CultureInfo]::InvariantCulture)
    }
    if ($Value -is [string]) {
        if ($RawOutput) { return $Value }
        return ConvertTo-JqJsonStringLiteral $Value
    }
    if ($Value -is [array] -or $Value -is [System.Collections.IList]) {
        $items = @(foreach ($item in $Value) {
            ConvertTo-JqJson -Value $item -Compact $Compact -SortKeys $SortKeys -RawOutput $false
        })
        if ($Compact) {
            return '[' + ($items -join ',') + ']'
        }
        if ($items.Count -eq 0) { return '[]' }
        $inner = ($items | ForEach-Object { "  $_" }) -join ",`n"
        return "[`n$inner`n]"
    }
    if ($Value -is [System.Collections.IDictionary]) {
        $keys = @($Value.Keys)
        if ($SortKeys) { $keys = @($keys | Sort-Object) }
        $pairs = @(foreach ($k in $keys) {
            $kJson = ConvertTo-JqJsonStringLiteral ([string]$k)
            $vJson = ConvertTo-JqJson -Value $Value[$k] -Compact $Compact -SortKeys $SortKeys -RawOutput $false
            if ($Compact) { "${kJson}:${vJson}" } else { "  ${kJson}: ${vJson}" }
        })
        if ($Compact) {
            return '{' + ($pairs -join ',') + '}'
        }
        if ($pairs.Count -eq 0) { return '{}' }
        return "{`n" + ($pairs -join ",`n") + "`n}"
    }
    if ($Value -is [PSCustomObject]) {
        $dict = [ordered]@{}
        foreach ($prop in $Value.PSObject.Properties) {
            if ($prop.Name -eq 'PSTypeName') { continue }
            $dict[$prop.Name] = $prop.Value
        }
        return ConvertTo-JqJson -Value $dict -Compact $Compact -SortKeys $SortKeys -RawOutput $false
    }
    return ConvertTo-JqJsonStringLiteral ([string]$Value)
}

function Test-JqTruthy {
    # jq/yq truthiness: ONLY null and boolean false are falsy. Every other value —
    # including 0, "", the string "false", [], {} — is TRUTHY. The old `$val -ne $false`
    # test was wrong because PowerShell coerces the RHS to the LHS's type: `0 -ne $false`
    # compares 0 -ne 0 (False → 0 read as falsy), and `"false" -ne $false` compares
    # "false" -ne "False" case-insensitively (equal → read as falsy). So `.count // 99`
    # on count:0 returned 99, and select(.n) dropped every n:0. Test the type explicitly.
    param([object]$Value)
    if ($null -eq $Value) { return $false }
    if ($Value -is [bool]) { return [bool]$Value }
    return $true
}

function Invoke-JqFilter {
    param([object]$Data, [string]$Filter, [hashtable]$Variables)

    if ($null -eq $Variables) { $Variables = @{} }

    $filter = $Filter.Trim()
    if ($filter -eq '') { return @(, $Data) }

    # Handle pipe: split on top-level | (not inside parens/brackets/strings)
    [string[]]$pipeSegments = @(Split-JqPipe -Filter $filter)
    if ($pipeSegments.Count -gt 1) {
        $current = @(, $Data)
        $scope = $Variables
        foreach ($seg in $pipeSegments) {
            # Handle: expr as $var | next_expr
            if ($seg -match '^(.+?)\s+as\s+(\$\w+)\s*$') {
                $bindingExpr = $Matches[1].Trim()
                $varName = $Matches[2]
                $bound = [System.Collections.Generic.List[object]]::new()
                foreach ($item in $current) {
                    $bound.AddRange(@(Invoke-JqFilter -Data $item -Filter $bindingExpr -Variables $scope))
                }
                $newScope = @{} + $scope
                $newScope[$varName] = $bound.ToArray()
                $current = $current
                $scope = $newScope
                continue
            }
            $next = [System.Collections.Generic.List[object]]::new()
            foreach ($item in $current) {
                $next.AddRange(@(Invoke-JqFilter -Data $item -Filter $seg -Variables $scope))
            }
            $current = $next.ToArray()
        }
        return $current
    }

    # Handle comma (multiple outputs) at top level
    [string[]]$commaSegments = @(Split-JqComma -Filter $filter)
    if ($commaSegments.Count -gt 1) {
        $results = [System.Collections.Generic.List[object]]::new()
        foreach ($seg in $commaSegments) {
            $results.AddRange(@(Invoke-JqFilter -Data $Data -Filter $seg.Trim() -Variables $Variables))
        }
        return $results.ToArray()
    }

    # Handle alternative operator: expr // fallback
    $altIdx = Find-JqTopLevelStr -S $filter -Sub '//'
    if ($altIdx -ge 0) {
        $leftExpr = $filter.Substring(0, $altIdx).Trim()
        $rightExpr = $filter.Substring($altIdx + 2).Trim()
        $leftResults = @(Invoke-JqFilter -Data $Data -Filter $leftExpr -Variables $Variables)
        foreach ($val in $leftResults) {
            if (Test-JqTruthy $val) { return @(, $val) }
        }
        return @(Invoke-JqFilter -Data $Data -Filter $rightExpr -Variables $Variables)
    }

    # Handle if-then-elif-else-end
    if ($filter.StartsWith('if ')) {
        return @(Invoke-JqIf -Data $Data -Filter $filter -Variables $Variables)
    }

    # Recursive descent: ..
    if ($filter -eq '..') {
        return @(Invoke-JqRecurse -Data $Data)
    }

    # Variable reference: $varname
    if ($filter.StartsWith('$') -and $filter -match '^\$\w+$') {
        if ($Variables.ContainsKey($filter)) {
            $val = $Variables[$filter]
            if ($val -is [array] -or $val -is [System.Collections.IList]) {
                return @($val)
            }
            return @(, $val)
        }
        return @(, $null)
    }

    # Identity
    if ($filter -eq '.') { return @(, $Data) }

    # Array construction: [expr]
    if ($filter.StartsWith('[') -and (Get-JqMatchingBracket -S $filter -Open '[' -Close ']' -Start 0) -eq ($filter.Length - 1)) {
        $inner = $filter.Substring(1, $filter.Length - 2)
        $items = @(Invoke-JqFilter -Data $Data -Filter $inner -Variables $Variables)
        return @(, $items)
    }

    # Object construction: {key: expr, ...}
    if ($filter.StartsWith('{') -and (Get-JqMatchingBracket -S $filter -Open '{' -Close '}' -Start 0) -eq ($filter.Length - 1)) {
        $inner = $filter.Substring(1, $filter.Length - 2).Trim()
        $result = [ordered]@{}
        [string[]]$pairs = @(Split-JqComma -Filter $inner)
        foreach ($pair in $pairs) {
            $pair = $pair.Trim()
            $colonIdx = Find-JqTopLevelChar -S $pair -Ch ':'
            if ($colonIdx -ge 0) {
                $keyPart = $pair.Substring(0, $colonIdx).Trim()
                $valExpr = $pair.Substring($colonIdx + 1).Trim()
                # Strip quotes from key if present
                if ($keyPart.StartsWith('"') -and $keyPart.EndsWith('"')) {
                    $keyPart = $keyPart.Substring(1, $keyPart.Length - 2)
                }
                $vals = @(Invoke-JqFilter -Data $Data -Filter $valExpr -Variables $Variables)
                $result[$keyPart] = if ($vals.Count -eq 1) { $vals[0] } else { $vals }
            } else {
                # Shorthand: just a name means {name: .name}
                $keyPart = $pair.TrimStart('.')
                $vals = @(Invoke-JqFilter -Data $Data -Filter ".$keyPart" -Variables $Variables)
                $result[$keyPart] = if ($vals.Count -eq 1) { $vals[0] } else { $vals }
            }
        }
        return @(, $result)
    }

    # String literal with interpolation: "...\(expr)..."
    if ($filter.StartsWith('"') -and $filter.EndsWith('"')) {
        $strContent = $filter.Substring(1, $filter.Length - 2)
        $result = Resolve-JqStringInterpolation -S $strContent -Data $Data -Variables $Variables
        return @(, $result)
    }

    # Built-in functions
    if ($filter -eq 'keys') {
        if ($Data -is [System.Collections.IDictionary]) {
            return @(, @($Data.Keys | Sort-Object))
        }
        if ($Data -is [PSCustomObject]) {
            $names = @($Data.PSObject.Properties | Where-Object { $_.Name -ne 'PSTypeName' } | ForEach-Object { $_.Name } | Sort-Object)
            return @(, $names)
        }
        if ($Data -is [array] -or $Data -is [System.Collections.IList]) {
            return @(, @(0..($Data.Count - 1)))
        }
        return @(, @())
    }
    if ($filter -eq 'values') {
        if ($Data -is [System.Collections.IDictionary]) {
            return @(, @($Data.Values))
        }
        if ($Data -is [PSCustomObject]) {
            $vals = @($Data.PSObject.Properties | Where-Object { $_.Name -ne 'PSTypeName' } | ForEach-Object { $_.Value })
            return @(, $vals)
        }
        if ($Data -is [array] -or $Data -is [System.Collections.IList]) {
            return @(, @($Data))
        }
        return @(, @())
    }
    if ($filter -eq 'length') {
        if ($null -eq $Data) { return @(, 0) }
        if ($Data -is [string]) { return @(, $Data.Length) }
        if ($Data -is [array] -or $Data -is [System.Collections.IList]) { return @(, $Data.Count) }
        if ($Data -is [System.Collections.IDictionary]) { return @(, $Data.Count) }
        if ($Data -is [PSCustomObject]) {
            $count = @($Data.PSObject.Properties | Where-Object { $_.Name -ne 'PSTypeName' }).Count
            return @(, $count)
        }
        return @(, 0)
    }
    if ($filter -eq 'type') {
        if ($null -eq $Data) { return @(, 'null') }
        if ($Data -is [bool]) { return @(, 'boolean') }
        if ($Data -is [int] -or $Data -is [long] -or $Data -is [double] -or $Data -is [decimal]) { return @(, 'number') }
        if ($Data -is [string]) { return @(, 'string') }
        if ($Data -is [array] -or $Data -is [System.Collections.IList]) { return @(, 'array') }
        if ($Data -is [System.Collections.IDictionary] -or $Data -is [PSCustomObject]) { return @(, 'object') }
        return @(, 'unknown')
    }

    # not
    if ($filter -eq 'not') {
        # jq `not`: true iff the value is falsy (null or boolean false). The old
        # `-or ($Data -eq $false)` term wrongly made 0 falsy (0 -eq $false → True).
        $falsy = -not (Test-JqTruthy $Data)
        return @(, $falsy)
    }

    # map(expr)
    if ($filter -match '^map\((.+)\)$') {
        $innerExpr = $Matches[1]
        $items = @()
        if ($Data -is [array] -or $Data -is [System.Collections.IList]) {
            foreach ($elem in $Data) {
                $items += @(Invoke-JqFilter -Data $elem -Filter $innerExpr -Variables $Variables)
            }
        }
        return @(, $items)
    }

    # select(expr)
    if ($filter -match '^select\((.+)\)$') {
        $expr = $Matches[1]
        $result = Invoke-JqSelect -Data $Data -Expr $expr -Variables $Variables
        if ($result) { return @(, $Data) }
        return @()
    }

    # Field access chain: .foo, .foo.bar, .[0], .[], .[].foo etc.
    if ($filter.StartsWith('.')) {
        return @(Resolve-JqDotPath -Data $Data -Path $filter)
    }

    # Numeric literal
    if ($filter -match '^\-?\d+(\.\d+)?$') {
        return @(, [double]$filter)
    }

    # Boolean/null literals
    if ($filter -eq 'true') { return @(, $true) }
    if ($filter -eq 'false') { return @(, $false) }
    if ($filter -eq 'null') { return @(, $null) }

    Write-Error "jq: unknown filter: $filter" -ErrorAction Continue
    return @()
}

# Shared quote-aware, depth-tracking char scanner used by every Jq top-level
# scan (Split-JqPipe/Comma, Get-JqMatchingBracket, Find-JqTopLevelChar/Str,
# Find-JqKeyword/BranchKeyword). Advances exactly one scan "unit" starting at
# $Index: either a single character, or (inside a string) a backslash-escaped
# pair consumed atomically. Returns the new Depth/InStr state, the NextIndex
# the caller should resume from (the caller then does $i = NextIndex + 1),
# the primary Char at $Index, and IsTopLevel = "not inside a string and depth
# is 0 after applying this char's own bracket delta" -- the exact condition
# every duplicated scanner tested inline. OpenChars/CloseChars default to all
# three bracket kinds (used by 6 of the 7 callers); Get-JqMatchingBracket
# passes a single Open/Close pair so only that bracket kind affects depth.
function Get-JqScanStep {
    param(
        [string]$S,
        [int]$Index,
        [int]$Depth,
        [bool]$InStr,
        [string]$OpenChars = '([{',
        [string]$CloseChars = ')]}'
    )
    $c = $S[$Index]
    if ($InStr) {
        if ($c -eq '\' -and ($Index + 1) -lt $S.Length) {
            return @{ NextIndex = $Index + 1; Depth = $Depth; InStr = $InStr; IsTopLevel = $false; Char = $c }
        }
        if ($c -eq '"') { $InStr = $false }
        return @{ NextIndex = $Index; Depth = $Depth; InStr = $InStr; IsTopLevel = $false; Char = $c }
    }
    if ($c -eq '"') {
        return @{ NextIndex = $Index; Depth = $Depth; InStr = $true; IsTopLevel = $false; Char = $c }
    }
    if ($OpenChars.IndexOf($c) -ge 0) { $Depth++ }
    if ($CloseChars.IndexOf($c) -ge 0) { $Depth-- }
    return @{ NextIndex = $Index; Depth = $Depth; InStr = $false; IsTopLevel = ($Depth -eq 0); Char = $c }
}

function Split-JqOnTopLevelChar {
    param([string]$Filter, [char]$Delimiter)
    $segments = [System.Collections.Generic.List[string]]::new()
    $current = [System.Text.StringBuilder]::new()
    $depth = 0
    $inStr = $false
    $i = 0
    while ($i -lt $Filter.Length) {
        $step = Get-JqScanStep -S $Filter -Index $i -Depth $depth -InStr $inStr
        $depth = $step.Depth
        $inStr = $step.InStr
        if ($step.IsTopLevel -and $step.Char -eq $Delimiter) {
            $segments.Add($current.ToString().Trim())
            $current = [System.Text.StringBuilder]::new()
        } else {
            $current.Append($Filter.Substring($i, $step.NextIndex - $i + 1)) | Out-Null
        }
        $i = $step.NextIndex + 1
    }
    $last = $current.ToString().Trim()
    if ($last -ne '') { $segments.Add($last) }
    return @($segments)
}

function Split-JqPipe {
    param([string]$Filter)
    return Split-JqOnTopLevelChar -Filter $Filter -Delimiter '|'
}

function Split-JqComma {
    param([string]$Filter)
    return Split-JqOnTopLevelChar -Filter $Filter -Delimiter ','
}

function Get-JqMatchingBracket {
    param([string]$S, [char]$Open, [char]$Close, [int]$Start)
    $depth = 0
    $inStr = $false
    $i = $Start
    while ($i -lt $S.Length) {
        $step = Get-JqScanStep -S $S -Index $i -Depth $depth -InStr $inStr -OpenChars ([string]$Open) -CloseChars ([string]$Close)
        $depth = $step.Depth
        $inStr = $step.InStr
        if ($step.IsTopLevel -and $step.Char -eq $Close) { return $i }
        $i = $step.NextIndex + 1
    }
    return -1
}

function Find-JqTopLevelChar {
    param([string]$S, [char]$Ch)
    $depth = 0
    $inStr = $false
    $i = 0
    while ($i -lt $S.Length) {
        $step = Get-JqScanStep -S $S -Index $i -Depth $depth -InStr $inStr
        $depth = $step.Depth
        $inStr = $step.InStr
        if ($step.IsTopLevel -and $step.Char -eq $Ch) { return $i }
        $i = $step.NextIndex + 1
    }
    return -1
}

function Resolve-JqDotPath {
    param([object]$Data, [string]$Path)

    $pos = 1  # skip leading dot
    $current = @(, $Data)

    while ($pos -lt $Path.Length) {
        $ch = $Path[$pos]

        # Array iterate: .[]
        if ($ch -eq '[') {
            $closeIdx = Get-JqMatchingBracket -S $Path -Open '[' -Close ']' -Start $pos
            if ($closeIdx -lt 0) {
                Write-Error "jq: unmatched [ in path" -ErrorAction Continue
                return @()
            }
            $inner = $Path.Substring($pos + 1, $closeIdx - $pos - 1).Trim()
            $pos = $closeIdx + 1

            $next = [System.Collections.Generic.List[object]]::new()
            if ($inner -eq '') {
                # .[] iterate
                foreach ($item in $current) {
                    if ($item -is [array] -or $item -is [System.Collections.IList]) {
                        foreach ($elem in $item) { $next.Add($elem) }
                    } elseif ($item -is [System.Collections.IDictionary]) {
                        foreach ($val in $item.Values) { $next.Add($val) }
                    } elseif ($item -is [PSCustomObject]) {
                        foreach ($prop in $item.PSObject.Properties) {
                            if ($prop.Name -ne 'PSTypeName') { $next.Add($prop.Value) }
                        }
                    }
                }
            } elseif ($inner.Length -ge 2 -and $inner.StartsWith('"') -and $inner.EndsWith('"')) {
                # .["key"] object-key access (quoted key, not an array index --
                # [int]$inner used to crash on this before the key check existed)
                $key = $inner.Substring(1, $inner.Length - 2)
                foreach ($item in $current) {
                    $val = $null
                    if ($item -is [System.Collections.IDictionary]) {
                        if ($item.Contains($key)) { $val = $item[$key] }
                    } elseif ($item -is [PSCustomObject]) {
                        $prop = $item.PSObject.Properties[$key]
                        if ($null -ne $prop) { $val = $prop.Value }
                    }
                    $next.Add($val)
                }
            } else {
                # .[N] index
                $idx = [int]$inner
                foreach ($item in $current) {
                    if ($item -is [array] -or $item -is [System.Collections.IList]) {
                        # Resolve the negative index PER ITEM into a local — mutating
                        # the shared $idx baked the first item's Count into every later
                        # item, so .[-1] over [[1,2,3],[4,5]] mis-indexed the 2nd array.
                        $ei = $idx
                        if ($ei -lt 0) { $ei = $item.Count + $ei }
                        if ($ei -ge 0 -and $ei -lt $item.Count) {
                            $next.Add($item[$ei])
                        } else {
                            $next.Add($null)
                        }
                    }
                }
            }
            $current = $next.ToArray()
            continue
        }

        # Field access: .fieldname
        if ($ch -eq '.') {
            $pos++
            continue
        }

        # Read field name
        $nameStart = $pos
        while ($pos -lt $Path.Length -and $Path[$pos] -ne '.' -and $Path[$pos] -ne '[') {
            $pos++
        }
        $fieldName = $Path.Substring($nameStart, $pos - $nameStart)
        if ($fieldName -eq '') { continue }

        $next = [System.Collections.Generic.List[object]]::new()
        foreach ($item in $current) {
            $val = $null
            if ($item -is [System.Collections.IDictionary]) {
                if ($item.Contains($fieldName)) { $val = $item[$fieldName] }
            } elseif ($item -is [PSCustomObject]) {
                $prop = $item.PSObject.Properties[$fieldName]
                if ($null -ne $prop) { $val = $prop.Value }
            }
            $next.Add($val)
        }
        $current = $next.ToArray()
    }

    return $current
}

function Invoke-JqSelect {
    param([object]$Data, [string]$Expr, [hashtable]$Variables)

    if ($null -eq $Variables) { $Variables = @{} }

    # Parse comparison: . op value, .field op value
    $ops = @('>=', '<=', '!=', '==', '>', '<')
    foreach ($op in $ops) {
        $opIdx = Find-JqTopLevelStr -S $Expr -Sub $op
        if ($opIdx -ge 0) {
            $leftExpr = $Expr.Substring(0, $opIdx).Trim()
            $rightExpr = $Expr.Substring($opIdx + $op.Length).Trim()

            $leftVals = @(Invoke-JqFilter -Data $Data -Filter $leftExpr -Variables $Variables)
            $rightVals = @(Invoke-JqFilter -Data $Data -Filter $rightExpr -Variables $Variables)
            $left = if ($leftVals.Count -gt 0) { $leftVals[0] } else { $null }
            $right = if ($rightVals.Count -gt 0) { $rightVals[0] } else { $null }

            switch ($op) {
                '==' { return $left -eq $right }
                '!=' { return $left -ne $right }
                '>'  { return $left -gt $right }
                '<'  { return $left -lt $right }
                '>=' { return $left -ge $right }
                '<=' { return $left -le $right }
            }
        }
    }

    # Boolean check: just evaluate the expression and check truthiness
    $vals = @(Invoke-JqFilter -Data $Data -Filter $Expr -Variables $Variables)
    if ($vals.Count -eq 0) { return $false }
    $val = $vals[0]
    return (Test-JqTruthy $val)
}

function Invoke-JqIf {
    param([object]$Data, [string]$Filter, [hashtable]$Variables)

    # Parse: if COND then BODY [elif COND then BODY]* [else BODY] end
    $rest = $Filter
    $results = @()

    while ($rest.StartsWith('if ')) {
        # Find 'then' at depth 0
        $thenIdx = Find-JqKeyword -S $rest -Keyword 'then'
        if ($thenIdx -lt 0) {
            Write-Error "jq: expected 'then' in if expression" -ErrorAction Continue
            return @()
        }
        $condExpr = $rest.Substring(3, $thenIdx - 3).Trim()
        $rest = $rest.Substring($thenIdx + 4).Trim()

        # Find next keyword at depth 0: elif, else, end
        $nextKw = Find-JqBranchKeyword -S $rest
        $bodyExpr = $rest.Substring(0, $nextKw.Index).Trim()
        $rest = $rest.Substring($nextKw.Index).Trim()

        # Evaluate condition
        $condVals = @(Invoke-JqFilter -Data $Data -Filter $condExpr -Variables $Variables)
        $condTrue = ($condVals.Count -gt 0) -and (Test-JqTruthy $condVals[0])

        if ($condTrue) {
            return @(Invoke-JqFilter -Data $Data -Filter $bodyExpr -Variables $Variables)
        }

        # Skip to next branch
        if ($nextKw.Keyword -eq 'elif') {
            $rest = "if $($rest.Substring(4).Trim())"
            continue
        } elseif ($nextKw.Keyword -eq 'else') {
            # Find 'end' at depth 0 after 'else'
            $endIdx = Find-JqKeyword -S $rest -Keyword 'end'
            if ($endIdx -lt 0) {
                Write-Error "jq: expected 'end' in if expression" -ErrorAction Continue
                return @()
            }
            $elseBody = $rest.Substring(4, $endIdx - 4).Trim()
            return @(Invoke-JqFilter -Data $Data -Filter $elseBody -Variables $Variables)
        } elseif ($nextKw.Keyword -eq 'end') {
            # No branch matched, no else -- return nothing
            return @()
        }
    }

    return @()
}

# Word-boundary check shared by Find-JqKeyword / Find-JqBranchKeyword: is the
# $Keyword occurrence at $Index a standalone token, not part of a longer word?
function Test-JqKeywordBoundary {
    param([string]$S, [int]$Index, [string]$Keyword)
    if (($Index + $Keyword.Length) -gt $S.Length) { return $false }
    if ($S.Substring($Index, $Keyword.Length) -ne $Keyword) { return $false }
    $beforeOk = ($Index -eq 0) -or ($S[$Index - 1] -match '[\s\(\[\{,;]')
    $afterIdx = $Index + $Keyword.Length
    $afterOk = ($afterIdx -ge $S.Length) -or ($S[$afterIdx] -match '[\s\)\]\},;]')
    return ($beforeOk -and $afterOk)
}

function Find-JqKeyword {
    param([string]$S, [string]$Keyword)
    $depth = 0
    $inStr = $false
    $i = 0
    while ($i -lt $S.Length) {
        $step = Get-JqScanStep -S $S -Index $i -Depth $depth -InStr $inStr
        $depth = $step.Depth
        $inStr = $step.InStr
        if ($step.IsTopLevel -and (Test-JqKeywordBoundary -S $S -Index $i -Keyword $Keyword)) { return $i }
        $i = $step.NextIndex + 1
    }
    return -1
}

function Find-JqBranchKeyword {
    param([string]$S)
    # Each keyword gets its OWN Find-JqKeyword call, which starts depth/inStr
    # fresh at 0/false. Previously the three scans shared one $depth/$inStr
    # pair declared outside the keyword loop, so an unbalanced bracket or
    # unterminated quote inside one branch body corrupted the state seen by
    # the NEXT keyword's scan, misclassifying elif/else/end. Delegating to
    # Find-JqKeyword (which owns its own locals) fixes the leak by construction.
    $bestIdx = $S.Length
    $bestKw = 'end'
    foreach ($kw in @('elif', 'else', 'end')) {
        $idx = Find-JqKeyword -S $S -Keyword $kw
        if ($idx -ge 0 -and $idx -lt $bestIdx) {
            $bestIdx = $idx
            $bestKw = $kw
        }
    }
    return @{ Index = $bestIdx; Keyword = $bestKw }
}

function Invoke-JqRecurse {
    param([object]$Data)

    $results = [System.Collections.Generic.List[object]]::new()
    $results.Add($Data)
    if ($Data -is [array] -or $Data -is [System.Collections.IList]) {
        foreach ($elem in $Data) {
            $results.AddRange(@(Invoke-JqRecurse -Data $elem))
        }
    } elseif ($Data -is [System.Collections.IDictionary]) {
        foreach ($val in $Data.Values) {
            $results.AddRange(@(Invoke-JqRecurse -Data $val))
        }
    } elseif ($Data -is [PSCustomObject]) {
        foreach ($prop in $Data.PSObject.Properties) {
            if ($prop.Name -ne 'PSTypeName') {
                $results.AddRange(@(Invoke-JqRecurse -Data $prop.Value))
            }
        }
    }
    return $results.ToArray()
}

function Find-JqTopLevelStr {
    param([string]$S, [string]$Sub)
    $depth = 0
    $inStr = $false
    $i = 0
    while ($i -lt $S.Length) {
        $step = Get-JqScanStep -S $S -Index $i -Depth $depth -InStr $inStr
        $depth = $step.Depth
        $inStr = $step.InStr
        if ($step.IsTopLevel -and ($i + $Sub.Length) -le $S.Length -and $S.Substring($i, $Sub.Length) -eq $Sub) {
            return $i
        }
        $i = $step.NextIndex + 1
    }
    return -1
}

function Resolve-JqStringInterpolation {
    param([string]$S, [object]$Data, [hashtable]$Variables)

    if ($null -eq $Variables) { $Variables = @{} }
    $result = [System.Text.StringBuilder]::new()
    $i = 0
    while ($i -lt $S.Length) {
        if ($S[$i] -eq '\' -and ($i + 1) -lt $S.Length) {
            $nc = $S[$i + 1]
            if ($nc -eq '(') {
                # Find matching )
                $depth = 1
                $start = $i + 2
                $j = $start
                while ($j -lt $S.Length -and $depth -gt 0) {
                    if ($S[$j] -eq '(') { $depth++ }
                    if ($S[$j] -eq ')') { $depth-- }
                    if ($depth -gt 0) { $j++ }
                }
                $expr = $S.Substring($start, $j - $start)
                $vals = @(Invoke-JqFilter -Data $Data -Filter $expr -Variables $Variables)
                $val = if ($vals.Count -gt 0) { $vals[0] } else { '' }
                $result.Append("$val") | Out-Null
                $i = $j + 1
                continue
            } elseif ($nc -eq 'n') {
                $result.Append("`n") | Out-Null
                $i += 2; continue
            } elseif ($nc -eq 't') {
                $result.Append("`t") | Out-Null
                $i += 2; continue
            } elseif ($nc -eq '\') {
                $result.Append('\') | Out-Null
                $i += 2; continue
            } elseif ($nc -eq '"') {
                $result.Append('"') | Out-Null
                $i += 2; continue
            }
        }
        $result.Append($S[$i]) | Out-Null
        $i++
    }
    return $result.ToString()
}

# Invoke-BashJq migrated to binary cmdlet (PsBash.Cmdlets — REFACTOR-2 Phase F6).

# --- Date ---

# --- Date ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashDateCommand.cs (REFACTOR-2 follow-on).

# --- Seq ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashSeqCommand.cs (REFACTOR-2 follow-on).

# --- Expr ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashExprCommand.cs (REFACTOR-2 follow-on).

# --- du Command ---

# REFACTOR-2 Phase 4 follow-on: Invoke-BashDu migrated to a binary cmdlet
# (PsBash.Cmdlets/InvokeBashDuCommand.cs). The psm1 no longer defines it;
# the `Set-Alias du -> Invoke-BashDu` line below resolves to the cmdlet.

# --- tree Command ---
#
# Invoke-BashTree MIGRATED to a binary cmdlet (REFACTOR-2 follow-on).
# See src/PsBash.Cmdlets/InvokeBashTreeCommand.cs. The `Set-Alias tree`
# line below still resolves because PsBash.Cmdlets.dll registers the
# cmdlet before this module runs.

# --- env / printenv ---
#
# Invoke-BashEnv MIGRATED to a binary cmdlet (REFACTOR-2 follow-on).
# See src/PsBash.Cmdlets/InvokeBashEnvCommand.cs. The `Set-Alias env`
# and `Set-Alias printenv` lines below still resolve because
# PsBash.Cmdlets.dll registers the cmdlet before this module runs.

# --- basename ---
#
# Invoke-BashBasename MIGRATED to a binary cmdlet (REFACTOR-2 Phase 1).
# See src/PsBash.Cmdlets/InvokeBashBasenameCommand.cs. The psm1 function
# definition is intentionally removed: a script function would shadow the
# cmdlet of the same name (PowerShell function precedence > cmdlet). The
# `Set-Alias basename -> Invoke-BashBasename` line below still resolves
# because Import-Module of PsBash.Cmdlets.dll registers the cmdlet.

# --- dirname ---
#
# Invoke-BashDirname MIGRATED to a binary cmdlet (REFACTOR-2 Phase 1).
# See src/PsBash.Cmdlets/InvokeBashDirnameCommand.cs. Same shadowing rationale
# as basename above; the `Set-Alias dirname -> Invoke-BashDirname` line still
# resolves via the cmdlet registration.

# --- pwd ---
# REFACTOR-2 Phase 1b: Invoke-BashPwd migrated to a binary cmdlet
# (PsBash.Cmdlets/InvokeBashPwdCommand.cs). The psm1 no longer defines it;
# the `Set-Alias pwd -> Invoke-BashPwd` line below resolves to the cmdlet.



# --- hostname ---

# Invoke-BashHostname / Invoke-BashWhoami migrated to binary cmdlets
# (REFACTOR-2): see InvokeBashHostnameCommand.cs / InvokeBashWhoamiCommand.cs in
# PsBash.Cmdlets. The Set-Alias lines below resolve to those cmdlets.

# --- uname ---
# Migrated to binary cmdlet — see src/PsBash.Cmdlets/InvokeBashUnameCommand.cs (REFACTOR-2).

# --- fold ---
# Migrated to binary cmdlet — see src/PsBash.Cmdlets/InvokeBashFoldCommand.cs (REFACTOR-2).

# --- expand Command ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashExpandCommand.cs (REFACTOR-2 follow-on).

# Invoke-BashUnexpand migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashUnexpandCommand.cs

# Invoke-BashStrings migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashStringsCommand.cs

# Invoke-BashSplit migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashSplitCommand.cs

# --- tac Command ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashTacCommand.cs (REFACTOR-2 follow-on)

# Invoke-BashBase64 migrated to binary cmdlet (REFACTOR-2 follow-on):
# see InvokeBashBase64Command.cs in PsBash.Cmdlets.

# Invoke-BashChecksum / Md5sum / Sha1sum / Sha256sum migrated to binary
# cmdlets (REFACTOR-2): see InvokeBashChecksumCommands.cs in PsBash.Cmdlets.

# Invoke-BashFile migrated to binary cmdlet (REFACTOR-2 follow-on):
# see InvokeBashFileCommand.cs in PsBash.Cmdlets.

# --- rg (ripgrep-style search) ---

# Invoke-BashRg migrated to binary cmdlet PsBash.Cmdlets.InvokeBashRgCommand (REFACTOR-2 Phase 4 follow-on). Set-Alias 'rg' below resolves to that cmdlet.

# --- gzip / gunzip / zcat ---

# Invoke-BashGzip migrated to binary cmdlet PsBash.Cmdlets.InvokeBashGzipCommand
# (REFACTOR-2 follow-on). See src/PsBash.Cmdlets/InvokeBashGzipCommand.cs.
# The aliases gzip / gunzip / zcat name Invoke-BashGzip / Invoke-BashGunzip /
# Invoke-BashZcat: each identity is its own cmdlet, because an alias name read
# from InvocationName is lost under an indirect call (xargs gunzip, env zcat f).

# --- tar ---

# Invoke-BashTar migrated to binary cmdlet (REFACTOR-2): see InvokeBashTarCommand.cs in PsBash.Cmdlets.

# --- yq Command ---

function ConvertFrom-SimpleYaml {
    param([string]$Text)

    $lines = $Text -split "`n"
    $root = [ordered]@{}
    # Stack: list of {indent, container, lastKey}
    # container is always the dict that owns keys at this level
    $stack = [System.Collections.Generic.List[object]]::new()
    $stack.Add(@{ indent = -2; container = $root; lastKey = $null })

    foreach ($rawLine in $lines) {
        $line = $rawLine -replace "`r$", ''
        if ($line.Trim() -eq '' -or $line.Trim().StartsWith('#')) { continue }

        $stripped = $line.TrimStart()
        $indent = $line.Length - $stripped.Length

        # Pop deeper or same-level entries to find the correct parent
        while ($stack.Count -gt 1 -and $stack[$stack.Count - 1].indent -ge $indent) {
            $stack.RemoveAt($stack.Count - 1)
        }

        $top = $stack[$stack.Count - 1]

        # List item
        if ($stripped.StartsWith('- ')) {
            $itemText = $stripped.Substring(2).Trim()
            # The list lives under the parent's lastKey
            $parentKey = $top.lastKey
            $parentContainer = $top.container
            if ($null -ne $parentKey -and $parentContainer -is [System.Collections.IDictionary]) {
                if (-not ($parentContainer[$parentKey] -is [System.Collections.IList])) {
                    $parentContainer[$parentKey] = [System.Collections.Generic.List[object]]::new()
                }
                $parentContainer[$parentKey].Add((ConvertFrom-YamlValue $itemText))
            }
            continue
        }

        # Key: value pair
        $colonIdx = $stripped.IndexOf(':')
        if ($colonIdx -lt 0) { continue }
        $key = $stripped.Substring(0, $colonIdx).Trim()
        $valPart = ''
        if ($colonIdx + 1 -lt $stripped.Length) {
            $valPart = $stripped.Substring($colonIdx + 1).Trim()
        }

        $target = $top.container
        # If the top of stack points to a dict that was created for nesting,
        # and lastKey is set, resolve the child dict
        if ($null -ne $top.lastKey -and $target -is [System.Collections.IDictionary] -and $target.Contains($top.lastKey) -and $target[$top.lastKey] -is [System.Collections.IDictionary]) {
            $target = $target[$top.lastKey]
        }

        if ($valPart -eq '') {
            $child = [ordered]@{}
            $target[$key] = $child
            $stack.Add(@{ indent = $indent; container = $target; lastKey = $key })
        } else {
            $target[$key] = ConvertFrom-YamlValue $valPart
        }
    }

    $root
}

function ConvertFrom-YamlValue {
    param([string]$Raw)

    $s = $Raw.Trim()
    if ($s -eq 'null' -or $s -eq '~') { return $null }
    if ($s -eq 'true') { return $true }
    if ($s -eq 'false') { return $false }
    if ($s -match '^\-?\d+$') {
        $longVal = [long]0
        if ([long]::TryParse($s, [System.Globalization.NumberStyles]::Integer, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$longVal)) {
            return $longVal
        }
        # Too big for int64 (e.g. "99999999999999999999"): fall through to double
        # (precision loss, matching jq's arbitrary-size-number handling) rather
        # than throwing OverflowException out of the yq cmdlet.
        $doubleVal = [double]0
        if ([double]::TryParse($s, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$doubleVal)) {
            return $doubleVal
        }
        return $s
    }
    if ($s -match '^\-?\d+\.\d+$') {
        $doubleVal = [double]0
        if ([double]::TryParse($s, [System.Globalization.NumberStyles]::Float, [System.Globalization.CultureInfo]::InvariantCulture, [ref]$doubleVal)) {
            return $doubleVal
        }
        return $s
    }
    # Quoted strings
    if (($s.StartsWith('"') -and $s.EndsWith('"')) -or ($s.StartsWith("'") -and $s.EndsWith("'"))) {
        return $s.Substring(1, $s.Length - 2)
    }
    $s
}

function ConvertTo-SimpleYaml {
    param([object]$Data, [int]$Indent = 0)

    $prefix = ' ' * $Indent
    $sb = [System.Text.StringBuilder]::new()

    if ($null -eq $Data) {
        $sb.Append('null') | Out-Null
    } elseif ($Data -is [bool]) {
        $sb.Append($(if ($Data) { 'true' } else { 'false' })) | Out-Null
    } elseif ($Data -is [int] -or $Data -is [long] -or $Data -is [double] -or $Data -is [decimal]) {
        $sb.Append("$Data") | Out-Null
    } elseif ($Data -is [string]) {
        if ($Data -match '[:,{}\[\]#&*!|>''"%@`]' -or $Data -eq '') {
            $escaped = $Data -replace '"', '\"'
            $sb.Append("`"$escaped`"") | Out-Null
        } else {
            $sb.Append($Data) | Out-Null
        }
    } elseif ($Data -is [array] -or $Data -is [System.Collections.IList]) {
        $first = $true
        foreach ($item in $Data) {
            if (-not $first) { $sb.Append("`n") | Out-Null }
            $sb.Append("${prefix}- ") | Out-Null
            $valYaml = ConvertTo-SimpleYaml -Data $item -Indent ($Indent + 2)
            $sb.Append($valYaml) | Out-Null
            $first = $false
        }
    } elseif ($Data -is [System.Collections.IDictionary]) {
        $first = $true
        foreach ($key in $Data.Keys) {
            if (-not $first) { $sb.Append("`n") | Out-Null }
            $val = $Data[$key]
            if ($val -is [System.Collections.IDictionary] -or $val -is [array] -or $val -is [System.Collections.IList]) {
                $sb.Append("${prefix}${key}:") | Out-Null
                $sb.Append("`n") | Out-Null
                $sb.Append((ConvertTo-SimpleYaml -Data $val -Indent ($Indent + 2))) | Out-Null
            } else {
                $sb.Append("${prefix}${key}: ") | Out-Null
                $sb.Append((ConvertTo-SimpleYaml -Data $val -Indent 0)) | Out-Null
            }
            $first = $false
        }
    } else {
        $sb.Append("$Data") | Out-Null
    }

    $sb.ToString()
}

# Invoke-BashYq migrated to binary cmdlet (REFACTOR-2 follow-on):
# see src/PsBash.Cmdlets/InvokeBashYqCommand.cs. The psm1 helpers
# ConvertFrom-SimpleYaml / ConvertFrom-YamlValue / ConvertTo-SimpleYaml
# and the jq helpers Invoke-JqFilter / ConvertTo-JqJson remain here
# because the cmdlet delegates to them via parameter-bound InvokeScript
# (no .NET YAML lib in stdlib; the C# JqEngine operates on a
# System.Text.Json graph, not the OrderedDictionary graph that
# ConvertFrom-SimpleYaml produces). Set-Alias 'yq' at the bottom of
# this file resolves to the binary cmdlet.

# --- xan Command ---

# Invoke-BashXan migrated to binary cmdlet (REFACTOR-2): see InvokeBashXanCommand.cs in PsBash.Cmdlets.

# Invoke-Bashsleep migrated to binary cmdlet (REFACTOR-2): see InvokeBash*Command.cs in PsBash.Cmdlets.


# Invoke-BashTime migrated to binary cmdlet (REFACTOR-2): see InvokeBashTimeCommand.cs in PsBash.Cmdlets.

# Invoke-Bashwhich migrated to binary cmdlet (REFACTOR-2): see InvokeBash*Command.cs in PsBash.Cmdlets.


# --- alias / unalias (module mode: dynamic function creation) ---

# BashUserAliases: ownership stays in psm1 module scope but declared at the
# global scope so the migrated InvokeBashAliasCommand binary cmdlet — running
# in a separate binary-module session state — can read/mutate it via
# parameter-bound InvokeScript without scope qualifier collisions.
if (-not $global:BashUserAliases) {
    $global:BashUserAliases = [System.Collections.Generic.Dictionary[string,string]]::new(
        [System.StringComparer]::Ordinal
    )
}
$script:BashUserAliases = $global:BashUserAliases

# Invoke-BashAlias migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashAliasCommand.cs (REFACTOR-2 follow-on, alias/trap batch).
# The $script:BashUserAliases dictionary above stays in psm1 module scope — the cmdlet reads/mutates it via parameter-bound InvokeScript.

# --- trap ---

# BashTrapHandlers: same shape as BashUserAliases above — declared at global
# scope so the migrated InvokeBashTrapCommand binary cmdlet can read/mutate it
# via parameter-bound InvokeScript.
if (-not $global:BashTrapHandlers) {
    $global:BashTrapHandlers = [System.Collections.Generic.Dictionary[string,object]]::new(
        [System.StringComparer]::OrdinalIgnoreCase
    )
}
$script:BashTrapHandlers = $global:BashTrapHandlers

# Invoke-BashTrap migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashTrapCommand.cs (REFACTOR-2 follow-on, alias/trap batch).
# The $script:BashTrapHandlers dictionary above stays in psm1 module scope — the cmdlet reads/mutates it via parameter-bound InvokeScript;
# $global:__BashTrapERR / $global:__BashTrapEXIT are set in the same scripts so the eval pipeline observes them.

# --- read ---

# --- read ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashReadCommand.cs (REFACTOR-2 follow-on).

# --- mapfile / readarray ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashMapfileCommand.cs (REFACTOR-2 follow-on).

# --- readlink ---
# Migrated to PsBash.Cmdlets/InvokeBashReadlinkCommand.cs (REFACTOR-2).

# --- mktemp ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashMktempCommand.cs (REFACTOR-2 follow-on).

# --- type ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashTypeCommand.cs (REFACTOR-2 follow-on).

# --- shopt ---
# Migrated to binary cmdlet: src/PsBash.Cmdlets/InvokeBashShoptCommand.cs (REFACTOR-2 follow-on).

# Invoke-BashBash migrated to binary cmdlet PsBash.Cmdlets.InvokeBashBashCommand (REFACTOR-2 follow-on).
# The Set-Alias 'bash' -> 'Invoke-BashBash' line below resolves to the cmdlet.

# --- Background Process Support ---

# RC-2: background jobs run in-process, each in a job runspace that is already open
# (PsBash.Cmdlets.BashJobRunspaces: process-wide, opened ahead, reused) — no pwsh
# cold start per `&`. Each entry in $script:BashBgJobs is a job record: @{ Id; PowerShell; AsyncResult; Done }. $! ($global:BashBgLastPid)
# is a synthetic monotonically-increasing id keyed to the [powershell] instance,
# NOT a real OS pid (documented: bash uses an OS pid; in-process runspaces have
# no separate pid, so a synthetic id is used and is sufficient for `wait $!`).
$script:BashBgJobs = [System.Collections.Generic.List[object]]::new()
# Alias view of $script:BashBgJobs sharing the SAME underlying List instance.
# Tests reference $script:BashBgPids and expect items to expose HasExited and
# Kill(). The job records produced by Invoke-BashBackground carry both
# (PsBash.Cmdlets.BashBgJobTable.NewRecord; Start-BashBgProcessJob for a process
# job). Sharing one List means Add/Clear/index from
# either name affects both views — no double-bookkeeping.
$script:BashBgPids = $script:BashBgJobs
$global:BashBgLastPid = $null
# The host loads this psm1 by running its content as a script (SdkRunspace.cs:
# AddScript(psm1Content)), so $PSCommandPath / $PSScriptRoot are empty there; it
# hands over the exact extracted path as $PsBashModulePsm1Path instead. (Scanning
# {temp}/ps-bash for it broke when the runtime dir moved to $XDG_RUNTIME_DIR, and
# left pooled background runspaces without Invoke-Bash* commands.) Import-Module
# loads set $PSCommandPath.
$script:BashBgModulePath = $(Get-Variable -Name PsBashModulePsm1Path -ValueOnly -ErrorAction Ignore) ?? $PSCommandPath

function Complete-BashBgJob {
    <#
    .SYNOPSIS
        Drain a completed background job's output streams and dispose it.
        stdout -> Emit-BashLine; stderr -> Write-BashHostStderr (REFACTOR-4 IPC channel).
    #>
    param([Parameter(Mandatory)]$Job)
    if ($Job.Done) { return }
    $ps = $Job.PowerShell
    # The signal the job sent itself, recorded by its wrapper: status 128+N, and `wait` reports it (Write-BashBgSignalReport).
    # A nohup child (Detached): the signal a `kill` sent that ended it (PsBash.Cmdlets.DetachedJob.Signal).
    $selfSignal = if ($Job.Status -is [System.Collections.IDictionary] -or $Job.PSObject.Properties['Detached']) { $Job.Status.Signal } else { $null }
    if ($selfSignal) { $Job | Add-Member -NotePropertyName Signal -NotePropertyValue ([int]$selfSignal) -Force }
    try {
        $out = $ps.EndInvoke($Job.AsyncResult)
        $Job.ExitCode = [int]$Job.Status.Code
        # A live job's output already went to the shell's stdout/stderr as it was produced: nothing to replay.
        if ($Job.PSObject.Properties['Live'] -and $Job.Live) { return }
        foreach ($item in $out) {
            # A record the job produced already is a line (its terminator is its own flag): pass it
            # through. Re-emitting its BashText as raw text dropped the newline, so the next command's
            # output was glued onto the job's last line (`echo hi & wait; echo next` -> `hinext`).
            if ($Job.Raw) { Emit-BashLine -Text "$item"; continue }
            if ($null -ne $item -and $item.PSObject.Properties['BashText']) { $item; continue }
            $text = "$item"
            if ($null -ne $text) { Emit-BashLine -Text ($text + "`n") }
        }
        foreach ($err in $ps.Streams.Error) {
            $errText = "$err"
            if ($Job.Raw) { $errText = $errText.TrimEnd("`n") }
            Write-BashHostStderr $errText
        }
    } catch {
        # A job a signal ended reports the signal, never the .NET text of the stop that ended it.
        if ($selfSignal) { $Job.ExitCode = [int]$Job.Status.Code }
        else {
            Write-BashHostStderr ("$_")
            if ($null -eq $Job.ExitCode) { $Job.ExitCode = 1 }
        }
    } finally {
        $ps.Dispose()
        $Job.Done = $true
    }
}

# Upper bound on the job table: a long-lived runspace (the interactive shell) that backgrounds
# commands and never waits would otherwise keep every finished job's PowerShell instance and its
# buffered output forever. Past this many entries Invoke-BashBackground reaps finished jobs first.
$script:BashBgMaxJobs = 256

function Get-BashJobNumber {
    <#
    .SYNOPSIS
        The job number of $Job (the [N] of `jobs`, the N of `%N`): the number Start-BashBgJob gave it, one past the
        highest number in the table when it started (1 in an empty table), as bash numbers jobs. A record made some
        other way (a test adding to the table) has none and is numbered by its position in $Jobs.
    #>
    param($Job, [object[]]$Jobs)
    if ($Job.PSObject.Properties['JobNumber'] -and $null -ne $Job.JobNumber) { return [int]$Job.JobNumber }
    for ($k = 0; $k -lt $Jobs.Count; $k++) { if ([object]::ReferenceEquals($Jobs[$k], $Job)) { return $k + 1 } }
    return 0
}

function Find-BashBgJob {
    <#
    .SYNOPSIS
        The in-process background job a `kill` / `wait` operand names, or $null: a synthetic `$!` id, or a jobspec
        %N (the job number shown by `jobs`), %% / %+ / % (the current job: the newest), %- (the previous job).
    #>
    param([string]$Spec)
    $jobs = @($script:BashBgJobs)
    if ($Spec.StartsWith('%')) {
        $num = $Spec.Substring(1)
        if ($num -in @('', '%', '+')) {
            if ($jobs.Count -gt 0) { return $jobs[$jobs.Count - 1] }
        } elseif ($num -eq '-') {
            # bash: the previous job; with a single job it is that job.
            if ($jobs.Count -gt 1) { return $jobs[$jobs.Count - 2] }
            if ($jobs.Count -eq 1) { return $jobs[0] }
        } elseif ($num -match '^\d+$') {
            # The job's own number, kept while it is in the table (Get-BashJobNumber): `fg %1` reporting job 1 leaves
            # the next job %2, as in bash, where the position made it %1 ("kill: %2: no such job").
            $want = [int]$num
            foreach ($j in $jobs) { if ((Get-BashJobNumber $j $jobs) -eq $want) { return $j } }
        }
    } elseif ($Spec -match '^\d+$') {
        $wantId = [int]$Spec
        return $jobs | Where-Object { $_.Id -eq $wantId } | Select-Object -First 1
    }
    return $null
}

function Stop-BashBgJob {
    <#
    .SYNOPSIS
        `kill $!` / `kill %N` for a background job of the in-process table. $Spec is the synthetic id or a
        %N jobspec (%% / %+ / % = the newest). Returns $true when the job exists (kill -0 probes only).
        A terminating signal stops the job and records 128+signal so `wait` reports it (143 for TERM).
        The stop family (STOP 19, TSTP 20, TTIN 21, TTOU 22) freezes a job in a host process of its own and CONT (18)
        thaws it (`jobs` shows Stopped). A job in this shell's own process cannot be frozen: a stop signal returns
        'NotSupported' (kill reports it) and the job runs on. A stop never ends a job (docs/specs/background-jobs.md §11).
    #>
    param([string]$Spec, [int]$Signal = 15, [bool]$Probe = $false)
    $job = Find-BashBgJob $Spec
    if ($null -eq $job) { return $false }
    # SIGWINCH does not end a job; a finished job is a zombie that kill still finds.
    if ($Probe -or $Signal -eq 28 -or $job.Done -or $job.AsyncResult.IsCompleted) { return $true }
    # A nohup child (`nohup cmd &`, PsBash.Cmdlets.DetachedJob) is a process that may catch or ignore the signal (it
    # ignores HUP): it is sent the signal, and `wait` collects its real status, as bash's does.
    if ($job.PSObject.Properties['Detached']) { [void]$job.PowerShell.Send($Signal); return $true }
    if ($Signal -in 18, 19, 20, 21, 22) {
        # A job in its own host (PsBash.Host.Runtime.BashJobProcess) suspends and resumes its whole process tree.
        if ($null -ne $job.PowerShell -and $job.PowerShell.PSObject.Methods['Signal']) {
            if ($job.PowerShell.Signal($Signal) -or $Signal -eq 18) { return $true }
            return 'NotSupported'
        }
        # In-process: never stopped, so CONT has nothing to resume.
        if ($Signal -eq 18) { return $true }
        return 'NotSupported'
    }
    $job.ExitCode = 128 + $Signal
    # wait reports a job a signal ended (Write-BashBgSignalReport).
    $job | Add-Member -NotePropertyName Signal -NotePropertyValue $Signal -Force
    try { $job.PowerShell.Stop() } catch { }
    $job.Done = $true
    return $true
}

# strsignal(3) text bash prints when `wait` collects a job a signal ended (glibc's, which bash's messages use).
$script:BashSignalDescriptions = @{
    1 = 'Hangup'; 2 = 'Interrupt'; 3 = 'Quit'; 4 = 'Illegal instruction'; 5 = 'Trace/breakpoint trap'; 6 = 'Aborted'
    7 = 'Bus error'; 8 = 'Floating point exception'; 9 = 'Killed'; 10 = 'User defined signal 1'; 11 = 'Segmentation fault'
    12 = 'User defined signal 2'; 13 = 'Broken pipe'; 14 = 'Alarm clock'; 15 = 'Terminated'; 16 = 'Stack fault'
    17 = 'Child exited'; 18 = 'Continued'; 19 = 'Stopped (signal)'; 20 = 'Stopped'; 21 = 'Stopped (tty input)'
    22 = 'Stopped (tty output)'; 23 = 'Urgent I/O condition'; 24 = 'CPU time limit exceeded'; 25 = 'File size limit exceeded'
    26 = 'Virtual timer expired'; 27 = 'Profiling timer expired'; 28 = 'Window changed'; 29 = 'I/O possible'
    30 = 'Power failure'; 31 = 'Bad system call'
}

function Write-BashBgSignalReport {
    <#
    .SYNOPSIS
        bash reports a background job that a signal ended when it collects it (`kill -HUP $!; wait` prints
        "t.sh: line 4: PID Hangup                  sleep 5"), on stderr: the shell's source prefix (the line of the
        `wait`), the pid, the description padded to 22 columns, two spaces, the job's command as written. A
        non-interactive shell says nothing for SIGPIPE and SIGTERM, and its jobs ignore SIGINT and SIGQUIT. bash
        prints a compound command re-formatted (`( a )` as `(a)`) and a pipeline one row per process; here the
        command is the source text, one row.
    #>
    param([Parameter(Mandatory)]$Job)
    $sig = $Job.PSObject.Properties['Signal']?.Value
    if ($null -eq $sig -or $sig -in 2, 3, 13, 15) { return }
    $desc = $script:BashSignalDescriptions[[int]$sig]
    if (-not $desc) { $desc = "Unknown signal $sig" }
    $text = [string]$Job.PSObject.Properties['Text']?.Value
    $row = "$($Job.Id) " + $(if ($text) { $desc.PadRight(22) + '  ' + $text.Trim() } else { $desc })
    Write-BashHostStderr ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + $row)
}

function Remove-BashBgFinished {
    <#
    .SYNOPSIS
        Drain and drop every FINISHED background job (bash forgets a job once it has reported it Done).
        Running jobs are untouched. Output a finished job produced is emitted, not lost.
    #>
    foreach ($job in @($script:BashBgJobs)) {
        if ($job.AsyncResult.IsCompleted) {
            Complete-BashBgJob -Job $job
            [void]$script:BashBgJobs.Remove($job)
        }
    }
}

function Complete-BashBgJobsAtExit {
    <#
    .SYNOPSIS
        A non-interactive shell is ending (-c, a script): emit the output of its background jobs. bash's job writes
        to the shell's stdout itself, so `echo a &` as the last command still prints a; here a job's output is
        buffered until it is collected, and the runspace's teardown dropped it. Jobs still running get up to
        GraceMs to finish (the teardown then stops the rest, as before); finished ones are emitted in the order
        they finished.
    #>
    param([int]$GraceMs = 1000)
    # A nohup child still running is not waited for: it was started to outlive the shell (its output is in its file).
    $jobs = @($script:BashBgJobs | Where-Object { -not $_.Done -and -not ($_.PSObject.Properties['Detached'] -and -not $_.AsyncResult.IsCompleted) })
    if ($jobs.Count -eq 0) { return }
    $deadline = [Environment]::TickCount64 + $GraceMs
    foreach ($job in $jobs) {
        $left = $deadline - [Environment]::TickCount64
        if ($left -le 0) { break }
        if (-not $job.AsyncResult.IsCompleted) { [void]$job.AsyncResult.AsyncWaitHandle.WaitOne([int]$left) }
    }
    $finished = @($jobs | Where-Object { $_.AsyncResult.IsCompleted } |
        Sort-Object -Stable { if ($_.Status -is [System.Collections.IDictionary] -and $_.Status.At) { $_.Status.At } else { 0 } })
    foreach ($job in $finished) {
        Complete-BashBgJob -Job $job
        [void]$script:BashBgJobs.Remove($job)
    }
}

function Remove-BashBgState {
    <#
    .SYNOPSIS
        Tear down ALL background-job state of this runspace: stop and dispose every job. The host calls it just
        before it discards a runspace, so a job of a finished command does not run on (a stopped job's runspace is
        closed; a finished one's went back to the process-wide BashJobRunspaces when it completed). Returns $true
        when this runspace had started a job.
    #>
    $had = $script:BashBgJobs.Count -gt 0 -or $null -ne $global:BashBgLastPid
    foreach ($job in @($script:BashBgJobs)) {
        # A nohup child (Detached) is forgotten, never stopped: it was started to outlive the shell.
        try { if (-not $job.AsyncResult.IsCompleted -and -not $job.PSObject.Properties['Detached']) { $job.PowerShell.Stop() } } catch { }
        try { $job.PowerShell.Dispose() } catch { }
        $job.Done = $true
    }
    $script:BashBgJobs.Clear()
    $global:BashBgLastPid = $null
    return $had
}

# Import-Module / Remove-Module (a plain pwsh session): leave no running job behind when the module goes away.
try {
    if ($null -ne $ExecutionContext.SessionState.Module) {
        $ExecutionContext.SessionState.Module.OnRemove = { Remove-BashBgState | Out-Null }
    }
} catch { }

$global:BashStartTime = [DateTime]::UtcNow
# The module's own version when imported as a module. The ps-bash host does not import it — it runs this
# file as a script, so there is no module object — and there the version is the runtime assembly's (stamped
# from <Version> at release). Without that fallback every host session reported the 0.8.0 placeholder.
# A 0.0 version is "absent" at every step, never a value: while a manifest import runs this body the module
# object's Version is still 0.0 (the manifest's ModuleVersion lands after the root module loads), and a bare
# psm1 import is 0.0 for good. [version]'0.0' is truthy, so accepting it made BASH_VERSION 0.0.0(1)-release.
$__bashVer = try { $ExecutionContext.SessionState.Module?.Version } catch { $null }
if (-not $__bashVer -or ($__bashVer.Major + $__bashVer.Minor) -eq 0) {
    $__bashVer = try {
        if ($PSScriptRoot) {
            [version](Import-PowerShellDataFile -LiteralPath (Join-Path $PSScriptRoot 'PsBash.psd1')).ModuleVersion
        }
    } catch { $null }
}
if (-not $__bashVer -or ($__bashVer.Major + $__bashVer.Minor) -eq 0) {
    $__bashVer = try {
        $__psbashAsmVer = [PsBash.Core.RawBytes].Assembly.GetName().Version
        [version]::new($__psbashAsmVer.Major, $__psbashAsmVer.Minor, [Math]::Max(0, $__psbashAsmVer.Build))
    } catch { $null }
}
if (-not $__bashVer -or ($__bashVer.Major + $__bashVer.Minor) -eq 0) { $__bashVer = [version]'0.8.0' }
# $BASH_VERSION / BASH_VERSINFO claim bash 5.2 compatibility, like a browser User-Agent claiming Mozilla/5.0: scripts gate on `>= 4` (mapfile, assoc arrays, ${x,,}) and ps-bash supports those. The real ps-bash module version (distinct from the emulated $BASH_VERSION). Binary cmdlets
# and runtime functions read this for `<cmd> --version`, so tooling can identify it is ps-bash.
$global:PsBashVersion = $__bashVer.ToString()
$global:BashVersion = '5.2.37(1)-release'
$global:BashVersionInfo = @(5, 2, 37, 1, 'release', 'x86_64-pc-ps-bash')
$global:BASH_VERSINFO = $global:BashVersionInfo
# bash default shell flags: h (hash commands), B (brace expansion enabled)
$global:BashFlags = 'hB'
$global:BashLastArg = ''

# `cmd &` is the binary cmdlet Invoke-BashBackground (PsBash.Cmdlets.InvokeBashBackgroundCommand): an in-process job is
# launched in C# start to end (BashBgJobTable.LaunchInProcess), with no script and no script->.NET call, each of which
# is an AMSI report under the process-wide lock (docs/specs/background-jobs.md section 12.5, cause 8). It finds this
# module's job table in $global:__psbashBgJobTable (registered below Start-BashBgJob) and calls back here only for a
# job in a host process of its own. Guard: BackgroundLaunchGuardTests (no Invoke-BashBackground function here).
function Start-BashBgProcessJob {
    <#
    .SYNOPSIS
        Start a background job in its own ps-bash-host process (private env/cwd, real pid): PSBASH_BG_MODE=process, or
        an -Isolated job unless PSBASH_BG_MODE=inproc (docs/specs/background-jobs.md section 11). Called by
        Invoke-BashBackground, only where the host exposes the launcher type.
    #>
    param([Parameter(Mandatory)][scriptblock]$Command, [hashtable]$Vars, $Mux, [string]$Text, $Stdin)
    $__bgMux = $Mux
    # The compound's stdin as a held pipe (BackgroundJobStdin.ForProcess) or $null; BashJobProcess::Start owns it.
    $__bgStdin = $Stdin
    if ($Vars -and $Vars.Count) {
        # Names and values are data: both are literals made by PsBuild.SingleQuote (the one quoting primitive), never
        # spliced as code (`-replace "'", "''"` missed U+2018-U+201B, which also end a PowerShell string).
        $__bgPrefix = ($Vars.GetEnumerator() | ForEach-Object { 'Set-Variable -Name ' + [PsBash.Core.Parser.PsBuild, PsBash.Transpiler]::SingleQuote([string]$_.Key) + ' -Value ' + [PsBash.Core.Parser.PsBuild, PsBash.Transpiler]::SingleQuote("$($_.Value)") }) -join '; '
        $Command = [scriptblock]::Create($__bgPrefix + "`n" + $Command.ToString())
    }
    $prelude = [PsBash.Cmdlets.BashStateSnapshot]::BuildPrelude($ExecutionContext.SessionState)
    $__bgBody = $Command.ToString()
    $__bgEnv = [PsBash.Cmdlets.BashStateSnapshot]::EnvironmentBlock()
    $job = [pscustomobject]@{
        Id = $null; PowerShell = $null; AsyncResult = $null; Done = $false
        Status = $null; ExitCode = $null; Raw = $true; Live = $null -ne $__bgMux; Text = $Text; JobNumber = $null
    }
    $job | Add-Member -MemberType ScriptProperty -Name 'HasExited' -Value {
        if ($this.Done) { return $true }
        return $this.AsyncResult.IsCompleted
    } -Force
    $job | Add-Member -MemberType ScriptMethod -Name 'Kill' -Value {
        try { $this.PowerShell.Stop() } catch { }
        $this.Done = $true
    } -Force
    Start-BashBgJob -BgJob $job -Process -StartJob { [PsBash.Host.Runtime.BashJobProcess]::Start($prelude, $__bgBody, $__bgEnv, $__bgMux, $__bgStdin) }
}

function Start-BashBgJob {
    <#
    .SYNOPSIS
        The one place the module starts a background job (`cmd &`): a job in a host process of its own
        (Start-BashBgProcessJob; an in-process job is started in C#, PsBash.Cmdlets.BashBgJobTable.LaunchInProcess, the same
        way, and a `nohup cmd &` child enters through BashBgJobTable.AddProcessJob). Registers the record ($BgJob) in the job table, then runs $StartJob (BashJobProcess::Start) as the LAST act,
        keeping its result with property sets only. Once the job runs, the launcher's way back to the next command must be work-free
        (docs/specs/background-jobs.md section 12.4): on Windows every script->.NET method call (the table's .Add) is
        reported to AMSI under PowerShell's process-wide lock, slow when Defender is loaded, while the job's way to its
        first write has no such call; under load the job then printed before the foreground's next command
        (`echo a & echo b` gave a first).
        Guard: BackgroundJobLaunchGuardTests (nothing but property and variable sets after the start).
    #>
    param([Parameter(Mandatory)]$BgJob, [Parameter(Mandatory)][scriptblock]$StartJob, [switch]$Process)
    # The table's one way in (PsBash.Cmdlets.BashBgJobTable.Enter): bash's job number, one past the highest in the
    # table (Get-BashJobNumber, Find-BashBgJob's %N), then the list. Guard: JobTableEntryGuardTests.
    $script:BashBgJobTable.Enter($BgJob)
    try { $__bgStarted = & $StartJob }
    catch {
        # A refused start (PSBASH_JOBS_MAX) is reported and the script goes on, as when the start was a plain
        # statement; `throw` here would end the whole script.
        [void]$script:BashBgJobs.Remove($BgJob)
        Write-Error -ErrorRecord $_
        return
    }
    # Property and variable sets only from here (no method call: see above).
    if ($Process) {
        $BgJob.Id = $__bgStarted.Pid
        $BgJob.PowerShell = $__bgStarted
        $BgJob.Status = $__bgStarted
        $BgJob.AsyncResult = $__bgStarted.AsyncResult
    } else {
        $BgJob.AsyncResult = $__bgStarted
    }
    $global:BashBgLastPid = $BgJob.Id
}

# The job table Invoke-BashBackground (a cmdlet) launches into: this module's list, path, process-job launcher and
# reaper, one per runspace. A re-import replaces it with the new module's.
$script:BashBgJobTable = [PsBash.Cmdlets.BashBgJobTable]::new($script:BashBgJobs, $script:BashBgModulePath, ${function:Start-BashBgProcessJob}, ${function:Remove-BashBgFinished})
$global:__psbashBgJobTable = $script:BashBgJobTable

# A Windows batch file (npm, npx, yarn) is started by ps-bash in every runspace that imports the module, not only in the
# ps-bash host: PowerShell's own launcher hands cmd.exe its arguments unescaped, so a bash function sourced with
# Invoke-BashSource that ran `npm run x "$arg"` would let `a&calc` run calc (CVE-2024-24576; program-files.md
# §Batch files). And in a folder that is gone, PowerShell would start any program in the process's folder instead, on every
# system. The hook chains any lookup action installed before it and leaves every other program to PowerShell.
[PsBash.Cmdlets.HostTerminalLookup]::Install($ExecutionContext.InvokeCommand, $ExecutionContext.SessionState)

function Invoke-BashWait {
    <#
    .SYNOPSIS
        Wait for background processes to finish (bash wait command).
    #>
    param()
    $Arguments = [string[]]$args
    if ($Arguments -contains '--help') { return Show-BashHelp 'wait' }
    # wait's options are -f, -n, -p VAR; any other is bash's usage error, status 2 (`wait --bogus` was status 1).
    $optErr = [PsBash.Cmdlets.BashRuntime]::BuiltinOptionError('wait', $Arguments, 'fnp', 'p', [PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0))
    if ($null -ne $optErr) { Write-BashHostStderr $optErr; $global:LASTEXITCODE = 2; return }

    $global:LASTEXITCODE = 0
    # wait -n [-f] [id ...]: return when the NEXT of the named jobs (default: every job) finishes, with its status;
    # 127 when there is no job to wait for.
    if ($Arguments -contains '-n') {
        $named = @($Arguments | Where-Object { $_ -notmatch '^-' })
        $pool = @($script:BashBgJobs)
        if ($named.Count -gt 0) {
            $pool = @($pool | Where-Object { $j = $_; $named | Where-Object { $_ -eq [string]$j.Id } })
        }
        # bash reports each operand that names no job; the status is still 127 when nothing is left to wait for.
        foreach ($n in $named) {
            if (-not (@($script:BashBgJobs) | Where-Object { [string]$_.Id -eq $n })) { Write-BashHostStderr ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + "wait: ${n}: no such job") }
        }
        if ($pool.Count -eq 0) { $global:LASTEXITCODE = 127; return }
        # The job that finished FIRST (bash reaps in completion order), not the first one launched.
        $done = $pool | Where-Object { $_.AsyncResult.IsCompleted } | Sort-Object { if ($_.Status -is [System.Collections.IDictionary] -and $_.Status.At) { $_.Status.At } else { 0 } } | Select-Object -First 1
        if (-not $done) {
            $handles = [System.Threading.WaitHandle[]]@($pool | ForEach-Object { $_.AsyncResult.AsyncWaitHandle })
            $done = $pool[[System.Threading.WaitHandle]::WaitAny($handles)]
        }
        Complete-BashBgJob -Job $done
        Write-BashBgSignalReport -Job $done
        $code = if ($null -eq $done.ExitCode) { 0 } else { [int]$done.ExitCode }
        [void]$script:BashBgJobs.Remove($done)
        $global:LASTEXITCODE = $code
        return
    }
    if ($Arguments.Count -gt 0) {
        # wait $! / wait <id>: wait for a synthetic background-job id; wait %N: the
        # bash job number (positional, 1-based) shown by `jobs` — NOT the id.
        # The status is that of the LAST operand; an unknown job is 127.
        foreach ($pidArg in $Arguments) {
            if ($pidArg -in '-f', '--') { continue }
            if ($pidArg -notlike '%*' -and $pidArg -notmatch '^\d+$') {
                # bash: an operand that is neither a pid nor a jobspec is reported; status 1 unless a later operand sets it.
                Write-BashHostStderr ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + "wait: ``${pidArg}': not a pid or valid job spec")
                $global:LASTEXITCODE = 1
                continue
            }
            $job = Find-BashBgJob $pidArg
            if ($job) {
                [void]$job.AsyncResult.AsyncWaitHandle.WaitOne()
                Complete-BashBgJob -Job $job
                Write-BashBgSignalReport -Job $job
                $code = if ($null -eq $job.ExitCode) { 0 } else { [int]$job.ExitCode }
                [void]$script:BashBgJobs.Remove($job)
                $global:LASTEXITCODE = $code
            } elseif ($pidArg -like '%*') {
                Write-BashHostStderr ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + "wait: ${pidArg}: no such job")
                $global:LASTEXITCODE = 127
            } else {
                Write-BashHostStderr ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + "wait: pid $pidArg is not a child of this shell")
                $global:LASTEXITCODE = 127
            }
        }
    } else {
        # wait (no arg): wait for all pending background jobs; status is 0 like bash.
        foreach ($job in @($script:BashBgJobs)) {
            [void]$job.AsyncResult.AsyncWaitHandle.WaitOne()
            Complete-BashBgJob -Job $job
            Write-BashBgSignalReport -Job $job
        }
        $script:BashBgJobs.Clear()
        $global:LASTEXITCODE = 0
    }
}

function Invoke-BashJobs {
    <#
    .SYNOPSIS
        List background processes (bash jobs command).
    #>
    param()
    $Arguments = [string[]]$args
    if ($Arguments -contains '--help') { return Show-BashHelp 'jobs' }

    # jobs' options are -l -n -p -r -s -x; any other is bash's usage error, status 2 (`jobs -Q` listed the jobs, status 0).
    $optErr = [PsBash.Cmdlets.BashRuntime]::BuiltinOptionError('jobs', $Arguments, 'lnprsx', '', [PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0))
    if ($null -ne $optErr) { Write-BashHostStderr $optErr; $global:LASTEXITCODE = 2; return }
    $global:LASTEXITCODE = 0

    if ($script:BashBgJobs.Count -eq 0) {
        return
    }

    # -p: only each job's process id (its $! value), one line per job.
    $pidsOnly = @($Arguments | Where-Object { $_ -match '^-[lnprs]*p[lnprs]*$' }).Count -gt 0
    $all = @($script:BashBgJobs)
    foreach ($job in $all) {
        if ($pidsOnly) { New-BashObject -BashText "$($job.Id)`n"; continue }
        $status = if ($job.AsyncResult.IsCompleted) { 'Done' } elseif (Test-BashBgJobStopped $job) { 'Stopped' } else { 'Running' }
        # [N] is the job's number (%N), which stays its own while earlier jobs leave the table.
        New-BashObject -BashText "[$(Get-BashJobNumber $job $all)]`t$status`t$($job.Id)`tbash-bg`n"
    }

    # bash reports a finished job once and then forgets it. Without this a Done job (its PowerShell
    # instance and buffered output) stayed in the table until a `wait` — forever, if none came.
    Remove-BashBgFinished
}

function Invoke-BashFg {
    <#
    .SYNOPSIS
        Bring a background job to the foreground (bash fg command).
    #>
    param()
    $Arguments = [string[]]$args
    if ($Arguments -contains '--help') { return Show-BashHelp 'fg' }

    # The job comes from the one jobspec resolver kill and wait use (Find-BashBgJob): `fg N` and `fg %N` are job
    # number N (the [N] of `jobs`, not the $! id), `fg` alone the current job (%+, the newest). A job a signal ended
    # stays in the table until it is reported, so `kill %%; fg` still finds it: bash prints its command and returns
    # 128+signal. fg used to pick "the newest job still running" itself, which skipped that job ("no current job").
    $spec = if ($Arguments.Count -gt 0) { $Arguments[0] } else { '%+' }
    if ($spec -match '^\d+$') { $spec = "%$spec" }
    $target = if ($spec.StartsWith('%')) { Find-BashBgJob $spec } else { $null }
    if ($null -eq $target) {
        if ($Arguments.Count -gt 0) { Write-BashError -Message "fg: $($Arguments[0]): no such job" }
        else { Write-BashError -Message 'fg: no current job' }
        return
    }

    # bash prints the job's command as written on stdout, then waits for the job; the job's status is fg's.
    $name = if ($target.PSObject.Properties['Text'] -and $target.Text) { $target.Text } else { 'bash-bg' }
    Emit-BashLine -Text ($name + "`n")
    # A stopped job runs again in the foreground (bash sends it SIGCONT).
    if (Test-BashBgJobStopped $target) { [void]$target.PowerShell.Resume() }
    if (-not $target.AsyncResult.IsCompleted) { [void]$target.AsyncResult.AsyncWaitHandle.WaitOne() }
    Complete-BashBgJob -Job $target
    Write-BashBgSignalReport -Job $target
    [void]$script:BashBgJobs.Remove($target)
    $global:LASTEXITCODE = if ($null -eq $target.ExitCode) { 0 } else { [int]$target.ExitCode }
}

function Get-BashJobCount {
    <#
    .SYNOPSIS
        The number of jobs in the shell's job table, the one `jobs` lists (prompt `\j`, PsBash.Cmdlets.BashPromptText).
        A job stays counted until it is reported (`jobs`, `wait`, `fg`), as in bash, a signalled one included.
    #>
    $script:BashBgJobs.Count
}

function Invoke-BashBg {
    <#
    .SYNOPSIS
        Resume a stopped job in the background (bash bg command).
    #>
    param()
    $Arguments = [string[]]$args
    if ($Arguments -contains '--help') { return Show-BashHelp 'bg' }

    # Every job already runs asynchronously; bg resumes a job `kill -STOP` froze (bash sends it SIGCONT and prints
    # `[N]+ command &`). The job comes from the jobspec resolver kill/wait/fg use; no operand is the current job.
    $specs = if ($Arguments.Count -gt 0) { $Arguments } else { @('%+') }
    $global:LASTEXITCODE = 0
    $all = @($script:BashBgJobs)
    $failed = $false
    foreach ($spec in $specs) {
        $s = if ($spec -match '^\d+$') { "%$spec" } else { $spec }
        $target = if ($s.StartsWith('%')) { Find-BashBgJob $s } else { $null }
        if ($null -eq $target) {
            $shown = if ($Arguments.Count -gt 0) { $spec } else { 'current' }
            Write-BashError -Message "bg: ${shown}: no such job"
            $failed = $true
            continue
        }
        $num = Get-BashJobNumber $target $all
        if (-not (Test-BashBgJobStopped $target)) {
            Write-BashHostStderr ("bg: job $num already in background")
            continue
        }
        [void]$target.PowerShell.Resume()
        $name = if ($target.PSObject.Properties['Text'] -and $target.Text) { $target.Text.Trim() } else { 'bash-bg' }
        Emit-BashLine -Text ("[$num]+ $name &`n")
    }
    $global:LASTEXITCODE = if ($failed) { 1 } else { 0 }
}

function Test-BashBgJobStopped {
    <#
    .SYNOPSIS
        True when $Job is a job in a host process of its own that `kill -STOP` (or TSTP/TTIN/TTOU) froze and nothing
        has resumed yet. An in-process job is never stopped (Stop-BashBgJob).
    #>
    param($Job)
    $ps = $Job.PowerShell
    if ($null -eq $ps -or -not $ps.PSObject.Properties['Stopped']) { return $false }
    return [bool]$ps.Stopped
}

# --- shift ---

# Invoke-BashShift migrated to InvokeBashShiftCommand.cs (REFACTOR-2 follow-on, vars batch).

# --- realpath ---

# Invoke-BashRealpath migrated to binary cmdlet (REFACTOR-2):
# see InvokeBashRealpathCommand.cs in PsBash.Cmdlets.

# --- command ---

# Invoke-BashCommand: migrated to binary cmdlet
# (InvokeBashCommandCommand in PsBash.Cmdlets.dll) in REFACTOR-2 follow-on.
# The 'command' Set-Alias below resolves to the cmdlet.

# --- Help Support ---

$script:BashHelpSpecs = @{
    'echo'     = 'Display a line of text.'
    'printf'   = 'Format and print data.'
    'ls'       = 'List directory contents.'
    'cat'      = 'Concatenate files and print on the standard output.'
    'grep'     = 'Print lines that match patterns.'
    'rg'       = 'Recursively search the current directory for a regex pattern.'
    'sort'     = 'Sort lines of text files.'
    'head'     = 'Output the first part of files.'
    'tail'     = 'Output the last part of files.'
    'wc'       = 'Print newline, word, and byte counts for each file.'
    'find'     = 'Search for files in a directory hierarchy.'
    'stat'     = 'Display file or file system status.'
    'cp'       = 'Copy files and directories.'
    'mv'       = 'Move (rename) files.'
    'rm'       = 'Remove files or directories.'
    'mkdir'    = 'Make directories.'
    'chmod'    = 'Change file mode bits.'
    'rmdir'    = 'Remove empty directories.'
    'touch'    = 'Change file timestamps.'
    'ln'       = 'Make links between files.'
    'ps'       = 'Report a snapshot of the current processes.'
    'sed'      = 'Stream editor for filtering and transforming text.'
    'awk'      = 'Pattern scanning and processing language.'
    'cut'      = 'Remove sections from each line of files.'
    'tr'       = 'Translate or delete characters.'
    'uniq'     = 'Report or omit repeated lines.'
    'rev'      = 'Reverse lines characterwise.'
    'nl'       = 'Number lines of files.'
    'diff'     = 'Compare files line by line.'
    'comm'     = 'Compare two sorted files line by line.'
    'column'   = 'Columnate lists.'
    'join'     = 'Join lines of two files on a common field.'
    'paste'    = 'Merge lines of files.'
    'tee'      = 'Read from standard input and write to standard output and files.'
    'xargs'    = 'Build and execute command lines from standard input.'
    'jq'       = 'Command-line JSON processor.'
    'date'     = 'Print or set the system date and time.'
    'seq'      = 'Print a sequence of numbers.'
    'expr'     = 'Evaluate expressions.'
    'du'       = 'Estimate file space usage.'
    'tree'     = 'List contents of directories in a tree-like format.'
    'env'      = 'Print the environment or run a program in a modified environment.'
    'basename' = 'Strip directory and suffix from filenames.'
    'dirname'  = 'Strip last component from file name.'
    'pwd'      = 'Print name of current/working directory.'
    'hostname' = 'Show the system host name.'
    'nohup'    = 'Run a command detached so it outlives the shell; output goes to nohup.out.'
    'whoami'   = 'Print effective userid.'
    'uname'    = 'Print system information.'
    'fold'     = 'Wrap each input line to fit in specified width.'
    'expand'   = 'Convert tabs to spaces.'
    'unexpand' = 'Convert spaces to tabs.'
    'strings'  = 'Print the sequences of printable characters in files.'
    'split'    = 'Split a file into pieces.'
    'tac'      = 'Concatenate and print files in reverse.'
    'base64'   = 'Base64 encode/decode data and print to standard output.'
    'md5sum'   = 'Compute and check MD5 message digest.'
    'od'       = 'Dump files in octal and other formats.'
    'sha1sum'  = 'Compute and check SHA1 message digest.'
    'sha256sum' = 'Compute and check SHA256 message digest.'
    'file'     = 'Determine file type.'
    'gzip'     = 'Compress or expand files.'
    'tar'      = 'Store and extract files from an archive.'
    'yq'       = 'Command-line YAML/JSON processor.'
    'xan'      = 'CSV toolkit for column selection, search, and display.'
    'sleep'    = 'Delay for a specified amount of time.'
    'time'     = 'Run programs and summarize system resource usage.'
    'which'    = 'Locate a command.'
    'alias'    = 'Define or display aliases.'
    'trap'     = 'Trap signals and other events.'
    'eval'     = 'Evaluate arguments as a bash command.'
    'mapfile'  = 'Read lines from standard input into an array variable.'
    'readarray' = 'Read lines from standard input into an array variable.'
    'readlink' = 'Print resolved symbolic links or canonical file names.'
    'mktemp'   = 'Create a temporary file or directory.'
    'type'     = 'Display information about command type.'
    'bash'     = 'Invoke ps-bash transpiler for nested bash execution.'
    'sh'       = 'Run a script with ps-bash, as bash does for sh.'
    'wait'     = 'Wait for background processes to finish.'
    'jobs'     = 'List background processes and their status.'
    'fg'       = 'Bring a background job to the foreground.'
    'bg'       = 'Resume a stopped job in the background.'
    'shift'    = 'Shift positional parameters.'
    'realpath' = 'Print the resolved path.'
    'command'  = 'Execute a simple command or display information about commands.'
    'source'   = 'Execute commands from a file in the current shell.'
    'unset'    = 'Remove variable or function names.'
    'pushd'    = 'Save and change the current directory.'
    'popd'     = 'Remove entries from the directory stack.'
    'dirs'     = 'Display the directory stack.'
    'yes'      = 'Output a string repeatedly until killed.'
    'tput'     = 'Change terminal characteristics or query the terminfo database.'
    'install'  = 'Copy files and set attributes; handles in-use binaries on Windows.'
}

function Test-BashHelpFlag {
    [CmdletBinding()]
    param([string[]]$Arguments)
    return ($Arguments -contains '--help')
}

function Show-BashHelp {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$CommandName)

    $synopsis = $script:BashHelpSpecs[$CommandName]
    if (-not $synopsis) { $synopsis = '' }

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add("Usage: $CommandName [OPTION]... [ARG]...")
    $lines.Add($synopsis)
    $lines.Add('')

    $flagEntries = $script:BashFlagSpecs[$CommandName]
    if ($flagEntries -and $flagEntries.Count -gt 0) {
        # Single-flag commands flatten to a string array; wrap back into nested array
        if ($flagEntries[0] -is [string]) {
            $flagEntries = @(,$flagEntries)
        }
        $lines.Add('Options:')
        foreach ($entry in $flagEntries) {
            $flag = $entry[0]
            $desc = $entry[1]
            $pad = ' ' * [Math]::Max(1, 14 - $flag.Length)
            $lines.Add("  $flag$pad$desc")
        }
    }

    # ONE object carrying the whole help text in .BashText. This is the tested,
    # relied-upon contract (`(Show-BashHelp 'ls').BashText -match 'Usage: ls'`, and every
    # command's `--help` path). Consumers that need per-line records (grep/head/wc)
    # defensively split a multi-line BashText themselves (see runtime-functions spec), so
    # emitting per-line here is unnecessary and breaks the single-object callers.
    $text = ($lines -join "`n") + "`n"
    New-BashObject -BashText $text
}

# --- Tab Completion ---

# Bash flag specifications — single source of truth in BashFlagSpecs.json (the same file the
# host's FlagSpecs.cs embeds), loaded from the module directory and reshaped into the
# @(@('-flag','desc')) form Register-BashCompletions consumes. When the JSON is unavailable
# (e.g. the host loads this psm1 as a script string, where $PSScriptRoot is unset — that path
# uses the host's C# completion, not these PS completers) the table is left empty.
$script:BashFlagSpecs = @{}
if ($PSScriptRoot) {
    $bashFlagSpecsPath = Join-Path $PSScriptRoot 'BashFlagSpecs.json'
    if (Test-Path -LiteralPath $bashFlagSpecsPath) {
        try {
            $bashFlagSpecsRaw = Get-Content -Raw -LiteralPath $bashFlagSpecsPath | ConvertFrom-Json
            foreach ($bashFlagSpecProp in $bashFlagSpecsRaw.PSObject.Properties) {
                # cmd -> @(@('-flag','desc'), ...). PowerShell unwraps a single-flag command's
                # one-element array on retrieval; both consumers re-wrap it (see the
                # `$flagEntries[0] -is [string]` guards), so the loader stays simple.
                $script:BashFlagSpecs[$bashFlagSpecProp.Name] = @(
                    foreach ($bashFlagSpecEntry in $bashFlagSpecProp.Value) {
                        , @($bashFlagSpecEntry.flag, $bashFlagSpecEntry.desc)
                    }
                )
            }
        } catch {
            Write-Verbose "PsBash: failed to load BashFlagSpecs.json: $_"
        }
    }
}

$script:BashCompleters = @{}

function Register-BashCompletions {
    [CmdletBinding()]
    param()

    foreach ($commandName in $script:BashFlagSpecs.Keys) {
        $flagEntries = $script:BashFlagSpecs[$commandName]
        if (-not $flagEntries -or $flagEntries.Count -eq 0) { continue }
        # A single-flag command's @(@('-x','desc')) unwraps to @('-x','desc') on retrieval, so
        # re-wrap when the first element is a string (mirrors the guard in the help-text path).
        if ($flagEntries[0] -is [string]) { $flagEntries = @(, $flagEntries) }

        $completerBlock = {
            param($wordToComplete, $commandAst, $cursorPosition)

            $word = if ($wordToComplete) { $wordToComplete } else { '' }
            if (-not $word.StartsWith('-')) { return }

            foreach ($entry in $flagEntries) {
                $flag = $entry[0]
                $desc = $entry[1]
                if ($flag.StartsWith($word)) {
                    [System.Management.Automation.CompletionResult]::new(
                        $flag,
                        $flag,
                        [System.Management.Automation.CompletionResultType]::ParameterValue,
                        $desc
                    )
                }
            }
        }.GetNewClosure()

        $script:BashCompleters[$commandName] = $completerBlock
        Register-ArgumentCompleter -Native -CommandName $commandName -ScriptBlock $completerBlock
    }
}

# Tab-completion registration is meaningless on a non-interactive host (the
# transpiled IPC path never prompts the user for completions) but costs ~1.5 s
# of psm1-load time — one Register-ArgumentCompleter call per command in
# $script:BashFlagSpecs. The interactive REPL (PsBash.Shell / InteractiveShell)
# sets PSBASH_INTERACTIVE=1 before starting the host; `Import-Module PsBash` from a
# user pwsh prompt is ALSO interactive but sets no such variable — the previous
# PSBASH_INTERACTIVE-only gate meant plain-import users never got completers despite
# the documented intent. Register when EITHER signal holds: the env flag (REPL) OR a
# genuinely interactive ConsoleHost session (ad-hoc import). The headless
# per-invocation IPC host is neither UserInteractive nor a ConsoleHost, so it still
# skips the registration (host-startup #9 stays fast).
$__psbashRegisterCompleters = ($env:PSBASH_INTERACTIVE -eq '1') -or
    ([Environment]::UserInteractive -and $Host.Name -eq 'ConsoleHost')
if ($__psbashRegisterCompleters) {
    Register-BashCompletions
}

# --- Aliases ---

# Remove built-in PowerShell aliases that conflict with our bash commands
$script:conflictingAliases = @('echo','ls','cat','cp','mv','rm','mkdir','pwd','sort','diff','sleep','test','kill','time','pushd','popd','type','chdir')
# IMPORTANT: this loop runs at module (script) scope, which the host imports into
# the runspace — so a bare top-level loop variable LEAKS and shadows any
# transpiled bash variable of the same name (a leaked `$a` = 'type' once made
# `a=5; echo $((a))` return 0). Wrapping the loop in `& { … }` scopes the loop
# variable to the block so it can never escape. The FindabilityGuardTests guard
# forbids column-0 foreach/for to keep this invariant. Do NOT unwrap.
# Load-time probes use Test-Path, never a Get-* that fails: even a suppressed failure builds an ErrorRecord on every
# runspace the host makes and leaves $? false (RunspaceTemplateEquivalenceTests).
# An alias that already names a bash runtime command is ours, not a conflict: the host's session state carries the
# Set-Alias lines below as entries (RunspaceTemplate), so they exist before this loop runs.
& {
    foreach ($alias in $script:conflictingAliases) {
        $existing = if (Test-Path -LiteralPath "Alias:\$alias") { Get-Item -LiteralPath "Alias:\$alias" }
        if ($existing -and $existing.Definition -notlike 'Invoke-Bash*') {
            Remove-Item "Alias:\$alias" -Force -ErrorAction SilentlyContinue
        }
    }
}

Set-Alias -Name 'echo'   -Value 'Invoke-BashEcho'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'printf'  -Value 'Invoke-BashPrintf'  -Force -Scope Global -Option AllScope
Set-Alias -Name 'ls'      -Value 'Invoke-BashLs'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'cat'     -Value 'Invoke-BashCat'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'grep'    -Value 'Invoke-BashGrep'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'sort'    -Value 'Invoke-BashSort'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'head'    -Value 'Invoke-BashHead'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'tail'    -Value 'Invoke-BashTail'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'wc'      -Value 'Invoke-BashWc'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'find'    -Value 'Invoke-BashFind'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'stat'    -Value 'Invoke-BashStat'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'cp'      -Value 'Invoke-BashCp'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'mv'      -Value 'Invoke-BashMv'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'rm'      -Value 'Invoke-BashRm'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'mkdir'   -Value 'Invoke-BashMkdir'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'chmod'   -Value 'Invoke-BashChmod'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'rmdir'   -Value 'Invoke-BashRmdir'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'touch'   -Value 'Invoke-BashTouch'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'ln'      -Value 'Invoke-BashLn'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'ps'      -Value 'Invoke-BashPs'      -Force -Scope Global -Option AllScope
# Proxies for Invoke-BashGrep / Invoke-BashSed.
#
# WHY THEY EXIST: PowerShell's binder runs BEFORE the cmdlet body. A repeated value parameter is
# rejected outright ("parameter 'E' is specified more than once", so `grep -e A -e B` /
# `sed -e A -e B` die), and a bundle whose letters prefix-match a common parameter is captured by the
# binder instead of reaching the cmdlet (`-ve` binds -Verbose). The cmdlets parse their own argv with
# the shared ordered parser (Args/ArgParser), so the ONLY job left for a proxy is to keep the binder
# out of the way for DIRECT PowerShell calls: every argument is handed over as a literal string
# (`@literalArray` splatting never re-creates parameter tokens; only a splatted `$args` does), in its
# original order, so all of it lands in the cmdlet's Arguments. No flag is interpreted here, which is
# what used to corrupt a transpiled `grep -ftemplate.txt` (the old proxy split the bundle at the `e`
# of the file name) and `grep -- -e file` (it read the operand as an option). No [CmdletBinding()] on
# purpose: common parameters would prefix-match `-e`.
function ConvertTo-BashLiteralArgs {
    param([object[]]$ArgList, [string[]]$RepeatFlags = @())
    $out = [System.Collections.Generic.List[string]]::new()
    $prev = $null
    foreach ($a in $ArgList) {
        if ($null -eq $a) { $out.Add(''); $prev = $null; continue }
        # A PowerShell comma-list is an array argument: one literal string per element. After a
        # repeatable value flag (`-e a,b,c`, the idiomatic PowerShell spelling of several patterns /
        # expressions) every further element repeats the flag, so `-e a,b` == `-e a -e b`.
        if ($a -isnot [string] -and $a -is [System.Collections.IEnumerable]) {
            $first = $true
            foreach ($e in $a) {
                if (-not $first -and $null -ne $prev -and ($RepeatFlags -ccontains $prev)) { $out.Add($prev) }
                $out.Add([string]$e)
                $first = $false
            }
        } else {
            $out.Add([string]$a)
        }
        $prev = if ($a -is [string]) { $a } else { $null }
    }
    , $out.ToArray()
}

# The proxy STREAMS: begin/process/end drive a steppable pipeline around the real cmdlet, so each upstream
# record reaches the cmdlet as it arrives (collecting `$input` here would hold the whole stream and print
# nothing until EOF). A plain function with begin/process/end has no common parameters either.
function Invoke-BashGrep {
    begin {
        $literal = ConvertTo-BashLiteralArgs $args -RepeatFlags '-e', '--regexp'
        $cmd = Microsoft.PowerShell.Core\Get-Command `
            -Name Invoke-BashGrep -CommandType Cmdlet -ErrorAction Stop |
            Select-Object -First 1
        $steppable = { & $cmd -PsBashProxy @literal }.GetSteppablePipeline()
        $steppable.Begin($MyInvocation.ExpectingInput)
    }
    process { $steppable.Process($_) }
    end { $steppable.End() }
}

function Invoke-BashSed {
    begin {
        $literal = ConvertTo-BashLiteralArgs $args -RepeatFlags '-e', '--expression'
        $cmd = Microsoft.PowerShell.Core\Get-Command `
            -Name Invoke-BashSed -CommandType Cmdlet -ErrorAction Stop |
            Select-Object -First 1
        $steppable = { & $cmd -PsBashProxy @literal }.GetSteppablePipeline()
        $steppable.Begin($MyInvocation.ExpectingInput)
    }
    process { $steppable.Process($_) }
    end { $steppable.End() }
}
Set-Alias -Name 'sed'     -Value 'Invoke-BashSed'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'awk'     -Value 'Invoke-BashAwk'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'cut'     -Value 'Invoke-BashCut'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'tr'      -Value 'Invoke-BashTr'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'uniq'    -Value 'Invoke-BashUniq'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'rev'     -Value 'Invoke-BashRev'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'nl'      -Value 'Invoke-BashNl'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'diff'    -Value 'Invoke-BashDiff'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'comm'    -Value 'Invoke-BashComm'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'column'  -Value 'Invoke-BashColumn'  -Force -Scope Global -Option AllScope
Set-Alias -Name 'join'    -Value 'Invoke-BashJoin'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'paste'   -Value 'Invoke-BashPaste'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'tee'     -Value 'Invoke-BashTee'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'xargs'   -Value 'Invoke-BashXargs'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'jq'      -Value 'Invoke-BashJq'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'date'    -Value 'Invoke-BashDate'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'seq'     -Value 'Invoke-BashSeq'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'expr'    -Value 'Invoke-BashExpr'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'du'      -Value 'Invoke-BashDu'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'tree'    -Value 'Invoke-BashTree'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'env'      -Value 'Invoke-BashEnv'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'nohup'    -Value 'Invoke-BashNohup'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'printenv' -Value 'Invoke-BashPrintenv' -Force -Scope Global -Option AllScope
# true / false as PROGRAMS (env true, xargs false, timeout 1 false): the script builtins never reach these.
Set-Alias -Name 'true'     -Value 'Invoke-BashTrue'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'false'    -Value 'Invoke-BashFalse'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'basename' -Value 'Invoke-BashBasename' -Force -Scope Global -Option AllScope
Set-Alias -Name 'dirname'  -Value 'Invoke-BashDirname'  -Force -Scope Global -Option AllScope
# cd: module-mode only (the transpiler emits its own cd via EmitCd). Routed through
# Invoke-BashCd rather than straight to Set-Location so BOTH halves of the working
# directory move - Set-Location alone leaves Environment.CurrentDirectory behind, which
# made relative reads resolve against the pre-cd directory. See InvokeBashCdCommand.
Set-Alias -Name 'cd'       -Value 'Invoke-BashCd'       -Force -Scope Global -Option AllScope
Set-Alias -Name 'pwd'      -Value 'Invoke-BashPwd'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'hostname' -Value 'Invoke-BashHostname' -Force -Scope Global -Option AllScope
Set-Alias -Name 'whoami'   -Value 'Invoke-BashWhoami'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'uname'    -Value 'Invoke-BashUname'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'fold'     -Value 'Invoke-BashFold'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'expand'   -Value 'Invoke-BashExpand'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'unexpand' -Value 'Invoke-BashUnexpand' -Force -Scope Global -Option AllScope
Set-Alias -Name 'strings'  -Value 'Invoke-BashStrings'  -Force -Scope Global -Option AllScope
Set-Alias -Name 'split'    -Value 'Invoke-BashSplit'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'tac'      -Value 'Invoke-BashTac'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'base64'   -Value 'Invoke-BashBase64'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'md5sum'   -Value 'Invoke-BashMd5sum'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'od'       -Value 'Invoke-BashOd'       -Force -Scope Global -Option AllScope
Set-Alias -Name 'sha1sum'  -Value 'Invoke-BashSha1sum'  -Force -Scope Global -Option AllScope
Set-Alias -Name 'sha256sum' -Value 'Invoke-BashSha256sum' -Force -Scope Global -Option AllScope
Set-Alias -Name 'file'     -Value 'Invoke-BashFile'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'rg'       -Value 'Invoke-BashRg'       -Force -Scope Global -Option AllScope
Set-Alias -Name 'gzip'     -Value 'Invoke-BashGzip'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'gunzip'   -Value 'Invoke-BashGunzip'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'zcat'     -Value 'Invoke-BashZcat'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'tar'      -Value 'Invoke-BashTar'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'yq'       -Value 'Invoke-BashYq'       -Force -Scope Global -Option AllScope
Set-Alias -Name 'xan'      -Value 'Invoke-BashXan'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'sleep'    -Value 'Invoke-BashSleep'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'time'     -Value 'Invoke-BashTime'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'which'    -Value 'Invoke-BashWhich'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'ping'       -Value 'Invoke-BashPing'       -Force -Scope Global -Option AllScope
Set-Alias -Name 'tracert'    -Value 'Invoke-BashTraceroute' -Force -Scope Global -Option AllScope
Set-Alias -Name 'traceroute' -Value 'Invoke-BashTraceroute' -Force -Scope Global -Option AllScope
# psgit: structured git viewer. Deliberately NOT aliased to `git` — native git stays interactive.
Set-Alias -Name 'psgit'      -Value 'Invoke-BashGit'        -Force -Scope Global -Option AllScope
# gtui: interactive git-status TUI (Strata-gated; a build without Strata answers "not included in this build", exit 127).
Set-Alias -Name 'gtui'       -Value 'Invoke-BashGitTui'     -Force -Scope Global -Option AllScope
# psav: ffmpeg wrapper (screenshots / demo GIFs / clips / screen recordings) emitting typed objects.
# Deliberately NOT aliased to `ffmpeg` — the native binary stays available and fully interactive.
Set-Alias -Name 'psav'       -Value 'Invoke-BashFfmpeg'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'psffmpeg'   -Value 'Invoke-BashFfmpeg'     -Force -Scope Global -Option AllScope
# avtui: interactive media gallery (Strata-gated; a build without Strata answers "not included in this build", exit 127).
Set-Alias -Name 'avtui'      -Value 'Invoke-BashFfmpegTui'  -Force -Scope Global -Option AllScope
Set-Alias -Name 'alias'    -Value 'Invoke-BashAlias'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'unalias'  -Value 'Invoke-BashAlias'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'balias'   -Value 'Invoke-BashAlias'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'trap'     -Value 'Invoke-BashTrap'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'readlink' -Value 'Invoke-BashReadlink' -Force -Scope Global -Option AllScope
Set-Alias -Name 'mktemp'   -Value 'Invoke-BashMktemp'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'type'     -Value 'Invoke-BashType'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'bash'     -Value 'Invoke-BashBash'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'sh'       -Value 'Invoke-BashBash'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'wait'     -Value 'Invoke-BashWait'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'jobs'     -Value 'Invoke-BashJobs'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'fg'       -Value 'Invoke-BashFg'       -Force -Scope Global -Option AllScope
Set-Alias -Name 'bg'       -Value 'Invoke-BashBg'       -Force -Scope Global -Option AllScope
Set-Alias -Name 'shift'    -Value 'Invoke-BashShift'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'getopts' -Value 'Invoke-BashGetopts' -Force -Scope Global -Option AllScope
Set-Alias -Name 'flock' -Value 'Invoke-BashFlock' -Force -Scope Global -Option AllScope
Set-Alias -Name 'timeout' -Value 'Invoke-BashTimeout' -Force -Scope Global -Option AllScope
Set-Alias -Name 'times' -Value 'Invoke-BashTimes' -Force -Scope Global -Option AllScope
# Replaces PowerShell's own `history` alias (Get-History): a script's history is bash's (Invoke-BashHistory).
Set-Alias -Name 'history' -Value 'Invoke-BashHistory' -Force -Scope Global -Option AllScope
# Replaces PowerShell's own `fc` alias (Format-Custom, read-only, hence -Force): bash's fc lists the same history.
Set-Alias -Name 'fc' -Value 'Invoke-BashFc' -Force -Scope Global -Option AllScope
Set-Alias -Name 'hash' -Value 'Invoke-BashHash' -Force -Scope Global -Option AllScope
Set-Alias -Name 'umask' -Value 'Invoke-BashUmask' -Force -Scope Global -Option AllScope
Set-Alias -Name 'ulimit' -Value 'Invoke-BashUlimit' -Force -Scope Global -Option AllScope
Set-Alias -Name 'compgen' -Value 'Invoke-BashCompgen' -Force -Scope Global -Option AllScope
Set-Alias -Name 'realpath' -Value 'Invoke-BashRealpath' -Force -Scope Global -Option AllScope
Set-Alias -Name 'mapfile'  -Value 'Invoke-BashMapfile'  -Force -Scope Global -Option AllScope
Set-Alias -Name 'readarray' -Value 'Invoke-BashMapfile' -Force -Scope Global -Option AllScope
# --- unset ---

# Invoke-BashUnset migrated to InvokeBashUnsetCommand.cs (REFACTOR-2 follow-on, vars batch).

# --- pushd / popd / dirs ---

# Invoke-BashPushd / Invoke-BashPopd / Invoke-BashDirs migrated to binary cmdlets
# (REFACTOR-2 dir-stack batch): see InvokeBashPushdCommand.cs / InvokeBashPopdCommand.cs
# / InvokeBashDirsCommand.cs in PsBash.Cmdlets. The location stack itself remains
# PowerShell's built-in default stack (the one Push-Location / Pop-Location -Stack /
# Get-Location -Stack manage), exactly as the oracle used it — no $global:BashDirStack
# array is introduced. The Set-Alias lines for pushd / popd / dirs near the bottom of
# this module resolve to the cmdlets.

# --- yes ---

# Invoke-BashYes migrated to binary cmdlet (REFACTOR-2):
# see InvokeBashYesCommand.cs in PsBash.Cmdlets.

# --- tput ---

# Invoke-BashTput migrated to binary cmdlet (REFACTOR-2 follow-on):
# see InvokeBashTputCommand.cs in PsBash.Cmdlets.

# --- kill ---

# --- kill Command ---
# Invoke-BashKill migrated to a binary cmdlet
# (PsBash.Cmdlets/InvokeBashKillCommand.cs). No flag collides with a PowerShell
# common parameter, so the cmdlet takes everything via Arguments; the
# `Set-Alias kill -> Invoke-BashKill` below resolves to the cmdlet.

# --- test (standalone) ---

# Invoke-BashTest is a binary cmdlet (PsBash.Cmdlets.InvokeBashTestCommand) since REFACTOR-2 follow-on.
# Test-BashCondition removed (dead code, verified no in-tree caller of the shipped module/build/tests); superseded by the InvokeBashTestCommand binary cmdlet above.

# --- let ---

# Invoke-BashLet migrated to InvokeBashLetCommand.cs (REFACTOR-2 follow-on, vars batch).

# --- id ---
# Migrated to InvokeBashIdCommand.cs (REFACTOR-2 Phase 4-follow-on). The
# Set-Alias 'id' below resolves to the binary cmdlet.

# --- shuf ---
# Migrated to InvokeBashShufCommand.cs (REFACTOR-2 follow-on). The
# Set-Alias 'shuf' below resolves to the binary cmdlet.

# Invoke-BashInstall migrated to a binary cmdlet (REFACTOR-2):
# src/PsBash.Cmdlets/InvokeBashInstallCommand.cs. The Set-Alias line below
# resolves to the cmdlet.

# --- Object Browse Workbench ---

function New-BrowseAction {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Description,
        [Parameter(Mandatory)][scriptblock]$Script,
        [switch]$Destructive
    )

    [PSCustomObject]@{
        PSTypeName   = 'PsBash.BrowseAction'
        Name         = $Name
        Description  = $Description
        Destructive  = [bool]$Destructive
        Script       = $Script
    }
}

function New-BrowseAdapter {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string[]]$TypeNames,
        [string[]]$DisplayProperties = @(),
        [Parameter(Mandatory)][object[]]$Actions
    )

    [PSCustomObject]@{
        PSTypeName         = 'PsBash.BrowseAdapter'
        Name               = $Name
        TypeNames          = $TypeNames
        DisplayProperties  = $DisplayProperties
        Actions            = $Actions
    }
}

function Initialize-BrowseAdapters {
    $existing = Get-Variable -Name BrowseAdapters -Scope Script -ErrorAction Ignore
    if ($existing -and $existing.Value) { return }

    $inspect = New-BrowseAction -Name 'inspect' -Description 'Show object properties' -Script {
        param($Current, [object[]]$Items)
        foreach ($item in $Items) {
            $item | Select-Object -Property *
        }
    }

    $fileDelete = New-BrowseAction -Name 'delete' -Description 'Remove selected files or directories' -Destructive -Script {
        param($Current, [object[]]$Items)
        foreach ($item in $Items) {
            $path = Get-BrowseTargetText -InputObject $item
            if ([PsBash.Cmdlets.BashRuntime]::MisreadsName($ExecutionContext.SessionState, $path)) {
                # Remove-Item reads `\` as `/` and would delete another file. A folder that isn't empty is refused.
                try { [PsBash.Cmdlets.BashRuntime]::LiteralItem($ExecutionContext.SessionState, $path).Delete() }
                catch { Write-Error -ErrorRecord $_ }
            }
            else { Remove-Item -LiteralPath $path -Force }
        }
    }

    $stopProcess = New-BrowseAction -Name 'stop' -Description 'Stop selected processes' -Destructive -Script {
        param($Current, [object[]]$Items)
        foreach ($item in $Items) {
            if ($item.PSObject.Properties['Id']) {
                Stop-Process -Id $item.Id
            } elseif ($item.PSObject.Properties['PID']) {
                Stop-Process -Id $item.PID
            } else {
                Stop-Process -InputObject $item
            }
        }
    }

    $script:BrowseAdapters = @(
        (New-BrowseAdapter -Name 'file' -TypeNames @(
            'System.IO.FileInfo', 'System.IO.DirectoryInfo', 'PsBash.LsEntry', 'PsBash.FindEntry'
        ) -DisplayProperties @('Mode', 'Name', 'Length', 'SizeBytes', 'LastWriteTime', 'FullName', 'Path') -Actions @($inspect, $fileDelete)),
        (New-BrowseAdapter -Name 'process' -TypeNames @(
            'System.Diagnostics.Process', 'PsBash.PsEntry'
        ) -DisplayProperties @('ProcessName', 'Name', 'Id', 'PID', 'CPU', 'WS', 'Path') -Actions @($inspect, $stopProcess)),
        (New-BrowseAdapter -Name 'default' -TypeNames @('*') -DisplayProperties @() -Actions @($inspect))
    )
}

# Register a custom browse adapter so a user's module can drive the `browse`
# workbench for its own object types. The registry ($script:BrowseAdapters)
# lives in THIS module's scope, so a `$script:BrowseAdapters += ...` from another
# module would write the wrong scope — this function is the supported entry point.
# User adapters take precedence over the built-ins; the 'default' fallback stays last.
function Register-BrowseAdapter {
    [CmdletBinding(DefaultParameterSetName = 'Object')]
    param(
        [Parameter(Mandatory, ParameterSetName = 'Object', ValueFromPipeline)]
        [PSObject]$Adapter,

        [Parameter(Mandatory, ParameterSetName = 'Inline')]
        [string]$Name,
        [Parameter(Mandatory, ParameterSetName = 'Inline')]
        [string[]]$TypeNames,
        [Parameter(ParameterSetName = 'Inline')]
        [string[]]$DisplayProperties = @(),
        [Parameter(Mandatory, ParameterSetName = 'Inline')]
        [object[]]$Actions
    )

    process {
        Initialize-BrowseAdapters
        if ($PSCmdlet.ParameterSetName -eq 'Inline') {
            $Adapter = New-BrowseAdapter -Name $Name -TypeNames $TypeNames `
                -DisplayProperties $DisplayProperties -Actions $Actions
        }

        $others  = @($script:BrowseAdapters | Where-Object { $_.Name -ne $Adapter.Name -and $_.Name -ne 'default' })
        $default = @($script:BrowseAdapters | Where-Object { $_.Name -eq 'default' })
        # Prepend the user adapter so it wins over built-ins; keep 'default' last.
        $script:BrowseAdapters = @($Adapter) + $others + $default
    }
}

function Get-BrowseAdapter {
    [CmdletBinding()]
    param([string]$Name)

    Initialize-BrowseAdapters
    if ($Name) { return @($script:BrowseAdapters | Where-Object Name -eq $Name) }
    $script:BrowseAdapters
}

function Unregister-BrowseAdapter {
    [CmdletBinding()]
    param([Parameter(Mandatory)][string]$Name)

    Initialize-BrowseAdapters
    if ($Name -eq 'default') { throw "Cannot remove the 'default' browse adapter." }
    $script:BrowseAdapters = @($script:BrowseAdapters | Where-Object { $_.Name -ne $Name })
}

function Resolve-BrowseAdapter {
    [CmdletBinding()]
    param([Parameter(ValueFromPipeline, Mandatory)][object]$InputObject)

    process {
        Initialize-BrowseAdapters
        $typeNames = @($InputObject.PSTypeNames)
        $dotNetType = $InputObject.GetType().FullName

        foreach ($adapter in $script:BrowseAdapters) {
            foreach ($pattern in $adapter.TypeNames) {
                if ($pattern -eq '*') { continue }
                if ($typeNames -contains $pattern -or $dotNetType -eq $pattern -or $dotNetType -like $pattern) {
                    return $adapter
                }
            }
        }

        $script:BrowseAdapters | Where-Object Name -eq 'default' | Select-Object -First 1
    }
}

function Get-BrowseDisplayProperties {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$InputObject,
        [object]$Adapter
    )

    if (-not $Adapter) {
        $Adapter = Resolve-BrowseAdapter -InputObject $InputObject
    }

    $props = @($Adapter.DisplayProperties | Where-Object { $InputObject.PSObject.Properties[$_] })
    if ($props.Count -gt 0) { return $props }

    $standardMembers = $InputObject.PSObject.Members['PSStandardMembers']
    if ($standardMembers -and $standardMembers.Members['DefaultDisplayPropertySet']) {
        $defaultDisplay = $standardMembers.Members['DefaultDisplayPropertySet'].ReferencedPropertyNames
        if ($defaultDisplay -and $defaultDisplay.Count -gt 0) {
            return @($defaultDisplay | Where-Object { $InputObject.PSObject.Properties[$_] })
        }
    }

    @($InputObject.PSObject.Properties |
        Where-Object { $_.MemberType -in @('NoteProperty', 'Property', 'AliasProperty') } |
        Select-Object -First 6 -ExpandProperty Name)
}

function Get-BrowseTargetText {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object]$InputObject)

    foreach ($name in @('FullName', 'Path', 'Name', 'ProcessName', 'Id', 'PID', 'BashText')) {
        $prop = $InputObject.PSObject.Properties[$name]
        if ($prop -and $null -ne $prop.Value -and "$($prop.Value)" -ne '') {
            return "$($prop.Value)"
        }
    }

    "$InputObject"
}

function New-BrowseBinding {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object[]]$Objects,
        [int]$CurrentIndex = 0,
        [int[]]$SelectedIndex = @()
    )

    if ($Objects.Count -eq 0) {
        return [PSCustomObject]@{
            PSTypeName = 'PsBash.BrowseBinding'
            Current    = $null
            Items      = @()
            Indexes    = @()
        }
    }

    if ($CurrentIndex -lt 0 -or $CurrentIndex -ge $Objects.Count) {
        throw "browse: current index $CurrentIndex is outside 0..$($Objects.Count - 1)"
    }

    $indexes = if ($SelectedIndex.Count -gt 0) {
        @($SelectedIndex | Sort-Object -Unique)
    } else {
        @($CurrentIndex)
    }

    foreach ($idx in $indexes) {
        if ($idx -lt 0 -or $idx -ge $Objects.Count) {
            throw "browse: selected index $idx is outside 0..$($Objects.Count - 1)"
        }
    }

    [PSCustomObject]@{
        PSTypeName = 'PsBash.BrowseBinding'
        Current    = $Objects[$CurrentIndex]
        Items      = @($indexes | ForEach-Object { $Objects[$_] })
        Indexes    = $indexes
    }
}

function Test-BrowseCommandRequiresConfirmation {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Command,
        [object[]]$Items = @()
    )

    $destructive = '(?i)(^|[\s|;&])(?:rm|del|erase|rmdir|remove-item|stop-process|restart-service|stop-service|set-service|kill|invoke-bashrm|invoke-bashkill)\b'
    if ($Command -match $destructive) { return $true }
    if ($Items.Count -gt 1 -and $Command -match '(?i)\b(?:remove|stop|restart|delete|kill)\b') { return $true }
    return $false
}

function New-BrowseSafetyPreview {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Kind,
        [Parameter(Mandatory)][string]$Command,
        [Parameter(Mandatory)][object[]]$Items
    )

    [PSCustomObject]@{
        PSTypeName            = 'PsBash.BrowseSafetyGate'
        RequiresConfirmation  = $true
        Kind                  = $Kind
        Command               = $Command
        Targets               = @($Items | ForEach-Object { Get-BrowseTargetText -InputObject $_ })
        Message               = "browse: $Kind requires -Force"
    }
}

function Invoke-BrowseCommand {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Command,
        [object]$Current,
        [object[]]$Items = @(),
        [switch]$Force
    )

    $boundItems = if ($Items.Count -gt 0) { @($Items) } elseif ($null -ne $Current) { @($Current) } else { @() }
    if ((Test-BrowseCommandRequiresConfirmation -Command $Command -Items $boundItems) -and -not $Force) {
        return New-BrowseSafetyPreview -Kind 'exec' -Command $Command -Items $boundItems
    }

    & {
        param($BrowseCommand, $BrowseCurrent, [object[]]$BrowseItems)
        Set-Variable -Name '1' -Value $BrowseCurrent -Scope Local
        Set-Variable -Name '_' -Value $BrowseCurrent -Scope Local
        Set-Variable -Name 'items' -Value $BrowseItems -Scope Local
        Set-Variable -Name '__browse_current' -Value $BrowseCurrent -Scope Local
        Set-Variable -Name '__browse_items' -Value $BrowseItems -Scope Local
        Invoke-Expression $BrowseCommand
    } $Command $Current $boundItems
}

function ConvertTo-BrowseRow {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][object]$InputObject,
        [Parameter(Mandatory)][int]$Index,
        [int[]]$SelectedIndex = @()
    )

    $adapter = Resolve-BrowseAdapter -InputObject $InputObject
    $props = @(Get-BrowseDisplayProperties -InputObject $InputObject -Adapter $adapter)
    $values = [ordered]@{}
    foreach ($prop in $props) {
        $values[$prop] = $InputObject.PSObject.Properties[$prop].Value
    }

    [PSCustomObject]@{
        PSTypeName       = 'PsBash.BrowseRow'
        Index            = $Index
        Selected         = $SelectedIndex -contains $Index
        Adapter          = $adapter.Name
        TypeName         = $InputObject.PSTypeNames[0]
        Display          = ($values.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join '  '
        Properties       = $values
        OriginalObject   = $InputObject
    }
}

function Invoke-BrowseAction {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][object]$Current,
        [Parameter(Mandatory)][object[]]$Items,
        [switch]$Force
    )

    $adapter = Resolve-BrowseAdapter -InputObject $Current
    $action = @($adapter.Actions | Where-Object Name -eq $Name | Select-Object -First 1)
    if ($action.Count -eq 0) {
        throw "browse: action '$Name' is not available for adapter '$($adapter.Name)'"
    }

    if ($action[0].Destructive -and -not $Force) {
        return New-BrowseSafetyPreview -Kind "action:$Name" -Command $Name -Items $Items
    }

    & $action[0].Script $Current $Items
}

# PTY-11: full-screen browse workbench driven by single-key navigation.
#
# Reads keys with [Console]::ReadKey($true) (no Enter, no echo) and repaints
# only the cells that change (cursor mark + selection mark + the position line)
# using ANSI cursor movement instead of a per-keystroke Clear-Host — the
# per-keystroke full redraw was the original "ll | browse never-ending scroll"
# bug. The list is a viewport: it shows as many rows as the terminal has lines
# (header and position line aside) and scrolls to keep the cursor on screen, so
# every object is reachable; only the rows on screen are ever rendered (a row's
# text is built once, on first display), so a 10,000-object browse opens as
# fast as a 10-object one. The terminal size is polled while waiting for a key,
# so a resize redraws at once. Ctrl+C is read as a key (quit), and the finally
# block gives the terminal back on every exit path.
function Read-BrowseLine {
    # A one-line prompt read with ReadKey: Read-Host is not implemented by the
    # ps-bash host ("Specified method is not supported."). Enter accepts, Esc /
    # Ctrl+C cancels ($null), Backspace edits.
    param([string]$Prompt)
    [Console]::Write("$Prompt`: ")
    $sb = [System.Text.StringBuilder]::new()
    while ($true) {
        $k = [Console]::ReadKey($true)
        if ($k.Key -eq [ConsoleKey]::Enter) { [Console]::Write("`r`n"); return $sb.ToString() }
        if ($k.Key -eq [ConsoleKey]::Escape -or $k.KeyChar -eq [char]3) { [Console]::Write("`r`n"); return $null }
        if ($k.Key -eq [ConsoleKey]::Backspace) {
            if ($sb.Length -gt 0) { [void]$sb.Remove($sb.Length - 1, 1); [Console]::Write("`b `b") }
            continue
        }
        if ($k.KeyChar -ge ' ') { [void]$sb.Append($k.KeyChar); [Console]::Write($k.KeyChar) }
    }
}

function Invoke-BrowseInteractive {
    [CmdletBinding()]
    param([Parameter(Mandatory)][object[]]$Objects)

    # EOF / non-PTY misroute guard: an interactive workbench needs a real
    # terminal for single-key input. When stdin is a pipe or file (browse
    # misrouted onto a non-tty) ReadKey cannot block — bail with a clear error
    # instead of spinning. Invoke-BashBrowse already gates on this; the guard
    # here is defense-in-depth for any other caller of Invoke-BrowseInteractive.
    if ([Console]::IsInputRedirected) {
        Write-Error "browse: interactive workbench requires a terminal (stdin is redirected). Use 'browse --list' for non-interactive output."
        return
    }

    $count = $Objects.Count
    $current = 0
    $top = 0
    $selected = New-Object 'System.Collections.Generic.HashSet[int]'
    $rowCache = @{}
    $esc = [char]27

    $size = {
        $w = 80; $h = 24
        try { $w = [Console]::WindowWidth; $h = [Console]::WindowHeight } catch { }
        if ($w -le 0) { $w = 80 }
        if ($h -le 0) { $h = 24 }
        , @($w, $h)
    }
    $dims = & $size
    $width = $dims[0]; $height = $dims[1]
    # Header on terminal row 1, the list from row 2, the position line last.
    $page = { [Math]::Max(1, $height - 2) }

    # One screen line: control characters shown escaped, cut to the width.
    $fit = {
        param([string]$text, [int]$max)
        $text = [regex]::Replace($text, '[\x00-\x1f\x7f]', { param($m) switch ([int][char]$m.Value) { 10 { '\n' } 13 { '\r' } 9 { '\t' } default { '\x{0:x2}' -f [int][char]$m.Value } } })
        if ($max -lt 1) { return '' }
        if ($text.Length -gt $max) { $text = $text.Substring(0, [Math]::Max(0, $max - 1)) + '~' }
        $text
    }

    # A row's text, built once (ConvertTo-BrowseRow resolves the adapter).
    $rowText = {
        param($i)
        if (-not $rowCache.ContainsKey($i)) {
            $row = ConvertTo-BrowseRow -InputObject $Objects[$i] -Index $i
            $rowCache[$i] = "{0,3} {1}" -f $row.Index, $row.Display
        }
        $rowCache[$i]
    }

    # ESC[<row>;<col>H is 1-based. Item $i lives on terminal row ($i - $top + 2).
    $rowOf = { param($i) $i - $top + 2 }
    $lastVisible = { [Math]::Min($count - 1, $top + (& $page) - 1) }

    $positionLine = {
        $last = & $lastVisible
        $pos = if ($top -gt 0 -or $last -lt $count - 1) { "[{0}/{1} rows {2}-{3}]" -f ($current + 1), $count, ($top + 1), ($last + 1) } else { "[{0}/{1}]" -f ($current + 1), $count }
        & $fit "$pos  PgUp/PgDn page, Home/End, Esc quit" ($width - 1)
    }
    $paintPosition = { [Console]::Write(("$esc[{0};1H{1}$esc[K" -f $height, (& $positionLine))) }

    # Repaint just the two leading cells (cursor '>' + selection mark '*') for
    # one row, leaving the rest of the line untouched.
    $paintCell = {
        param($i)
        $cursor = if ($i -eq $current) { '>' } else { ' ' }
        $mark   = if ($selected.Contains($i)) { '*' } else { ' ' }
        [Console]::Write(("$esc[{0};1H{1}{2}" -f (& $rowOf $i), $cursor, $mark))
    }

    # Full-screen draw: clear, header, the rows on screen, the position line.
    # Used on entry, on scroll, on resize, and after an action's output.
    $drawAll = {
        [Console]::Write("$esc[2J$esc[H")
        [Console]::Write((& $fit "browse: $count object(s). Commands: n/p move, s select, i inspect, a action, e exec, q quit" ($width - 1)))
        $last = & $lastVisible
        for ($i = $top; $i -le $last; $i++) {
            $cursor = if ($i -eq $current) { '>' } else { ' ' }
            $mark   = if ($selected.Contains($i)) { '*' } else { ' ' }
            [Console]::Write(("$esc[{0};1H{1}{2} {3}" -f (& $rowOf $i), $cursor, $mark, (& $fit (& $rowText $i) ($width - 4))))
        }
        & $paintPosition
    }

    # Move the cursor; scroll (full redraw) only when it leaves the screen.
    # Dot-sourced (". $moveTo n"): it assigns $current / $top / $drawnTop in
    # this function's scope, which "&" (a child scope) would not.
    $moveTo = {
        param([int]$target)
        $target = [Math]::Max(0, [Math]::Min($count - 1, $target))
        if ($target -ne $current) {
            $prev = $current
            $current = $target
            $rows = & $page
            if ($current -lt $top) { $top = $current }
            elseif ($current -gt $top + $rows - 1) { $top = $current - $rows + 1 }
            if ($top -ne $drawnTop) {
                & $drawAll
                $drawnTop = $top
            } else {
                & $paintCell $prev
                & $paintCell $current
                & $paintPosition
            }
        }
    }

    # Park the cursor on the line below the list for action output / the prompt.
    $park = { [Console]::Write(("$esc[{0};1H$esc[K" -f $height)) }

    $hadCtrlC = $false
    try { $hadCtrlC = [Console]::TreatControlCAsInput; [Console]::TreatControlCAsInput = $true } catch { }
    try {
        & $drawAll
        $drawnTop = $top

        while ($true) {
            # Wait for a key, redrawing at once when the terminal changes size.
            while (-not [Console]::KeyAvailable) {
                $dims = & $size
                if ($dims[0] -ne $width -or $dims[1] -ne $height) {
                    $width = $dims[0]; $height = $dims[1]
                    $rows = & $page
                    if ($current -gt $top + $rows - 1) { $top = $current - $rows + 1 }
                    if ($top -gt 0 -and $top + $rows -gt $count) { $top = [Math]::Max(0, $count - $rows) }
                    & $drawAll
                    $drawnTop = $top
                }
                Start-Sleep -Milliseconds 25
            }

            $key = [Console]::ReadKey($true)
            $ch = $key.KeyChar
            if ($ch -eq [char]3) { & $park; return }   # Ctrl+C read as a key: quit

            $act = switch ($key.Key) {
                ([ConsoleKey]::DownArrow) { 'n' }
                ([ConsoleKey]::UpArrow)   { 'p' }
                ([ConsoleKey]::Escape)    { 'q' }
                ([ConsoleKey]::PageDown)  { 'pgdn' }
                ([ConsoleKey]::PageUp)    { 'pgup' }
                ([ConsoleKey]::Home)      { 'home' }
                ([ConsoleKey]::End)       { 'end' }
                default { [string]$ch }
            }

            switch -CaseSensitive ($act) {
                'q'    { & $park; return }
                'n'    { . $moveTo ($current + 1) }
                'j'    { . $moveTo ($current + 1) }
                'p'    { . $moveTo ($current - 1) }
                'k'    { . $moveTo ($current - 1) }
                'pgdn' { . $moveTo ($current + (& $page)) }
                'pgup' { . $moveTo ($current - (& $page)) }
                'home' { . $moveTo 0 }
                'end'  { . $moveTo ($count - 1) }
                's' {
                    if ($selected.Contains($current)) { [void]$selected.Remove($current) }
                    else { [void]$selected.Add($current) }
                    & $paintCell $current
                }
                'i' {
                    $binding = New-BrowseBinding -Objects $Objects -CurrentIndex $current -SelectedIndex @($selected)
                    & $park
                    Invoke-BrowseAction -Name 'inspect' -Current $binding.Current -Items $binding.Items | Format-List | Out-Host
                    Write-Host 'press any key to continue'
                    [void][Console]::ReadKey($true)
                    & $drawAll
                }
                'a' {
                    & $park
                    $name = Read-BrowseLine -Prompt 'action name'
                    if ($name) {
                        $binding = New-BrowseBinding -Objects $Objects -CurrentIndex $current -SelectedIndex @($selected)
                        try { Invoke-BrowseAction -Name $name -Current $binding.Current -Items $binding.Items | Out-Host }
                        catch { Write-Host "$_" }
                        Write-Host 'press any key to continue'
                        [void][Console]::ReadKey($true)
                    }
                    & $drawAll
                }
                'e' {
                    & $park
                    $cmd = Read-BrowseLine -Prompt 'exec command'
                    if ($cmd) {
                        $binding = New-BrowseBinding -Objects $Objects -CurrentIndex $current -SelectedIndex @($selected)
                        try { Invoke-BrowseCommand -Command $cmd -Current $binding.Current -Items $binding.Items | Out-Host }
                        catch { Write-Host "$_" }
                        Write-Host 'press any key to continue'
                        [void][Console]::ReadKey($true)
                    }
                    & $drawAll
                }
                default { } # ignore unmapped keys
            }
        }
    }
    finally {
        try { [Console]::TreatControlCAsInput = $hadCtrlC } catch { }
        try { [Console]::CursorVisible = $true } catch { }
    }
}

# Invoke-BashBrowse is now a binary cmdlet — PsBash.Cmdlets.InvokeBashBrowseCommand.
# The Set-Alias 'browse' line below resolves to the cmdlet; the supporting psm1
# helpers (New-BrowseBinding / ConvertTo-BrowseRow / Invoke-BrowseAction /
# Invoke-BrowseCommand / Invoke-BrowseInteractive plus the *-BrowseAdapter web)
# remain in this module and the cmdlet calls them via parameter-bound InvokeScript.

# --- Prompt Hook Integration ---

# Initialized at module load; tracks last known working directory for chpwd detection.
# MUST be $script: (module scope) to match the prompt wrapper, which reads and writes
# $script:__BashLastCwd. Initializing it as $global: left the script-scoped variable
# $null on the first prompt, so chpwd fired spuriously on shell startup (oldPath $null
# != the initial cwd) — bash does not fire chpwd for the shell's starting directory.
$script:__BashLastCwd = (Get-Location).Path

# Error log for hook exceptions; grows unbounded unless cleared by user.
# Unconditionally initialize to ensure it's always a List (idempotent on re-import).
$global:BashHookErrors = [System.Collections.Generic.List[object]]::new()

# Sentinel flag: true while the ps-bash prompt wrapper is installed.
$script:__BashHookPromptEnabled = $false

function Enable-BashHookPrompt {
    <#
    .SYNOPSIS
        Installs the ps-bash prompt wrapper that fires chpwd and prompt hooks.
    .DESCRIPTION
        Captures the current 'prompt' function, then installs a wrapper that:
          1. Detects directory changes and calls HookRegistry.FirePrompt.
          2. Delegates to the original prompt, preserving its output byte-for-byte.
        Idempotent: a second call is a no-op.
    #>
    if ($script:__BashHookPromptEnabled) {
        return
    }

    # Capture original prompt function (may be $null if none is defined).
    $existing = Get-Item -Path Function:\prompt -ErrorAction Ignore
    $script:__BashOriginalPrompt = if ($null -ne $existing) { $existing.ScriptBlock } else { $null }

    # Install the wrapper as the global 'prompt' function.
    Set-Item -Path Function:\global:prompt -Value {
        $currentPath = [PsBash.Cmdlets.BashRuntime]::ShownFolder($ExecutionContext.SessionState)
        $oldPath = $script:__BashLastCwd

        # Delegate to HookRegistry.FirePrompt (fires chpwd + prompt hooks).
        [PsBash.Cmdlets.HookRegistry]::Instance.FirePrompt(
            $ExecutionContext.SessionState,
            $oldPath,
            $currentPath)

        $script:__BashLastCwd = $currentPath

        # Delegate to original prompt and return its output.
        if ($null -ne $script:__BashOriginalPrompt) {
            & $script:__BashOriginalPrompt
        } else {
            "PS $($currentPath)> "
        }
    }

    $script:__BashHookPromptEnabled = $true
}

function Disable-BashHookPrompt {
    <#
    .SYNOPSIS
        Removes the ps-bash prompt wrapper and restores the original prompt.
    .DESCRIPTION
        Restores the prompt function that was captured by Enable-BashHookPrompt.
        If no original prompt was captured, removes the prompt function entirely.
        Idempotent: calling when not enabled is a no-op.
    #>
    if (-not $script:__BashHookPromptEnabled) {
        return
    }

    if ($null -ne $script:__BashOriginalPrompt) {
        Set-Item -Path Function:\global:prompt -Value $script:__BashOriginalPrompt
    } else {
        Remove-Item -Path Function:\global:prompt -ErrorAction SilentlyContinue
    }

    $script:__BashHookPromptEnabled = $false
}

Set-Alias -Name 'command'  -Value 'Invoke-BashCommand'  -Force -Scope Global -Option AllScope
Set-Alias -Name 'source'   -Value 'Invoke-BashSource'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'unset'    -Value 'Invoke-BashUnset'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'pushd'    -Value 'Invoke-BashPushd'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'popd'     -Value 'Invoke-BashPopd'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'dirs'     -Value 'Invoke-BashDirs'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'yes'      -Value 'Invoke-BashYes'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'tput'     -Value 'Invoke-BashTput'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'shopt'    -Value 'Invoke-BashShopt'    -Force -Scope Global -Option AllScope
Set-Alias -Name 'kill'     -Value 'Invoke-BashKill'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'test'     -Value 'Invoke-BashTest'     -Force -Scope Global -Option AllScope
# bash `[` alias. Pester's per-alias introspection (Get-Alias '[') treats
# the bracket as a wildcard pattern and explodes — but production callers
# either go through the transpiler (which emits Invoke-BashTest directly for
# the `[` form, never the alias) or use the cmdlet binder's call operator
# (`& '[' ...`), neither of which hits the wildcard hazard. Any Pester test
# that lists aliases must wrap the name in -LiteralName or fall back to
# Get-Command '[' to avoid the wildcard expansion.
Set-Alias -Name '['        -Value 'Invoke-BashTest'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'let'      -Value 'Invoke-BashLet'      -Force -Scope Global -Option AllScope
Set-Alias -Name 'id'       -Value 'Invoke-BashId'       -Force -Scope Global -Option AllScope
Set-Alias -Name 'shuf'     -Value 'Invoke-BashShuf'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'install'  -Value 'Invoke-BashInstall'  -Force -Scope Global -Option AllScope
Set-Alias -Name 'browse'   -Value 'Invoke-BashBrowse'   -Force -Scope Global -Option AllScope
Set-Alias -Name 'less'     -Value 'Invoke-BashLess'     -Force -Scope Global -Option AllScope
Set-Alias -Name 'more'     -Value 'Invoke-BashMore'     -Force -Scope Global -Option AllScope

# --- Type-level ToString for BashObject types ---
# Update-TypeData defines ToString() once per type name instead of per-object,
# eliminating the per-object Add-Member ScriptMethod overhead (~6x faster).
# A CodeMethod, never a ScriptMethod: a script block here is bound to this runspace's
# session state, and PowerShell's process-wide binder caches keep the type table that
# holds it, so a host that discards a runspace per command kept every one of them
# alive (BashRuntime.BashTextToString).
# Wrapped in & { } so the loop variable is block-scoped and never leaks into the
# runspace (see the conflicting-alias loop above; guarded by FindabilityGuardTests).
& {
    $toString = [PsBash.Cmdlets.BashRuntime].GetMethod('BashTextToString')
    foreach ($typeName in @(
            'PsBash.TextOutput', 'PsBash.LsEntry', 'PsBash.CatLine', 'PsBash.GrepMatch',
            'PsBash.WcResult', 'PsBash.FindEntry', 'PsBash.StatEntry', 'PsBash.PsEntry',
            'PsBash.DateOutput', 'PsBash.SeqOutput', 'PsBash.ExprOutput', 'PsBash.DuEntry',
            'PsBash.TreeEntry', 'PsBash.EnvEntry', 'PsBash.RgMatch', 'PsBash.GzipListOutput',
            'PsBash.TarListOutput', 'PsBash.TimeOutput', 'PsBash.WhichOutput', 'PsBash.AliasOutput',
            'PsBash.TrapOutput', 'PsBash.ReadlinkOutput', 'PsBash.MktempOutput', 'PsBash.TypeOutput'
        )) {
        Update-TypeData -TypeName $typeName -MemberName ToString -MemberType CodeMethod -Value $toString -Force
    }
}

# Every function the runtime defines, so a background job's state snapshot (BashStateSnapshot) carries only the
# functions the user defined; the job's own host already has these. Must stay the last statement of the file.
$global:__BashBaselineFunctions = [System.Collections.Generic.HashSet[string]]::new(
    [string[]]@(Get-ChildItem -Path Function: | ForEach-Object { $_.Name }),
    [System.StringComparer]::OrdinalIgnoreCase)
