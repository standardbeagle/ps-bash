# Paths: what a script sees, what the OS gets

Owner decision: **every path ps-bash produces for a script uses forward slashes, in drive form `C:/Users/x`.**
The drive letter stays (never MSYS `/c/Users/x`). Every path a script hands ps-bash keeps working in any
spelling it already accepted: `C:/x`, `C:\x`, `/c/x`, `/mnt/c/x`, `/tmp/x`, `//server/share/x`, relative.

There is exactly **one helper per direction**. Nothing else may convert separators.

| Direction | Helper | From PowerShell / emitted text |
|---|---|---|
| OS → script (outbound) | `PsBash.Core.BashPath.ToShell(path)` (`src/PsBash.Transpiler/BashPath.cs`) | `[PsBash.Cmdlets.BashRuntime]::ToShellPath(x)`; the emitter builds it with `PsBuild.RuntimeToShellPath(expr)` |
| script → OS (inbound) | `PsBash.Core.RuntimePath.Map` → `WindowsPath.Normalize` | cmdlets: `FileSystemHelpers.NormalizeOperandPath` / `ProviderPath`; emitted text: `PsBuild.RuntimeMapPath(expr)` (`BashRuntime.MapPath`) |

`PathMappingGuardTests` (Core.Tests) fails on any `.Replace('\\', '/')`, `.Replace('/', '\\')` (C#,
including inside emitted text) or `-replace '\\', '/'` (psm1/ps1) outside the two helpers. Its allow-list
names the only exceptions: tar member names, which are archive data, not filesystem paths.

## `BashPath.ToShell`

- Windows only. Off Windows a backslash is an ordinary file-name character and the path is returned unchanged.
- `\` → `/`; drive kept: `C:\Users\x` → `C:/Users/x`, `C:\` → `C:/`.
- UNC: `\\server\share\x` → `//server/share/x`. Long-path prefixes are dropped: `\\?\C:\x` → `C:/x`,
  `\\?\UNC\s\sh` → `//s/sh`.
- Relative stays relative: `..\x` → `../x`, `sub\dir` → `sub/dir`.
- Idempotent; `null` → `""`. The inbound mapper reads every result back (`WindowsPath.Normalize(ToShell(p)) == p`).
- Apply it only to a value that IS a path. It never parses or guesses: a message, a definition or a
  regex is not passed through it.

## The rule for new code

- A cmdlet that prints a path (or stores one a script reads) prints `BashPath.ToShell(path)`.
- A walker that builds its display path a component at a time (the root as typed + each name) joins with
  `BashPath.Child(dir, name)` (`/` on every OS), never `Path.Combine` / `+ Path.DirectorySeparatorChar +`: rg
  printed `src\sub\b.txt`. `PathMappingGuardTests` rejects the hand join; `WalkedPathOutputGuardTests` (Cmdlets.Tests)
  runs each tree-walking command (rg, grep -r, find, ls -R, du, cp -rv, diff -r) and fails on a `\` in its output.
- A cmdlet that receives a path from a script resolves it with `NormalizeOperandPath` / `ProviderPath`
  and never prints the resolved native form back; diagnostics name the operand as typed (see
  runtime-functions.md, "Diagnostics name operands as typed").
- Emitted PowerShell never calls a Transpiler type directly (load order): it calls
  `[PsBash.Cmdlets.BashRuntime]::ToShellPath` / `::MapPath`, built by `PsBuild`.
- Native child processes receive arguments exactly as the script produced them: ps-bash does not
  rewrite argv. What changes is only what ps-bash itself produced (`$PWD`, `~`, `mktemp`, ...), which
  Windows programs accept with forward slashes.

## Inventory (outbound producers)

### Variables

| Value | Set at | Notes |
|---|---|---|
| `$PWD` | emitter `EmitCd`; `BashShellState.RestoreWorkingDirectory` (every subshell form: `( )`, `$( )`, pipe stages); `InvokeBashPushdCommand.SyncProcessWorkingDirectory` (pushd/popd, module-mode cd); launcher `Program.BuildInvocationCwdPreamble`; host startup (`Host/Program.cs`, interactive and stateful sessions); `Spec.Tests/InHostExecutor` | bash `$PWD` / `${PWD}` read `$env:PWD` (`PsBuild.TryMapSpecialVar`), not PowerShell's automatic `$PWD` (a native `PathInfo`). Native children inherit the same `PWD`. |
| `$OLDPWD` | `EmitCd`, `SyncProcessWorkingDirectory` | `cd -` reads it back through the inbound mapper. |
| `$HOME`, `~`, `~/x` | `SdkRunspaceSetup.ps1` (runspace creation), `SdkWorker.SyncHomeToEnvironment` (per request) | The PowerShell `$HOME` variable (ReadOnly, AllScope) holds the shell form; the FileSystem provider's Home stays native. A script's own `HOME=...` is kept as written. |
| `~+`, `~-` | emitter `TildeSub`, `BashParser.Simple` tilde-in-assignment | read `$env:PWD` / `$env:OLDPWD`; the text as typed when the variable is unset, as in bash. |
| `$0`, `BASH_SOURCE[0]` (script file) | launcher `Program.BuildPositionalPreamble` | `ps-bash sub\s.sh` → `sub/s.sh`; `-c CMD NAME` keeps NAME as given. |
| `BASH_SOURCE` (sourced file) | `InvokeBashSourceCommand` | the operand, through `ToShell`. |
| `$SHELL` default | `BashRuntime.DefaultShell` | |
| `<(cmd)`, `>(cmd)` (the temp file word) | psm1 `Invoke-ProcessSub`, `New-BashProcessSubPath` | through `BashRuntime.ToShellPath`: `wc -l <(cmd)` printed `C:\…\psub-…` |
| `/tmp` in a glob pattern | `PsEmitter.EmitGlobPatternExpr` (`PsBuild.TempDirExpr`) | |
| `PATH` | not changed | see "PATH" below. |

### Command output

| Command | Site |
|---|---|
| `pwd`, `dirs`, `pushd`/`popd` listing | `InvokeBashPwdCommand`, `InvokeBashDirsCommand.Present` |
| `cd -`, `cd` via `CDPATH` (echo the new directory) | `PsEmitter.EmitCd` |
| `mktemp` | `InvokeBashMktempCommand` (`BashText`; `Path` stays native for PowerShell callers) |
| `realpath`, `readlink` | `InvokeBashRealpathCommand`, `InvokeBashReadlinkCommand` |
| `which`, `type`, `command -v`/`-V` | `InvokeBashWhichCommand`, `InvokeBashTypeCommand.PathFiles` (PATH entry + `/` + file), `InvokeBashCommandCommand.Describe` |
| glob results | `BashGlob` keeps the pattern's own separators; `ConvertToBashWordsCommand` relativizes through `ToShell`. A backslash that begins a name is no separator (see below) |
| `find`, `ls`, `du`, `tree`, `file`, `stat` names | the per-cmdlet display helpers (`OperandDisplay`, `FileHeaders`) |
| file-name prefixes and headers (`grep`, `rg`, `head`/`tail` `==> f <==`, `wc`, `cat`, `sed`, `sort`, `split`, `gzip`, `tar -v`, `cp`/`mv`/`ln`/`rm`/`mkdir`/`rmdir`/`install`/`chmod`/`tee` `-v` and errors) | `BashPath.ToShell` at each display site (was a per-cmdlet `Replace`) |
| prompt `\w` / `\W` | `BashPromptText` (reads `$PWD`; `HOME` and the fallback cwd through `ToShell`) |

### A backslash before a pattern never names a root

On Windows a literal backslash in a pattern separates only **after a name or a drive letter**: `dir\\*`, `C:\\dir\\*`,
`C:\\*`. One that begins a name (at the start of the word, or after `/`) is part of that name, as in bash, and since no
Windows file has it, the word matches nothing and stays text:

| Word | bash | ps-bash on Windows |
|---|---|---|
| `\\*`, `$dir\\*` with an empty `dir`, `/\\*`, `dir/\\*` | text | text |
| `\\\\server\\share\\*` | text | text: with an empty variable it would reach a server the script never named. ps-bash expands no pattern on a UNC path; `//server/share/*` is `/server/share/*` on the current drive |
| `$dir/*` with an empty `dir`, `/*` | the root | the root of the current drive |
| `dir\\*`, `C:\\dir\\*`, `C:\\*` | text | the directory written; an expansion never starts higher than the script wrote |

`BashGlobText.BeginsNameWithBackslash` is the one rule, for `BashGlob` (every word the shell expands), for the operands a command
expands itself in a direct module call (`FileSystemHelpers.IsCmdletGlobOperand`, `ResolveOperandPaths`) and for the module's
`Resolve-BashGlob`. From v0.14.3 to v0.15.10 `\\*` listed the root of the current drive. Tests: `BashGlobTests`,
`BackslashBeforePatternTests` (Core and Differential), `WordShapeTests`.

### Inbound mappers (one helper)

`RuntimePath.Map` (Windows: `/tmp` → the caller's temporary folder, see below, then `WindowsPath.Normalize`: `/c/x`, `/mnt/c/x`, `C:/x` → `C:\x`;
`PSBASH_UNIX_PATHS=1` also maps other `/x` forms). Callers: `FileSystemHelpers.NormalizeOperandPath` /
`ProviderPath` (every cmdlet operand), `BashRuntime.MapPath` (emitted `cd`, `[ -f ]` / `[[ -f ]]` — a literal `/c/x` too, as `test` maps it — redirects), the
interactive shell's cwd sync. Under `PSBASH_UNIX_PATHS=1` the emitter leaves a literal drive operand of a command
that maps it itself and prints operands as typed (`ls du tree find wc file grep rg`, `PsEmitter.DriveOperandAsTypedCmdlets`)
unchanged, so `ls -d /c/Windows` prints `/c/Windows` in both modes.

One comparison-only inverse exists: `RuntimePath.TryUnmapTmp` lets `[[ $PWD == /tmp* ]]` and `case` match a
temp-directory value against the `/tmp` spelling (`BashPatternMatch`). It never produces output.

### Folders that a variable names

A path is never built from a variable that is empty, relative or the root of a drive: `"$TEMP" + "/x"` with an empty `TEMP`
is a file in the root. Each such folder has one owner, which answers with a usable folder or with nothing, and "nothing" is
an error for the command that needs it.

| Folder | Owner | Rule |
|---|---|---|
| the folder for temporary files | `TempFolder` | Windows: the first of `TEMP`, `TMP`, `LOCALAPPDATA\Temp`, `USERPROFILE\AppData\Local\Temp`, the account's `Temp`, and the system's `Temp` (only if it can be written). A variable counts when it holds a whole path that is not a root; a folder derived from another variable must also exist. Linux and macOS: `TMPDIR` when it is absolute and not `/`, else `/tmp`. `Path.GetTempPath()` is not used: with an empty `TMP` or `TEMP` it returns text that is no path. Windows only: the folder is then spelled as the system does (`Path.GetFullPath`), so a short name such as `RUNNER~1` becomes the long one and `/tmp`, `mktemp` and `pwd` agree. |
| `/tmp`, `mktemp`, `<( )`, scratch files of a command | `ShellTmp` | The caller's folder, fixed when its command starts. `TEMP=`, `unset TEMP` or `export TEMP=...` in the script changes what a child program is given, not where `/tmp` is. `mktemp -t` and `-p` still read `TMPDIR` at that moment, as in GNU. Off Windows `/tmp` is `/tmp`, and only the scratch files follow `TMPDIR`. |
| files that outlive a command (module copies, sockets, `less` pages) | `HostTempPath` | The host's own folder, fixed when it starts. |
| `~`, `$HOME` | `SdkWorker.SyncHomeToEnvironment`, `PsBuild.Home` | The caller's `HOME` (`USERPROFILE` on Windows, when it is a whole path), else the account's home folder, else nothing: `$HOME` is empty and `~` is an error. Never the home of the caller before. |
| the history file (`HISTFILE` of `bash -i -c`, `history` without a `HISTFILE`) | `ShellArgs.HistoryHome`, `InvokeBashHistoryCommand.DefaultFile` | In `HOME`. On Windows only when that is a full path or `/tmp` and below (`WindowsPath.IsFullOrBelowTmp`); otherwise there is no history file, and never the account's own. |
| settings (`PSBASH_TRACE`, `PSBASH_HOST_LOG`, `PSBASH_STYLE_PATH`, ...) | `SettingsPaths` | A relative path is made absolute once, against the folder the process starts in. `PSBASH_HOME` must be absolute; otherwise the default folder is used. |

`/tmp` belongs to the caller, so two callers of one host with different `TEMP`s each get their own. `sh -c`, `bash -c` and
background jobs keep the `/tmp` of the shell that started them. A separate `ps-bash` process is a new caller and reads the
variables it is given.

Without any folder, `/tmp/x` ends the shell with status 1 and
`/tmp: no folder for temporary files: set TEMP to a full path that is not the root of a drive`.

Git Bash fixes its `/tmp` when it starts too, but asks `TMP` before `TEMP`, and without both it takes the profile folder.
ps-bash asks `TEMP` first, because that is where its `/tmp` has always been.

Tests: `TempFolderTests`, `ShellTmpTests`, `SettingsPathsTests` (Core), `FolderSettingsTests`, `NoTempFolderTests` (Host),
`TmpFolderEndToEndTests`, `SettingsPathEndToEndTests` (Shell).

### A backslash off Windows (one call into the provider)

Off Windows `\` is an ordinary file-name character, but PowerShell's FileSystem provider folds every `\` to `/` on
every OS, in `GetUnresolvedProviderPathFromPSPath`, `GetResolvedProviderPathFromPSPath`, `Get-Item`, `Test-Path` and
`Set-Location`. A file named `a\b` was looked up as `a/b`, so no cmdlet could read, stat, copy or remove it.

- `Cmdlets/ProviderPaths.cs` is the only caller of the provider-path API (guard `ProviderPathChokePointGuardTests`,
  Core.Tests). `FileSystemHelpers.ProviderPath` and the cmdlet glob slices go through it, and the module goes through
  `BashRuntime.UnresolvedProviderPath`. Off Windows the backslashes pass through the provider as a code point the
  path does not contain, then come back. The current location, a PSDrive root, `..`, an unknown drive's throw, the
  empty operand and device names behave as before. A direct-call wildcard (`Invoke-BashLs '*\*'`) asks the provider
  with `?` in place of each `\` and keeps only the matches that have the `\`.
- The emitted file tests call module helpers instead of `Test-Path` / `Get-Item`. `[ -e/-f/-d/-s/-h x ]` call
  `Test-BashPath`, and `-nt`/`-ot`/`-ef` call `Get-BashTestItem`. `stat` and the `find` roots resolve
  through `FileSystemHelpers.ProviderPath`.
  Each helper is the PowerShell cmdlet it replaced, on the literal name, except for a name PowerShell would read as
  another one (`BashRuntime.MisreadsName`: `\` off Windows, the names of the next section, and a relative name in the
  folder of the next item): that name is answered by `Invoke-BashTest` / `BashRuntime.LiteralItem`.
- `Set-Location` cannot enter a folder whose own name holds a `\`: the location stays in the folder before, or enters a
  folder `a/b` for the name `a\b`. `cd` moves the process and `$global:__PsBashCwd`, and `Cmdlets/SessionDirectory.cs`
  records per runspace that the location did not follow. `SessionDirectory.StartOf` is where the session's work starts;
  nothing else reads the location for that (guard `SessionDirectoryGuardTests`, exceptions listed there). A relative name
  is resolved from there (`ProviderPaths`), and what the session starts gets its own record: a nested shell, a job, a
  process-substitution producer (`SessionDirectory.StandIn` / `Stand` / `StandForChild`). Every command that takes a
  path has a case with a relative name in such a folder, and a new one needs one (`RelativeNameTableTests`).
  A command that hands a relative name to .NET as it is fails its case too: the process stands in another folder there.
- The record ends when the location moves again (`Set-Location`, `Push-Location dir`, `Pop-Location`; seen through
  `LocationChangedAction`, a handler already there keeps running): the shell is then where PowerShell was sent, also when
  that is the folder the location never left. The end of a subshell puts its parent's record back.
- Off Windows a name with a colon and no such PowerShell drive (`a:b`) is a file in the session's folder, also when a
  command is called directly. In transpiled bash every name with a colon is one (next section).
- PowerShell starts a program in its own location, and looks `./prog` up there. After such a `cd`, ps-bash starts the
  session's programs itself, and `ProgramPaths` finds a program named by its path.
- `pushd` from such a folder is refused, status 1: the directory stack is PowerShell's and would hold the folder before.
  `pushd` into one works.
- On Windows `\` is a separator and every one of these returns the provider's own answer.
- Oracle: `RuntimeCommandParityDifferentialTests.BackslashInAFileName_*`. Cmdlets: `BackslashFileNameTests`.

### A session whose folder disappears

It stays there, as in bash: its relative names fail, `pwd` prints the folder, `cd` with a full path or `..` leaves it. The rules
are `Cmdlets/SessionDirectory.cs`'s; the other choices all put the session's work into another folder.

- The end of a scope (`( )`, `$( )`, `{ } | cmd`, `env -C`, `find -execdir`) gives the parent its folder back, there or
  not. `Set-Location` refuses a folder that is gone, and the session stayed where the scope had gone.
- `cd` into a folder that disappears while it moves, or that PowerShell may not read, is in that folder with status 0, as in bash:
  the process entered it. The location stayed in the folder before, and the next relative name was looked up there.
- A job or a nested shell started there stands there too.
- A program starts in the session's folder or not at all (status 126, `the current folder is gone: ...`): the process's own folder can
  be another session's. Only where the process is shown to stand in that same removed folder does the program inherit it: no name is
  found there, and `..` is the session's. Another removed folder will not do: `../f` from there is a file beside that one. Linux
  shows it (`/proc/self/cwd`); elsewhere the program is refused. A ps-bash started as a process of its own is always refused, before it starts
  (`SessionDirectory.ForPsBash`): it is told its folder by name, and what it did not run must not count as run. One rule for all that start a program (`SessionDirectory.StartIn`):
  PowerShell, `bash`, awk, `sed e`, `less`, `nohup`, `psgit`, `psav` and the full-screen views. awk and sed end there.
- A folder that comes back under the same path is the session's again.

Model: `models/races/session-folder.kdl` (`statewalk check`), its states in `models/races/session-folder.md`, with variants in
`models/races/unprotected/` that lack one rule each and break (`models/races/expect-violations.sh`). Tests: `SessionFolderGoneTests`, and
`SessionFolderModelTests`, which runs the model's scenarios. What removes a folder there runs on GitHub's machines only. The differences from
bash are in [intentional-differences.md](intentional-differences.md).

### A `~` or a drive name that reaches a command is text

In bash the shell expands `~`, and only an unquoted one, so a command gets either the directory or a file name that begins
with `~`. PowerShell's provider expands a leading `~` itself, and reads what stands before a `:` as a drive or a provider.
`cat '~/x'` read the file in the home directory, `cat Temp:x` read `/tmp/x`, and `FileSystem::f` was `f`.

| Operand | bash | Transpiled bash (the host, a job, a nested shell) | Direct call from PowerShell |
|---|---|---|---|
| `'~/x'`, `"$t"` with t=`~/x` | the file `~/x` here | the same | the home directory's `x` |
| `Temp:x`, `Env:PATH`, `FileSystem::f` | a file of that name | the same | PowerShell's drive or provider |
| `C:/x`, `C:\x` on Windows | the drive | the drive | the drive |
| a new file `Temp:x`, `f.txt:s` on Windows | not compared | refused, status 1 | refused, status 1 |

Windows keeps the `:` in a name for hidden streams: written to, `Temp:x` is an empty file `Temp` whose text nothing shows. A command
that would create or write such a name says `Invalid argument (a file name cannot hold ':' on Windows)`
(`FileSystemHelpers.SlashedNameErrno`, the check before a name is created). A letter alone is a drive: `a:b` is `b` on drive `a:`.
Reading a stream that exists (`cat f.txt:Zone.Identifier`) still works.

`ProviderPaths.Unresolved` decides, and `$global:__BashOperandsExpanded` tells the two kinds of caller apart: it is the switch
that also stops a command from expanding `*` itself ("Pathname expansion" in [emitter-strategy.md](emitter-strategy.md)). A host
that runs transpiled bash in a runspace of its own has to set it there. The characters pass through the provider the way `\` does.
Tests: `LiteralOperandTests` (Cmdlets), `QuotedPartsAreTextTests` (Differential).

### Canonical names (one walk)

`readlink -f/-e/-m`, plain `readlink` and `realpath` resolve names through `Cmdlets/CanonicalPath.cs`, a port of
gnulib `canonicalize_filename_mode`: one component at a time from the root, each symbolic link followed where it is
met (so `dl/..` is the parent of the link's target), the existence rule per mode (Existing / AllButLast / Missing),
gnulib's `/`, `/.`, `/..` directory checks, ENOTDIR for a name under a file, and its loop rule (after 20 links, the
first repeated link). The walk is pure over a probe, so it is unit-tested on a fake tree (`CanonicalPathTests`).
Never canonicalize with `Resolve-Path` / `GetUnresolvedProviderPathFromPSPath`: they fold `..` by text, follow no
link and glob `[`/`*`. A diagnostic names the operand as typed, GNU-quoted (`Cmdlets/GnuQuote.cs`: `''`, `'a b'`,
`"it's"`; a Windows drive colon does not force quoting).

### A trailing slash names a directory (one answer)

A name ending in `/` resolves only to a directory (POSIX); Windows and .NET drop the slash, so `ln a eight/` made a
file `eight` and `install a thirteen/` a directory. Its parent is `FileSystemHelpers.ParentDirectory` (`two/` is in
`.`), and before an entry is created from it, `FileSystemHelpers.SlashedNameErrno(path, NameUse)` gives the failing
system call's errno: open-for-write (redirect, tee, `sort -o`, uniq OUTPUT, `exec N<>`, `tar cf`) is always
"Is a directory" (`ThrowIfNotWritableName`, called by `RedirectFileWriter.OpenFile`); stat (cp, mv, install,
touch, flock) "Not a directory" for an existing file, else ENOENT (a directory source may still become `n/`:
`cp -r d n/`, `mv d n/`); link/symlink "File exists" for an existing name, else ENOENT. Guard
`TrailingSlashOperandGuardTests` (every source that creates by name consults it or says why its names cannot end in
`/`); oracle `RuntimeCommandParityDifferentialTests.TrailingSlashOperand_*`.

## Device names

**A `/dev/*` device name is not a path and never reaches the filesystem.** Windows has no `/dev`: a name
handed to a file API becomes `C:\dev\stdout`, which is "No such file or directory" on most machines and,
on a machine that happens to have a `C:\dev` directory, a junk file with the command's output silently
missing. On Linux the stream names exist but name the *host* process's descriptors, not the command's.

One primitive: `PsBash.Core.DevicePath.Classify(path[, out fd])` (`src/PsBash.Transpiler/DevicePath.cs`)
returns a `DeviceKind`. No other product code holds a device-name literal (`DevicePathGuardTests`,
Core.Tests; its allow-list names the shell-script texts that are not device tests).

| Name | Kind | Read | Write |
|---|---|---|---|
| `/dev/null` (Windows: also `NUL`) | `Null` | empty | discarded |
| `/dev/stdin`, `/dev/fd/0` | `Stdin` | the command's stdin | "Permission denied" |
| `/dev/stdout`, `/dev/fd/1` | `Stdout` | — | the command's stdout, as `>&1` |
| `/dev/stderr`, `/dev/fd/2` | `Stderr` | — | the command's stderr, as `>&2` |
| `/dev/fd/N` (N ≥ 3) | `Fd` | the rest of descriptor N | descriptor N of `BashFdTable` |
| `/dev/full` | `Full` | NUL bytes | every write fails "No space left on device" |
| `/dev/zero` | `Zero` | endless NUL bytes | discarded |
| `/dev/random`, `/dev/urandom` | `Random` | endless random bytes | discarded |
| `/dev/tty` | `Tty` | the console (`CONIN$`) | the console (`CONOUT$`); "No such device or address" without one |

Rules:

- **Spellings.** The bash name, and on Windows what a path mapper turns it into before a site sees it:
  drive-rooted (`C:\dev\stdout`, `C:/dev/stdout`: `GetUnresolvedProviderPathFromPSPath`, `Path.GetFullPath`),
  UNC-rooted (`\\server\share\dev\stdout`), any letter case. A relative `dev/stdout` or `C:\work\dev\zero`
  is an ordinary file. A device name wins over a real file of that name directly under a drive's `dev`
  directory (after mapping the two cannot be told apart).
- **`source` / `.`** classify the name first (`InvokeBashSourceCommand`). A `Stdin` device runs the shell's stdin
  (`TakeStdinText`). Any other device (`/dev/fd/N`, a process substitution, `/dev/null`) is read through
  `BashFileSystem`, never resolved as a path. The oracle is `ShellLanguageGapDifferentialTests.Source_FromDevicesAndStdin`.
- **Inbound mapper.** `FileSystemHelpers.ProviderPath` returns a device name as written; it is never
  resolved against the current drive or PSDrive.
- **Choke points classify for themselves**, so a site that forgets cannot create a file:
  `RedirectFileWriter.OpenFile` / `OpenText` (every streaming write: redirect, `tee`, awk `print > f`,
  find `-fprint`, sed `w`, `sort -o`, uniq OUTPUT, `exec N> f`) and `BashFileSystem.OpenRead` (every read)
  open `DeviceStreams`, not a `FileStream`. `/dev/stdout` and `/dev/stderr` need the running cmdlet
  (the `owner` argument); without one the open throws `DeviceStreamException` (an `IOException`: the site
  reports a failed open, nothing is created). Guard: `DeviceChokePointTests` (Cmdlets.Tests) runs the
  cmdlets on a PSDrive rooted in a temp directory, with and without a `dev` folder holding files named
  like the devices, and asserts nothing in it is created, read or changed.
- **Stream names are dups.** `exec 3>/dev/stdout`, `{v}>/dev/stderr`, `exec 3>/dev/fd/7` are
  `exec 3>&1`, `{v}>&2`, `exec 3>&7` (`BashFdTable.Open`): a later `>&3` writes the stdout of the command
  that writes, so an enclosing pipe or redirect applies.
- **A descriptor's writes are in the file when the command ends.** Every writer to a table descriptor
  (`>&N` = `Write-BashFd`, `/dev/fd/N`) calls `BashFdTable.Flush(N)` at its end, as bash's write(2)s are
  there at once: a burst (`exec 3>f; seq 1 1000 >&3`) used to sit in the writer's buffer until the idle
  timer, and a program run next (`stat -c %s f`) saw a short file. Guards:
  `DeviceChokePointTests.FdTable_ABurstOfWrites_*`, `ByteFilterStreamingDifferentialTests.ExecFd_*`.
- **stdin is the cmdlet's pipeline input**, read by the cmdlet, not opened: a cmdlet treats the operand
  through `FileSystemHelpers.IsStdinOperand` (`-`, `/dev/stdin`, `/dev/fd/0`); the parser drops a literal
  `cmd < /dev/stdin` (`BashParser.AddRedirect`: the command keeps its pipe) and the emitter feeds a command
  with such an operand (`StdinReaders.ShouldFeed`). `BashFileSystem.OpenRead` refuses the name.
- **A name known only at run time** (`done < "${1:-/dev/stdin}"`, `cat "$f"`), or a quoted `"/dev/stdin"`, is the
  stdin around the command, never opened. A compound opens its scope with `New-BashFileStdin`, which returns
  nothing for the name, so the enclosing stdin stays and what the body leaves unread is there for the next
  command (`PsBuild.FileStdinScopeBody`). `Invoke-BashCat` with no pipeline reads the shared stdin. The
  emitter asks `MayNameStdin` which words can be the name (`emitter-strategy.md` "Stage stdin", rule 4).
- **Off Windows** the real `/dev/null|zero|full|urandom|tty` are opened (`DevicePath.NativeDevice`), as
  bash opens them; the stream kinds are virtual on every OS.
- **Tests / stat.** `[ -e /dev/stdout ]`, `[ -c /dev/null ]`, `-r`, `-w` answer from the kind
  (`InvokeBashTestCommand`), with no filesystem lookup; `/dev/fd/N` exists while N is open.

Differences that remain (none of them touches the filesystem under a device name through a choke point;
oracle: `DeviceNameDifferentialTests`):

- `/dev/stdin` / `/dev/fd/0` as a file OPERAND is read only by `cat` and awk's `getline < "/dev/stdin"`.
  `head`, `tail`, `sort`, `uniq`, `grep`, `sed`, `cut`, `wc`, `tac`, `nl`, `paste`, `rev`, `base64`,
  `md5sum`, `cp`, `source` and awk's file operand report that it cannot be opened (use `-` or a pipe).
  `$(< /dev/stdin)`, unquoted, is empty: the parser drops the redirect and no command is left to read.
- `cp`, `touch`, `stat` and `source` do not accept a device operand (`cp f /dev/null`, `source /dev/null`);
  they stat the name as a path and report "No such file or directory". `dd` is not a ps-bash command.
- A file test whose operand is not a literal (`d=/dev/null; [ -e "$d" ]`) is lowered to `Test-Path` and is
  false; `test -e "$d"` and the literal `[ -e /dev/null ]` are answered from the device.
- A descriptor duplicated from stderr (`exec 3>/dev/stderr`, as `exec 3>&2`) writes the shell's stderr
  directly: an enclosing `2>&1 |` or `2> f` on a compound command does not capture `>&3`.
- An endless device read by a whole-input command (`sort /dev/zero`) never ends, as in bash. The byte
  filters `base64` and `od` stream (runtime-functions.md "Byte filters stream"): `od -v /dev/zero | head -1`
  and `od -N 4 /dev/zero` end, as GNU's do.
- `ls -l /dev/null` shows fixed mode bits; `/dev/tcp`, `/dev/udp` and `/dev/pts/*` are not devices here.

## PATH

`PATH` keeps the Windows form (`;` separators, native entries) and is not rewritten for display:

- Native programs inherit `PATH` and need `;`. A `:`-separated copy would collide with the drive colon
  (`C:/bin:C:/x` is ambiguous), so a two-way mapping is lossy.
- A script that writes `PATH=dir:$PATH` already works: the emitter normalizes the written value to `;`
  (`PsBuild.NormalizePathVariable`). Lookups (`type`, `command -v`, `which`) print each hit as
  `ToShell(entry)/file`.
- What stays different: a script that splits `$PATH` on `:` (`IFS=:; for d in $PATH`) sees Windows
  entries. Recommended follow-up, if needed: an opt-in that presents `PATH` as `C:/a;C:/b` (forward
  slashes, still `;`), which is lossless; not `:`.

## Differences that remain

- Off Windows, `cd` into a directory whose name holds `\` changes the process directory but not PowerShell's location
  (`Set-Location` folds the name). A redirect there writes into the right directory, but a cmdlet that resolves a
  relative operand (`cat f`, `ls`) still reads from the previous one.
- `/` is `C:/`, `/tmp` is the caller's temporary folder: an absolute path a script prints starts with a drive letter, not `/`.
  Spec cases that compare an absolute path with a Linux literal carry `## XFAIL ps-bash platform-windows-paths`.
- A path a native program prints (`git rev-parse --show-toplevel`, `cmd /c cd`) is that program's output and
  is not rewritten.
