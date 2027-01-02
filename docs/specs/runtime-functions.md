# Runtime Functions Specification

This document describes the PowerShell runtime module (`PsBash.psm1`) that provides
Unix command emulation for the ps-bash transpiler.

This spec is split across three files:

- **runtime-functions.md** (this file) — runtime architecture, the BashObject model, arg-parsing patterns, escape handling, temp-file strategy, and how to add a new command.
- **[runtime-command-reference.md](./runtime-command-reference.md)** — the per-command flag / arg-parsing lookup table.
- **[runtime-migrated-cmdlets.md](./runtime-migrated-cmdlets.md)** — the REFACTOR-2 binary-cmdlet migration history.

## Architecture

The psm1 module is loaded into the `ps-bash-host` runspace managed by `SdkWorker`.
Bash commands transpiled by `PsEmitter` into PowerShell are evaluated via
`Invoke-Expression` inside this worker. The module provides `Invoke-Bash*`
functions that emulate Unix commands, and registers global aliases (e.g. `ls` ->
`Invoke-BashLs`) so transpiled code reads naturally.

Key layers:

1. **PsEmitter** (C#) -- transpiles bash AST nodes into PowerShell expressions.
2. **SdkWorker** (C#) -- owns the PowerShell runspace, imports the module, and
   evaluates transpiled expressions on behalf of the host server.
3. **PsBash.Cmdlets.dll** (C#) -- **where the commands now live**: ~100 binary
   `Invoke-Bash*` cmdlets, the compiled line-stream cores behind the fused lane,
   `Format-Styled` / `Show-Styled`, and the shared `BashRuntime` helpers.
4. **PsBash.psm1** (PowerShell) -- what did **not** migrate: the BashObject model,
   escape handling, glob expansion, tab-completion registration, the jq/YAML engines,
   `ls` formatting, the `browse` adapter registry, and the job-control commands.

### Where a command actually lives (REFACTOR-2 is essentially complete)

The psm1 is no longer the bulk of the runtime. Of its top-level functions, only
**five** are leaf `Invoke-Bash*` commands (job control) plus two thin PROXIES (below);
every other emulated command is a binary cmdlet in `PsBash.Cmdlets.dll`.

| Still a psm1 function | Why it did not migrate |
|---|---|
| `Invoke-BashWait`, `Invoke-BashJobs`, `Invoke-BashFg`, `Invoke-BashBg` | Job control owns the `$script:` job table that a stateless cmdlet cannot hold (job runspaces: `PsBash.Cmdlets.BashJobRunspaces`, background-jobs.md §12.5). The `&` launcher `Invoke-BashBackground` is a cmdlet (`InvokeBashBackgroundCommand`): the module hands it the table (`BashBgJobTable`) at load, so a launch runs no script (§12.5 cause 8). |
| `Invoke-BashSed`, `Invoke-BashGrep` | **Proxies, not the implementations.** `InvokeBashSedCommand` / `InvokeBashGrepCommand` are the real commands and parse their own argv with the shared ordered parser. The psm1 functions exist only for DIRECT PowerShell calls: the binder rejects a repeated value parameter (`-e A -e B`) and captures colliding bundles (`-ve`) *before* the cmdlet body runs, so each proxy (via `ConvertTo-BashLiteralArgs`) re-delivers every argument as a LITERAL string — splatting a string array never recreates parameter tokens (only a splatted `$args` does) — and the whole argv lands, in order, in the cmdlet's `Arguments`. A PowerShell comma-list after `-e`/`--regexp` (`-e a,b`) becomes repeated `-e`. **No flag is interpreted in the proxy** (the old ones split `-ftemplate.txt` at its `e` and read `grep -- -e f` as an option). They have no `[CmdletBinding()]` on purpose — common parameters would prefix-match `-e`. They STREAM (begin/process/end around a steppable pipeline of the real cmdlet; see "Memory / streaming") and the host drops them after loading the psm1. |

A handful of cmdlets still call **back into** psm1 helpers via parameter-bound
`InvokeScript` (`jq`/`yq` reuse the psm1 jq filter + YAML engines; `alias`/`trap` reach
`$script:`-scoped state; `browse` uses the psm1 adapter registry). Those are delegation
seams, not psm1 implementations of the command.

Consequence for the tables that follow: **every row in
[runtime-command-reference.md](./runtime-command-reference.md) is a binary cmdlet
unless the row says otherwise.** An "Arg Parsing" cell reading `Manual loop` /
`Positional` describes the *strategy* inside the cmdlet, not a psm1 function.

### Alias Architecture (Two-Tier)

`alias`/`unalias` have different implementations depending on the execution context:

- **Module mode** (`Import-Module PsBash`): `Invoke-BashAlias` stores alias definitions
  in `$script:BashUserAliases` and creates dynamic PowerShell functions via
  `Set-Item -Path "Function:\$name"`. Simple aliases like `alias ll='ls -la'` work
  because the generated function body (`ls -la $args`) calls the module's own aliases.
  Complex bash syntax (pipes, redirections) in alias values will not work.
- **Shell mode** (`ps-bash` interactive): alias management is handled entirely in C#
  by `InteractiveShell`. The shell maintains an alias dictionary, intercepts
  `alias`/`unalias` commands before transpilation, and expands the first word of each
  input line against the dictionary. Full bash syntax in alias values is supported
  because expansion happens before the transpiler sees the input.

## BashObject Model

All command output flows through a uniform object model so that pipeline composition
works correctly.

### Core Properties

Every output object carries a `BashText` property containing the string representation
that downstream commands consume. Objects have `PSTypeName = 'PsBash.TextOutput'`
(or a command-specific type like `PsBash.CatLine`, `PsBash.WcResult`).

### Key Functions

| Function | Purpose |
|---|---|
| `Emit-BashLine -Text $s` | **Primary output function.** Splits text on `\n` and emits one `BashObject` per line. Matches bash semantics where `\n` is a record boundary. Use for stdout-like text output (printf, echo -e, heredocs). |
| `New-BashObject -BashText $s` | Creates a single `PSCustomObject` with `BashText`. Does NOT split. Use for typed/structured objects (LsEntry, CatLine, PsEntry) that are inherently single-line. |
| `Set-BashDisplayProperty $obj` | Adds a `ToString()` ScriptMethod returning `$this.BashText` |
| `Get-BashText -InputObject $obj` | Extracts the string from any pipeline object: returns `.BashText` if present, otherwise stringifies via `"$obj"` |

### Shared C# Helpers (REFACTOR-2 Phase 2)

The arg-parsing and BashObject helpers every leaf `Invoke-Bash*` function
depends on are implemented as AOT-safe static methods on
`PsBash.Cmdlets.BashRuntime` (`src/PsBash.Cmdlets/BashRuntime.cs` and its parts `BashRuntime.*.cs`). A migrated
binary cmdlet calls them directly with no C#→PowerShell callback. The psm1
functions `New-BashObject`, `Emit-BashLine`, `Set-BashDisplayProperty`,
`Get-BashText`, `ConvertFrom-BashArgs`, `New-FlagDefs`, and
`Expand-EscapeSequences` are now thin wrappers that delegate to
`BashRuntime`, so the script-callable surface is unchanged and the
differential suite proves the C# implementations against the live runtime.
`Write-BashError` and `Resolve-BashGlob` remain pure psm1 functions: both need
runspace/script scope (`$script:BashErrorMode`, the PowerShell path provider)
that a plain static helper cannot reach — only `BashRuntime.FormatBashError`
(the runspace-free message-formatting piece) is shared.

**Binary cmdlets do not call `Write-BashError`.** They report through
`FileSystemHelpers.WriteBashError`, which emits exactly ONE `ErrorRecord` on the
cmdlet's error stream (and sets `$LASTEXITCODE`). PowerShell redirection then
decides its fate — `2>/dev/null` discards it, `2>&1` merges it into stdout as its
one-line message — and the host (`SdkWorker`) streams the surviving records to
stderr **inline, in order with the surrounding stdout** (via `Streams.Error`
`DataAdded`), not after the run. Calling `Write-BashError` as well used to print
every diagnostic twice (its Bash-mode copy then went through `$Host.UI.WriteErrorLine`,
immune to `2>/dev/null`; it is an ErrorRecord now, like `>&2` output). `Write-BashError` remains only for the
psm1 helpers (`Get-BashItem`, `Read-BashFile*`) and the job-control functions.

**A pipeline's status is its last status-setting stage's, whenever each stage finishes.** PowerShell runs every
stage's BeginProcessing before the first record and each stage's EndProcessing in order, so a status a later stage
set early (`echo x | grep --bogus`: grep's usage error, found while parsing) was overwritten by the stage ahead of it
(echo sets 0 as it runs): the pipeline came out 0, GNU 2. Every cmdlet derives from `BashCmdlet`, sets its status only
through `FileSystemHelpers.SetLastExitCode` (which records it on the instance), and a stage after the first re-asserts
that status in `Dispose`, which the engine calls after every EndProcessing in ascending pipeline position, so the last
stage that set a status wins. A stage that set none (a redirection, a capture) leaves it. Guard
`BashCmdletBaseGuardTests`; behavior `PipelineLastStageStatusTests.Status_OfALaterStage_SurvivesTheStagesAheadOfIt`.
The re-assert undoes only an overwrite by a stage AHEAD: the last stage always re-asserts; a stage before it only
when the last cmdlet that set a status is a stage ahead of it in the same pipeline and the status is still that
cmdlet's. A status set later by a program, the command-not-found handler or a cmdlet nested in a later stage stands
(`echo x | grep zzz | nosuchcmd` is 127). So a cmdlet's own status is its final one: a cmdlet that runs another
command (`command`, `env`, `flock`) takes its status with `FileSystemHelpers.AdoptLastExitCode`, and pipefail's stage
wrapper records the stage's status as its own. Behavior `PipelineLastStageStatusTests.Status_OfALaterStage_IsNotUndone`.
INVARIANT: a runtime stage that is part of the command ahead of it (`Invoke-BashRedirect`, `Invoke-BashKeepStderr`:
`IStatusTransparentStage`) is not a stage: the stage before it re-asserts as the LAST stage, over a program, subshell
or `false` ahead too (`./five | grep --bogus > out` is 2; it was 5). The stages after are read with
`StderrMerge.NextStage`; unreadable = the cmdlet-ahead rule. A redirect that fails sets 1 and, later, wins. Behavior
`PipelineLastStageStatusTests.Status_OfALastStage_WithARedirect_BeatsTheStagesAhead`.

**Diagnostics name operands as typed.** GNU quotes the argv element, never the resolved full path
(`cat: nosuchfile: No such file or directory`). Every diagnostic goes through
`FileSystemHelpers.WriteStderr`, which calls `OperandDisplay.Rewrite`: an operand resolved through
`FileSystemHelpers.ProviderPath` (and so `ResolveOperandPaths` / `ResolveOperands`, which use it) was
remembered (resolved path -> text as typed, so `./x` stays `./x` and `"$PWD/x"` stays the full path),
and any other path below the working directory loses the directory prefix (relative, forward slashes).
`ProviderPath` normalizes the operand itself and records the text it is GIVEN, so a caller passes the
operand as typed, never `NormalizeOperandPath(x)` (guard `OperandDisplayGuardTests`; behavior against
bash: `OperandDisplayDifferentialTests`). A reader therefore just formats `{cmd}: {path}: {strerror}` with
whatever path it holds; the wording is per tool (head/tail `cannot open 'x' for reading`, tac `failed
to open`, sed `can't read x`, rev `cannot open x`, strings `'x': No such file`, awk gawk-style
`fatal: cannot open file \`x' for reading`, gzip -d names `x.gz`). The strerror text comes from
`FileSystemHelpers.ReadErrorMessage` (also maps Windows' invalid-name error for an unmatched `*`/`?`
to "No such file or directory"). Where GNU names the file with `quotef` (`OperandDisplay.QuotesNames`: cat, wc,
sort, md5sum, ...), `Rewrite` also quotes a name the shell would need quoted, and the empty name
(`cat: '*.zz': ...`, `cat: '': ...`); grep, sed and gzip print it bare, as GNU does. Tests:
`ReaderOperandDisplayTests` (table over the commands, GNU 9.4 oracle).

**One file, two spellings.** The table maps a resolved path to ONE typed name, the latest remembered, so a name
recovered from a path is wrong when two operands name one file (`wc ./f f`). A cmdlet therefore names its operands
from what it resolved them into: `FileSystemHelpers.OperandPath(Path, Display)` from `ResolveOperands` /
`ResolveReaderOperands` (`-` = the pipeline, for head/tail/wc/cat/strings/comm). Output it builds itself (headers,
wc's name column, a message it formats) uses `Display`; a cmdlet that resolves all operands BEFORE using them calls
`operand.Claim(this)` at each one's turn so messages formatted from the path deeper down name it right;
`ClaimedReaderPaths` is the lazy form for cmdlets that need only paths. No cmdlet keeps a private glob slice
(guard `OperandDisplayGuardTests.CmdletOperands_ResolveThroughTheSharedResolver_WhichKeepsTheTypedName`; behavior:
`OperandDisplayDifferentialTests.SameFileNamedTwice_EachOperandKeepsItsSpelling`). Operands are read in argv order:
`cat f -` writes f before the pipeline (cat streams the pipeline only when it is read first).
### Migrated Binary Cmdlets

Leaf `Invoke-Bash*` commands are progressively migrated from psm1 functions to
binary cmdlets in `PsBash.Cmdlets.dll`. The full per-command migration table
(phase, flag surface, colliding-flag handling, security probes) and the
awk / jq / find / echo / ls / sed migration decisions are in
**[Migrated Binary Cmdlets](./runtime-migrated-cmdlets.md)**.

### Output Strategy

```
Source produces text with \n  →  Emit-BashLine  →  one BashObject per line in pipeline
Source produces typed object  →  New-BashObject  →  one typed object in pipeline
Filter receives items        →  pass the original objects through (preserves type)
Transformer receives items   →  fresh text objects (BashRuntime.TextRecord)
```

### Example

```powershell
# Text output — use Emit-BashLine (splits on \n)
Emit-BashLine -Text "line1`nline2`n"
# Emits TWO objects: BashText="line1\n" and BashText="line2\n"

# Typed output — use New-BashObject (single object)
$obj = New-BashObject -BashText "hello world`n"
# Emits ONE object with BashText="hello world\n"
```

## Pipeline record kinds (filters vs transformers)

**Producers keep their typed objects** (`ls` -> `PsBash.LsEntry`, `find`, `ps`, `stat`, `du`,
`date`, `ping`, ...). What a **consumer** emits depends on what it does to a line. The rule is
about identity, not about "text vs objects":

| Kind | Definition | Emits | Commands |
|---|---|---|---|
| **Filter** | every output line IS one of its input lines (selected, reordered, deduplicated, passed as-is) | the **original upstream object** | `grep` (plain match), `rg` (plain), `head`/`tail` (`-n`), `sort`, `uniq` (plain, `-d`, `-u`, `-D` — each run member is emitted as its own original object), `tac`, `shuf`, `cat` (no flags), `tee`, `less`, `more` |
| **Transformer** | the line's text changes | a **fresh text record** (`BashRuntime.TextRecord`: a bare string, or a `NoTrailingNewline` object), never the upstream object, whose type no longer describes the text | `sed`, `tr`, `cut`, `awk`, `rev`, `nl`, `fold`, `expand`, `unexpand`, `paste`, `join`, `comm`, `strings`, `base64`, `grep -o/-n/-H/context`, `uniq -c`, `cat -n/-b/-E/-T`, `head -c`/`tail -c` |

`ls | grep .txt` therefore still yields `PsBash.LsEntry`; `ls | cut -c1-3` yields plain text. A
mode of a filter command that rewrites the line (`grep -n`, `cat -n`, `uniq -c`) is a
transformer for that invocation. Only a command that operates on the object itself (mutates file
attributes, say) may pass a *modified* object on; none of the bash commands do.

Sources emit one object per line via `Emit-BashLine`; `printf` is the exception and emits ONE
multi-line object. A consumer that receives a multi-line BashText item splits **that item** into
text lines and passes single-line items through unchanged (never flatten the whole input: that
destroys the typed objects of a filter).

### Partial lines: records are not lines

A record that ends mid-line (`IsUnterminated`: `printf a`, `echo -n`, a file without a final newline)
is NOT a line to a command that reads lines: bash's reader sees bytes, so `{ printf a; printf 'b\n'; }
| sed s/x/y/` reads one line `ab`, and `for i in 1 2 3; do printf '%s,' $i; done | wc -l` style loops
build ONE line. Every line consumer feeds each `InputObject` through ONE primitive,
`Cmdlets/LineAssembler.cs`: `Feed` returns the record to process now (the same object when it completes
nothing pending, so a filter still passes the upstream object; a fresh `TextRecord` when it joins
pieces; nothing while the line is open), and `EndProcessing` first processes `Flush()`, the stream's
unterminated last line. Its `Terminator` is `\0` under `-z` (a record ends at NUL; `echo b` is the bytes
`b\n`, part of the next NUL record), and `PassThrough` is set in a byte mode (`head -c`, `tail -c`:
holding a piece would never end on `yes | tr '\n' x | head -c 5`). A mode must be known before the
first `Feed` (`head`/`uniq` parse in `ProcessRecord` before feeding). Byte consumers (`cat`, `tr`, `od`,
`wc`, `base64`, `tee`, checksums) and whole-stream readers (`diff`, `jq`, `file`) do not use it.
Guard: `LineAssemblerGuardTests` (every pipeline cmdlet assembles or is listed with its reason);
oracle: `LineAssemblyDifferentialTests`. REGRESSION: 25 commands took each record as its own line(s).

**A record → its bytes: ONE rule.** INVARIANT: a plain record is its text PLUS the boundary newline,
always, even when the text already ends in `\n`; an exact-bytes record (`NoTrailingNewline`: `printf`,
`echo -n`) is its text. The rule is `PsBash.Core.StdoutRecord.Bytes` (Transpiler, SMA-free); the host
renderer (`SdkWorker.GetOutputText`) calls it directly, and every cmdlet-side reader goes through
`BashRuntime.RecordBytes(item)` / `IsExactBytes(item)` (redirect, tee, `ConvertTo-BashCapture`, `od`/byte
streams, `tail -c`, `tr`, `timeout`, native stdin, `bash` stdin, `mapfile`, `exec {fd}>`, the fused-lane
render, job output, `source <(…)`, psm1 stderr). bash agrees: `jq -r '"a\n"'`, `basename $'a\n'` and
`echo $'a\n'` write `a\n\n` to the screen, a pipe, a file and `$(…)` alike. REGRESSION: the renderer used
this rule but the readers gave such a text no boundary, so those printed two lines on screen and one in
`| cat`, `> f`, `$(…)`, `>&2`; `{ read -n 1; cat; }` printed a blank line (`PushFront` pushed a bare `bc\n`);
`source <(printf 'echo a'; printf 'b\n')` ran `echo a` and `b` (bash `echo ab`), and the sourced commands'
stdout was dropped (`source <(echo 'echo hi')` printed nothing). Guard:
`RecordBytesGuardTests` (no read of the `NoTrailingNewline` property and no `EndsWith('\n')` +
`IsUnterminated(` rule outside the primitive in PsBash.Cmdlets, PsBash.Host, the psm1); oracle
`RecordBytesDifferentialTests`. Known gaps (concurrent owners): `wc` (allow-listed as pending), awk's
`SplitRecords`, `SharedStdin.TryDequeueLine`/`TryDequeueRecord`, and the `while read` gate
(`InvokeBashPipeGateCommand`) still take a plain record's final `\n` as its own terminator.

**A record → its lines: ONE splitter.** The lines of a record are the lines of its bytes: drop the
bytes' final `\n` (if any), then split on `\n`. So a plain record `"a"` is one line, a plain `"a\n"` is
`a` and `""`, an exact `printf 'a\n\n'` is `a` and `""`, an exact `printf ''` is no line, and only the last
line of an `IsUnterminated` record lacks its newline. The primitives are `BashRuntime.SplitBytes(bytes,
out unterminated)` and `SplitRecord(item, out unterminated)` (`RecordLines` and the fused lane's
`LineStreamRecord.SubLines` are built on them); a site that strips `\r` does so on the lines it returns.
Never `TrimEnd('\n')` record text: it eats the trailing empty lines. The producer side: a producer
holding a byte slice emits it with `BashRuntime.BytesRecord(bytes)` — a plain record (without it) for bytes
ending in ONE `\n`, exact bytes otherwise, including a final empty line (`"x\n\n"`): a producer never makes a
plain record whose text ends in `\n`, so readers not yet on `RecordBytes` agree (`tr`, the `LineAssembler` join,
`SharedStdin.PushFront`, sed's writer). Guard: `RecordSplitGuardTests` (no `TrimEnd(…'\n'…)` in
PsBash.Cmdlets outside an allow-list naming why each is not a record split); unit `RecordSplitTests`;
oracle `RecordTrailingEmptyLinesDifferentialTests`. REGRESSION: `printf 'a\n\n' | grep -c ''` was 1 (bash
2) in grep, sed, cat, nl, cut, rev, tac, sort, uniq, head, tail, shuf, column, rg, fold, expand, comm,
paste, tr.

**sed: the missing newline belongs to a buffer.** INVARIANT (GNU `chomped` / `output_missing_newline`):
an input line without a newline leaves its buffer unterminated; `N`/`n` take the new line's state,
`h`/`H` copy the pattern space's into the hold space, `g`/`G` copy the hold space's into the pattern
space, `x` swaps them (the hold space starts terminated). Only a write of a buffer (`p`, `P` without an
embedded newline, `w`, `W`, `s///p`, `s///w`, the autoprint) leaves the newline out, and the NEXT write to
that output (stdout, or each `w` file on its own) supplies it first. What sed makes itself (`=`, `l`, `F`,
`i`, `a`, `c`) always ends in a newline; `r`/`R`/`e COMMAND` copy bytes verbatim (owed newline before,
none owed after). `q` settles stdout's owed newline (even under `-n`) and autoprints WITH a newline
(`printf 'a\nb' | sed '$q'` is `a\nb\n`); `Q` does neither. A `D` restart writes its pass's `i`/`p`/`P`/`=`
output at once and keeps its appends for the cycle's real end (`sed 'N;P;D'` printed only the last line).
Known gap: `w /dev/stdout` shares stdout's owed newline here; GNU keeps one per output (`a\nbb`). Engine: `SedEnd` (`Newline`/`Owed`/`Bare`) on every output record (`SedEngine`); the
cmdlet's `RecordSink` applies it. With several files a file's last line without a newline is fed as such
(`sed -n 2p f f` of `f`=`r1\nr2` prints `r2` with none). REGRESSION: the sink gave the LAST output record
the input's terminator state, so `printf 'a\nb' | sed -n '$='` printed `2` with no newline (GNU `2\n`),
and `$a`/`$i`/`$c`/`$l` lost theirs. Oracle: `SedMissingNewlineDifferentialTests`.

### Line terminators must survive the object choice

A record renders as `BashText` + `\n` unless it carries `NoTrailingNewline` (`printf`,
`echo -n`: the bytes are exact) — `BashRuntime.RecordBytes`, above. The one definition of "unterminated" is
`BashRuntime.IsUnterminated(item)`: flag set **and** text not already ending in `\n`
(`printf '%s\n'` embeds its terminator). A multi-line record is unterminated only on its LAST
line. GNU tools differ on the missing final newline (oracle: `printf 'b\na' | cmd | od -c`):

| Copy it through (`b\na`) | Always terminate the last line |
|---|---|
| head, tail, cat, tee, rev, tr, sed, less, more, `head -c`, `tail -c` (exact slice), `fold`, `expand`, `unexpand` | grep, sort, uniq, shuf, cut, nl, awk, `uniq -c`, `strings`, `paste`, `join`, `comm`, `column` |
| `tac` glues: `ab\n` (the unterminated record is emitted first, keeping its flag) | `base64`: bytes in = bytes out (`printf 'b\na' \| base64` is `Ygph`, not `YgphCg==`); `-w0` writes no final newline; `-d` writes the decoded bytes exactly |
| `split` writes no stdout; its LAST piece file copies the input's missing final newline (`printf 'a b\nc d' \| split -l1` leaves `xab` = `c d`) | |

Group 2 audit (oracle-checked): `column -t`, `xargs` (its own stdout; the child's objects pass through
unchanged, exactly as the child emitted them), `xan`, `yq` already terminate like GNU/jq and emit fresh
text. `jq` is a transformer: fresh text; new `-j`/`--join-output` (no newline after each result, exact
bytes), `-R`/`--raw-input` (each line a string; `-Rs` = the exact bytes as one string) and bundled
short flags (`-Rr`). `diff` tracks the unterminated last line of each file: it compares unequal to the
same text with a newline and is followed by GNU's `\ No newline at end of file` line (normal, `-u`, `-c`).

Group 3: `tail -c N FILE` now uses `ByteSliceRecords` like the pipeline form and `head -c FILE` (it
used to terminate every line: `printf 'a\nc' > f; tail -c 1 f` printed `c\n`, GNU `c`). `uniq -D` used
to print the run's FIRST line N times as fresh text; it now emits every member's original object
(differs with `-f/-s/-w`). Fused `cat FILE` needed no change: `CatFileStage` declines a file without a
final newline, so the real cmdlets run and the bytes match GNU (`cat u1 u2` concatenates raw bytes,
`cat u1 | head -n5` adds no byte); pinned by `Group3_FusedCatFile_*`.

`BashRuntime.RecordLines(item)` is the one record splitter for transformers (each line + whether
it is the unterminated last line); file readers use `BashFileSystem.ReadTextLines`
(`HasTrailingNewline`) for the same flag.

Helpers (all in `BashRuntime`, never re-derive): `IsUnterminated`, `TextRecord(text,
unterminated)` (fresh text; the last piece of a split record inherits the flag),
`PassTerminated(item)` (the original object minus a stale flag, for filters that always
terminate: `sort`/`shuf` can move a flagged record anywhere), `ByteSliceRecords(slice)`
(`head -c`/`tail -c`), `RecordStreamText(items)` (the byte stream of a record sequence). The sed
rewrite (R21, `printf 'x.y\n' | sed ...; echo Z` printing `x-yZ`) is the bug class: a flag copied
onto text that no longer means "no newline".

Tests: `PipelineRecordKindTests` (per-command bytes vs GNU, filter keeps `LsEntry`, transformer
emits text).

The fused lane (`Invoke-BashFusedPipeline`) is unaffected: it only ever carries strings (its allowlist
has no typed producer).

## Word fields (`ConvertTo-BashWords`)

Word splitting and pathname expansion of an unquoted word run at the emitter step through ONE runtime
primitive, `PsBash.Cmdlets.BashWordFields` (`src/PsBash.Cmdlets/BashWordFields.cs`). The emitter hands it the
word as ordered segments, `@(kind, value, ...)`: 1 quoted text, 2 pattern text, 3 a split value, 4 an unquoted
list, 5 a quoted list, 6 a field break, 7 quoted text with no literal character; a nested list is a group
spliced in place (null = empty group). `Expand` IFS-splits only kind 3/4 text (IFS characters are code
points), glues a quoted list's first and last elements to their neighbours, drops a field made only of empty
split text (a quoted null or literal quoted text keeps it), and gives a field a glob pattern only when it
holds an active glob character (quoted ones, extglob operators included, escaped).

Two entry points: the static `BashWordFields.Words(parts[, ifsVariable])` gives the fields, or null when a
field must be pathname-expanded; only then does `ConvertTo-BashWords -Parts` (`ConvertToBashWordsCommand.cs`)
run, which globs those fields with the `ConvertTo-BashGlob` engine (`set -f`, nullglob, failglob). `SplitNumber`
is the allocation-light path for a lone `$((...))`. `ifsVariable` / `-IfsVariable` names the variable holding
the IFS (`__psbash_ea_IFS` for the words of `IFS=: cmd $x`, parked by `BashVariableStore.Copy`). Emission and
the predicate: `emitter-strategy.md` Word expansion: one primitive. Engine tests: `Cmdlets.Tests/BashWordFieldsTests`.

## Memory / streaming

Retained memory is bounded by the working set, not the stream length, on these paths (each has a
test that asserts streaming by ORDER or a retained-count seam, not a memory number):

| Path | Bound | Test |
|---|---|---|
| Host output/error collection (`SdkWorker`) | drained by removal (`ReadAll`), so the collection holds only what arrived since the last drain; retained output = batcher (32 KB) + format buffer. `PeakRetainedOutput` is the seam | `SdkWorkerBatchingTests.OutputCollection_DoesNotRetainProcessedItems` |
| `seq` (cmdlet and fused core) | lazy `IEnumerable`; operand parsing / zero-increment errors stay eager. `seq 1 100000000 \| head -n 1` returns at once. (`-s SEP` still yields ONE joined record by definition.) | `SeqStreamingTests` |
| `> file` / `>> file` / `2> file` / `&> file` (`Invoke-BashRedirect`) | targets opened in `BeginProcessing` (truncate/append, created even when empty — superseded `>a >b` targets too — a missing directory fails before the command runs), each record written through a 64 KB-buffered stream; stderr (merged in via `2>&1`, `-ErrorPath` / `-PassErrors`) as message + LF. Matches bash ordering: `cat f > f` leaves `f` empty | `RedirectStreamingTests` |
| `tail` on a pipe | `-n +N` / `-c +N` stream (skip, then pass through); `-n N` is a lazily-grown ring of N records; `-c N` is a ring of the last >= N bytes of record text (O(N + one record)). Filters still pass original objects | `TailStreamingTests` |
| `awk` on stdin | BEGIN in `BeginProcessing`, each record fed to the machine in `ProcessRecord`, END in `EndProcessing`. **Only a program with a main-input `getline`** (plain `getline [var]`, or a literal `getline < "-"` / `"/dev/stdin"`; decided statically, `AwkProgram.UsesMainInput`) **buffers stdin** (O(input)) and runs BEGIN, the main loop and END as a pull loop in `EndProcessing`, because that getline pulls the next record from inside a rule and the cmdlet is push-driven; output stays on the cmdlet thread, no worker thread. `getline < file` and `cmd \| getline` programs keep streaming. File operands are pulled lazily through `AwkMainInput` (one file open at a time). Output redirections are bounded too: `> file` streams through a 64 KB buffer, `print \| cmd` streams live to the child's stdin (bounded pipe, no temp file), and awk's own stdout is held only while an output pipe is open, capped at 64K characters (`AwkStdout`) | `AwkStreamingTests`, `AwkGetlineTests` |

| `gzip` / `base64` / `md5sum` / `sha1sum` / `sha256sum` on stdin | each record's bytes go through `RecordByteEncoder` (the stateful `RawBytes` encoder: BashText + boundary `\n` unless unterminated, byte-identical to the old `RecordStreamText` joined string) **inside `ProcessRecord`**, straight into an `IncrementalHash` (checksums, `ChecksumStdin`), a `GZipStream` whose output is emitted as records while produced (`gzip` compress), or `Base64LineEncoder` (3-byte carry, wrapped lines emitted as they fill; `-w 0` is one unwrapped line, emitted in unterminated pieces of `Base64LineEncoder.UnwrappedPiece` (64K) characters so `base64 -w0 /dev/zero | head -c 10` ends) / `Base64StreamDecoder` (one quartet at a time through `Convert.FromBase64CharArray`, so the error rules are the framework's; leading/trailing whitespace and `-i` follow the old `Trim()` + `FromBase64String` rules). Retained: a 0-2 byte carry plus one output line (hash: nothing). It used to be records + joined string + byte copy + output string = 3-5x the input. Exceptions that stay O(input) by nature: `gzip -d`/`-t` on stdin keeps the COMPRESSED bytes (a `MemoryStream` of the real size) because inflate needs the member, then streams the inflated output; checksum CHECK mode keeps the (small) list. Behaviour change: a decode error is now reported at the bad character, so the bytes decoded before it are already written (as GNU does); it used to print nothing. | `StdinStreamingTests` (byte parity vs the joined forms at every chunking, order tests, `ChecksumStdin.Retained == 0`) |
| Byte filters stream: `base64 FILE` / `base64 -d FILE` / `od FILE...` / `od` on stdin | **A byte filter never reads a file operand whole**: it reads through `ByteFilterStreaming.Pump` (48 KB chunks, stops on `Stopping` and on the filter's own `done`, e.g. `od -N`) into an incremental formatter (`Base64LineEncoder`, `Base64StreamDecoder` -> `ByteRecordEmitter`, `OdLineWriter`) that writes output as it fills, so a downstream `head` stops it and an endless device ends: `base64 /dev/urandom \| head -c 32`, `od -v /dev/zero \| head -1`, `cat /dev/zero \| od -v \| head -1`. Retained: one od input line plus the last printed line (for `*` folding), a base64 carry plus one line. **od never holds stdin, in any operand order**: the files before the first `-` (`od f -`) are dumped in `BeginProcessing`, before the first record, so stdin streams in `ProcessRecord` as when it is the only input (it used to be kept whole until `f` was done); operands after it are read in `EndProcessing`, and a later `-` finds stdin at end of input, as GNU's does. GNU `od` without `-v` folds an all-zero device into one `*` and reads on forever; so does this. `wc -` counts stdin as it arrives (only `--files0-from=-` keeps the records: they are the name list) | `ByteFilterStreamingTests` (bounded), `ByteFilterChunkingTests`, guard `ByteFilterStreamingGuardTests`, `ByteFilterStreamingDifferentialTests` |
| `gzip -dc FILE` / `gzip -c FILE` | `ByteRecordEmitter` / `ByteRecordStream`: inflate (or compress) in 80 KB chunks straight into records. The decompressed (or compressed) bytes are never one `MemoryStream`, string and split. A corrupt member emits what inflated before the damage, then the error | `StdinStreamingTests.GzipDecompress_File_*`, `ByteRecordEmitter_*` |
| `<(producer)` temp file (`Invoke-ProcessSub`) | `ProcessSubFileWriter`: each producer record is encoded and written through a 64 KB buffered `FileStream` as it is produced (`& $Command \| ForEach-Object { $writer.Add($_) }`); exact bytes incl. a missing final newline, empty producer = empty file, producer error deletes the file. The CONSUMER still starts after the producer finishes (a live feed needs a FIFO / named pipe plus early-exit and cleanup rules: out of scope). `Invoke-ProcessSubSource` (`source <(...)`) keeps the whole text by nature: the script must be complete before it is transpiled | `ProcessSubStreamingTests` (file has bytes while the producer still runs) |
| Fused-pipeline fallback (`Invoke-BashFusedPipeline`, a stage's core declined) | the inner pipeline is piped into a sink instance of the same cmdlet (`-Sink`, hidden parameter set) that renders into a ~32 KiB batch and `WriteObject`s the frame as soon as it is full; retained = one batch (it was `InvokeScript`'s whole Collection). `StageIsUnbounded` stays: frames are cut by size, not idleness, so `tail -f \| grep` would hold live lines in a half-full frame and an idle flush needs a timer thread (`WriteObject` is pipeline-thread-only) | `FusedFallbackStreamingTests` |
| Background jobs (`cmd &`) | a runspace's jobs are stopped when it is released (`SdkRunspace.DisposeAsync` -> psm1 `Remove-BashBgState`: stop + dispose jobs; skipped when `$!` was never set); job runspaces are process-wide and reused (`BashJobRunspaces`: 4 opened ahead, at most 8 idle) — **the pooled daemon discards a runspace per `-c` command and each one that used `&` used to leave a private pool of runspaces alive (6 released workers left +6 live runspaces)**. `jobs` reports a Done job once and forgets it (`Remove-BashBgFinished`, drains its output); `&` reaps finished jobs when the table passes 256 | `BackgroundJobPoolLifetimeTests`, Pester `Invoke-BashJobs` |
| `grep` on a pipe | argv resolved in `BeginProcessing`, each record matched in `ProcessRecord`: plain / `-o` / `-n` hold nothing, `-B N` is a ring of N lines, `-A N` a countdown, `-c`/`-l`/`-q` counters only. `-q` and `-m N` (after the Nth match's trailing `-A` window) stop the upstream via `UpstreamStop` (the `Select-Object -First` mechanism) once output and `$LASTEXITCODE` are final. File mode is unchanged (it already streamed per file). The psm1 `Invoke-BashGrep` proxy drives the cmdlet through a steppable pipeline (begin/process/end) instead of collecting `$input`, and passes the hidden `-PsBashProxy` so a quit drains instead of raising the stop signal (which would be routed to the proxy's INNER pipeline and kill the caller's statement). The host (`SdkRunspace`) removes the `Invoke-BashGrep`/`Invoke-BashSed` proxy functions after loading the psm1 — transpiled argv is already single-quoted — so transpiled `producer \| grep -q x` calls the cmdlet and really stops the producer. Cost: the proxy adds ~30 µs per record in module mode | `GrepStreamingTests` |
| `sed` (pipeline, files, `-i`) | `SedEngine` is a push state machine (one record in, output out as each cycle completes): retained memory = pattern space + a one-record lookahead. `$` / `N` / `c`-over-a-range pause the cycle until the next record (or end) is known and resume idempotently; regex and `N,/re/` ranges are tracked incrementally per command (they used to rescan every line). Output is held back ONE record (`RecordSink`) so the final record can carry the input's missing-final-newline state. File operands stream through `ReadTextLines` (no `ReadAllText`, so no 16M-char cap) as one continuous stream unless `-s`/`-i`; `-i` streams into a temp file beside the target (mode kept, symlink followed) that replaces it; `-` among other operands is the only case that buffers the pipeline. A `q`/`Q` stops the upstream. The fused `SedStage` is the same engine, lazily. Equivalence with the old whole-input engine: `SedEngineEquivalenceTests` (6000 random scripts × inputs against a verbatim copy) | `SedStreamingTests`, `SedEngineEquivalenceTests` |
| `find` | lazy depth-first walk (`WalkMatches`): a directory is listed when the walk reaches it, each match is acted on immediately (print / `-print0` one exact record per path / `-exec ;` / `-delete`), so `find / -name x \| head -1` stops at the first hit. The expression is evaluated once per item at the pre-visit; a matched directory under `-prune` is not descended; `-depth`/`-delete` yield a directory after its contents (true post-order). Only `-exec ... +` accumulates paths (one invocation, inherent) | `FindStreamingTests` |

Still O(input) by nature: `sort`, `tac`, `uniq -c` group state, `tail`'s rings (O(N)), `sed` with a `-` operand
among file operands, `-exec ... +`, and any consumer that must see every line before emitting.

## Command Reference

The full per-command table — `Invoke-Bash*` function, key flags, arg-parsing
strategy, and pipeline / file support — is in
**[Command Reference](./runtime-command-reference.md)**.

## Arg Parsing Pattern

All `Invoke-Bash*` functions follow one of two arg-parsing strategies.

### Strategy 1: ConvertFrom-BashArgs (simple boolean flags)

Used when all flags are simple on/off switches with no value arguments.

```powershell
function Invoke-BashFoo {
    $Arguments = [string[]]$args
    $pipelineInput = @($input)

    $defs = New-FlagDefs -Entries @(
        '-a', 'description of -a'
        '-b', 'description of -b'
    )
    $parsed = ConvertFrom-BashArgs -Arguments $Arguments -FlagDefs $defs

    $flagA = $parsed.Flags['-a']   # $true / $false
    $operands = $parsed.Operands   # List[string]
}
```

`ConvertFrom-BashArgs` handles `--` (end of flags), bundled short flags (`-ab`), and
collects non-flag arguments into `Operands`.

### Strategy 2: Manual while loop (value-bearing flags)

Used when flags take a value argument (e.g. `-n 10`, `-F,`, `-A2`).

```powershell
function Invoke-BashBar {
    $Arguments = [string[]]$args
    $pipelineInput = @($input)

    $operands = [System.Collections.Generic.List[string]]::new()
    $someValue = $null

    $i = 0
    while ($i -lt $Arguments.Count) {
        $arg = $Arguments[$i]
        if ($arg -ceq '-n') {
            $i++
            if ($i -lt $Arguments.Count) { $someValue = $Arguments[$i] }
            $i++; continue
        }
        $operands.Add($arg)
        $i++
    }
}
```

Both strategies support `--` to end flag parsing. Value flags often support joined form
(e.g. `-n10` as well as `-n 10`).

### Pipeline vs File Mode

Commands that accept both pipeline and file input follow this pattern:

**INVARIANT: no operand (or `-`) means stdin, and no record arriving is EMPTY input, not "no stdin".** `gzip
</dev/null` is GNU's 20-byte empty member (it was `gzip: missing file operand`, status 1), `md5sum </dev/null` the
empty input's digest (it printed nothing), and decompress / `-t` / `-l` of empty stdin is
`\ngzip: stdin: unexpected end of file` (1). Only a terminal is not input: `FileSystemHelpers.StdinIsTerminal`
(nothing upstream, no stdin scope — `< file`, `< /dev/null` and the launcher's forwarded stdin each install one —
and the console test `[ -t 0 ]` uses). There gzip gives GNU's `compressed data not written to a terminal` (or `not
read from`) refusal and a bare checksum prints nothing. Oracle `RuntimeCommandParityDifferentialTests.
Gzip_NoOperand_ReadsStdin_EmptyStdinIsEmptyInput`.

```powershell
# Pipeline mode: no file operands (or `-`); zero records = empty input unless StdinIsTerminal
if ($operands.Count -eq 0) {
    # process $pipelineInput via Get-BashText
    return
}

# File mode: operands are file paths, resolved via Resolve-BashGlob
foreach ($filePath in (Resolve-BashGlob -Paths $operands)) {
    # read file, process lines
}
```

`Resolve-BashGlob` expands `*` and `?` patterns and resolves relative paths against
PowerShell's `$PWD`.

### Transpiler types in `PsBash.psm1`

In a plain PowerShell session (`Import-Module PsBash`, which is how Pester runs) `PsBash.Transpiler.dll` is not loaded until
a cmdlet calls into it, and PowerShell never looks in the module's folder for a type literal. Until then
`[PsBash.Core.Parser.X, PsBash.Transpiler]` throws "Unable to find type", even with the DLL beside the module. In the host the
assembly is always loaded, so tests that go through the host do not show the fault. Code that can run first therefore does
one of these:

- calls a forwarder in `[PsBash.Cmdlets.BashRuntime]`, which loads the transpiler (`NormalizeWindowsPath`);
- looks the type up with `'PsBash.Core.Parser.X, PsBash.Transpiler' -as [type]`, which gives `$null`, and does without it
  (`Resolve-BashCommand`).

A literal is right only where the transpiler has already run, such as behind a successful `-as [type]`. Guard:
`tests/PsBash.Tests.ps1`, "Module in a fresh PowerShell session".

### Wrapper commands (a command that runs a command by name)

INVARIANT: `command`, `env`, `flock` and a foreground `nohup` run NAME ARGS through ONE runner,
`Cmdlets/InnerCommand.cs` (`InnerCommand.Run`), so NAME sees what bash gives it:
- its stdin is the wrapper's pipe (`echo x | env FOO=1 cat` prints x). The wrapper declares a pipeline
  parameter and collects the records; a program gets their bytes;
- its errors are re-written on the wrapper's error stream, so the wrapper's redirect covers them
  (`env ls /x 2>/dev/null` is silent and 2). The nested capture is `InnerCommand.ErrorCapture`: a bare
  PowerShell `2>&1` told a spawning command (`sh -c`) that its stderr was merged into stdout, so the
  child's stderr came back as stdout. `Invoke-BashKeepStderr` marks a capture that is not a merge
  (`StderrMerge.JoinsStdout`); a real merge (`env sh -c … 2>&1`) stays one pipe;
- its status is the wrapper's; a name nothing answers to is the wrapper's own message (`command`:
  `NAME: command not found`, `env`: `env: ‘NAME’: No such file or directory`, `nohup`: `failed to
  run command`), 127; `flock`'s `failed to execute` is 69 (util-linux EX_UNAVAILABLE). Only `command`/`builtin` run a builtin the emitter
  implements (`cd`, `eval`).

`nohup CMD &` (the emitter's `--psbash-bg`) detaches CMD and returns at once. CMD is a JOB of the shell, as in
bash: it enters the job table through `BashBgJobTable.AddProcessJob` (a `DetachedJob`; the table's one way in is
`BashBgJobTable.Enter`, guard `JobTableEntryGuardTests`), its OS pid is `$!` and `jobs -p`, `wait` (bare, `$!`,
`%N`, `-n`) collects its status, and `kill %N` / `kill $!` sends it the signal (POSIX: to its process group, HUP
ignored by the child; Windows: HUP ignored, anything else ends it with 128+N). The shell neither waits for it at
its end nor ends it (`Remove-BashBgState`, `Complete-BashBgJobsAtExit` skip a running `Detached` record). A foreground `nohup CMD`
waits and returns CMD's status: with its output redirected (or stdout a terminal: `nohup.out`) CMD
still runs detached and nohup waits for it; with stdout a pipe or a capture (`nohup CMD | cat`,
`$(nohup CMD)`) CMD runs in place through the runner and no `nohup.out` is made, as GNU nohup leaves
a non-terminal stdout alone.
Its stdin, likewise, is the shell's when there is one (`echo in | { nohup cat > o & wait; }`
writes `in`; a background `nohup` reads the compound's stdin, never the shell's own), held for the child (`DetachedJob`) until it exits
(`stdio-messaging.md` §4.7); otherwise the null device. The message says `ignoring input` only for the null device.

INVARIANT: the detached child's redirect files are opened as the shell would open them (`DetachedProcess`):
`>`/`2>` truncate, `>>`/`2>>` append (the emitter's `--psbash-append` / `--psbash-err-append`), and on
Windows a file is opened GENERIC_WRITE (an append seeks to its end), never FILE_APPEND_DATA alone: the
MSYS2 runtime (Git for Windows' `ls.exe`, `sh.exe`) reads an append-only handle as not writable and writes
nothing (`nohup ls /x > f 2>&1` left `f` empty on the GitHub Windows runner, v0.15.1 gate). Guards:
`ChildStdioGuardTests.ChildHandles_AreNeverOpenedAppendDataOnly`, `DetachedProcessRedirectTests`.

`time` (GNU time when not first in a pipeline: `echo x | time cat`) keeps its own runner, inventoried in the
guard: it runs functions and builtins too (`Resolve-BashCommand`; InnerCommand bypasses functions) and buffers
the run into its timing record (an error record = status 1). It is held to the same stdin rule: it declares a
pipeline parameter and feeds the records to the command at the end, a program through
`ConvertTo-BashNativeStdin` (bytes, an unterminated record stays unterminated: `printf a | time wc -c` is 1).
`timeout` runs its command line in a nested transpile and pipes the collected bytes in with `printf '%s'` (a
here-string ended them with a newline: `printf a | timeout 5 wc -c` was 2).

A builtin or `sh` that nohup detaches runs in a fresh ps-bash of THIS
build (`InvokeBashBashCommand.ResolvePsBashExecutable`), never a PATH hit: an installed build judged
the running host stale and retired it mid-command. Guard `Core.Tests/InnerCommandGuardTests` (no `& $c @` script outside
the runner but inventoried `time`/`xargs`; every caller and inventoried runner takes pipeline input; no bare capture
`2>&1`); oracle `Differential.Tests/WrapperCommandDifferentialTests`, `NativeStdioBytesTests`.

## Shared argument parser (`PsBash.Cmdlets.Args`)

The ordered getopt-style parser that replaces per-cmdlet hand scans. Pure and AOT-safe (no
`PSCmdlet`/`SessionState`/reflection), so it is unit-tested in isolation
(`ArgParserTests`). **Migrated so far: `tee`, `cp`, `mv`, `rm`, `mkdir`, `rmdir`, `ln`, `touch`, `head`, `tail`, `wc`, `cat`, `tac`, `nl`, `uniq`, `fold`, `expand`, `unexpand`, `paste`, `join`, `comm`, `split`, `strings`, `base64`, `stat`, `file`, `cut`, `sort`, `grep`, `sed`, `rg`, `find`, `ls`, `du`, `tree`, `column`, `gzip`, `tar`, `md5sum`, `sha1sum`, `sha256sum`, `diff`; plus the bash BUILTINS `echo`, `printf`, `test` with their own scanners (batch 6 below).** `BashRuntime.ConvertFromBashArgs` is
untouched — its contract (unknown flag becomes an operand) differs.

**API** (`src/PsBash.Cmdlets/Args/`):

- `OptSpec(Id, Short, Long, Kind)` with `OptKind { Flag, Value, OptionalValue }`; several specs
  may share an `Id` (`-r`/`-R` = "recursive"). `Short` is `'\0'` for none; `Long` has no `--`.
- `OptSpecSet` — built ONCE as `static readonly`: the specs, `validButUnsupported` names (as typed:
  `"-i"`, `"--interactive"`), `allowAbbrev` (getopt_long unique-prefix long options; an ambiguous
  prefix is an error listing candidates in GNU's `long_options[]` TABLE order, not alphabetical:
  `--re` in cp is `'--recursive' '--remove-destination' '--reflink'`. Pass `longOptionOrder:` (the full
  long-name order, read from the oracle by probing `cmd --<letter>`); names it omits follow in
  declaration order: specs, then valid-but-unsupported, then `help`/`version`; candidates that name the SAME option — same Id and kind, e.g. grep `--colo` = color/colour, `--fixed` = fixed-regexp/fixed-strings — are not ambiguous, as in getopt_long — so NEVER group unrelated options under one catch-all id; `OptSpecSharedIdGuardTests` fails any id with 2+ long names that is not an oracle-verified alias in its allowlist), `numericShorthandId` (`head -5`), `bundleDigitsId` (grep's `-NUM`: a digit run anywhere in a bundle — `-5`, `-1n`, `-n12` — is one value option; each argv element's digits are ONE number), `gnuInfoOptions`
  (`--help`/`--version` join abbreviation, so `--ver` is ambiguous with `--verbose`).
- `ArgParser.Parse(ReadOnlySpan<string> argv, OptSpecSet)` → `ParsedArgs`: `Tokens` in ORIGINAL
  order (`ArgTokKind` Operand/Option/DoubleDash; a bundle `-abc` is one token per letter), the
  first `Error` (`Unrecognized`, `ValidButUnsupported`, `MissingValue`, `Ambiguous`,
  `UnexpectedValue`), and `Has/Last/All/Operands()`. Scanning stops at the first error.
- Errors are classified DURING the scan, so nothing after `--` is ever an option or an error;
  a lone `-` is an operand; a value option ends its bundle (`-abn5`) and, like getopt, takes the
  next element even if it starts with `-`; options may follow operands (GNU permutation).
- `ArgError.Message(cmd)` holds the GNU wording; `FileSystemHelpers.TryWriteParseError` is the
  cmdlet-side sink (message + `ParsedArgs.ErrorExitCode`).
  **Exit status is per command**: `OptSpecSet(usageExitCode:)` (default **1** — GNU coreutils
  `EXIT_FAILURE` for tee/cp/mv/rm/mkdir/rmdir/ln/touch; set 2 for ls/grep/diff-style tools) covers
  unknown option, missing argument, ambiguous prefix and `--flag=x` on a flag. A valid-but-unsupported
  option (ps-bash's own refusal of a real GNU flag) is always **2** (`ArgError.UnsupportedExitCode`),
  so scripts can tell "ps-bash cannot do this" from "you typed it wrong". `TryHandleInfoOptions` acts on an abbreviated
  `--vers`/`--he`.

**Emitter opt-in.** `PsEmitter.OrderedArgCommands` (tee, cp, mv, rm, mkdir, rmdir, ln, touch, head, tail, wc, cat, tac, nl, uniq, fold, expand, unexpand, paste, join, comm, split, strings, base64, stat, file, cut, sort, grep, sed, rg, find, ls, echo, printf, test, du, tree, column, gzip, tar, md5sum, sha1sum, sha256sum, awk, diff, jq, plus the command-running wrappers xargs, time, env, command, bash — these keep their manual scans, which stop at the first operand, and only take the emitter quoting so the INNER command's flags are safe): for these, `EmitPassthrough`
single-quotes EVERY dash-leading literal word and `--` (via `PsBuild.SingleQuote`; quoted and mixed
words like `--x="a b"` collapse to one literal). No flag is then a PowerShell parameter token, so
each reaches `[ValueFromRemainingArguments] Arguments` verbatim and in order — no prefix collision
(`-i`/`-e`/`-p`), no binder-swallowed `--`, no decoy losing position. Dynamic words (`-$x`) keep the
normal path; the RC-7 unquoted-variable splat path shares the same arg renderer. Add a command to
the set only AFTER its cmdlet is migrated, and add it to
`CommonParameterCollisionGuardTests.EmitterForceQuoted` (all colliding letters).

**Decoy caveat (direct calls).** The cmdlets keep their single-letter decoy switches
(`Invoke-BashTee -a f`, `Invoke-BashCp -v a b` — Pester and interactive PowerShell bind them, the
transpiler never does). Re-inject them with `BashRuntime.PrependDecoys(Arguments, ...)` BEFORE
`Parse`; prepending is safe because a decoy can only bind ahead of any `--`. **A decoy whose letter is
an option in BOTH cases is put back as typed and where typed:** PowerShell names are case-insensitive, so
the one `W` decoy takes `-w` and `-W` (a direct `Invoke-BashPing -w 3 h` ran as `-W 3`, `Invoke-BashGit log -p`
was a binder error). Such a cmdlet rebuilds its argv with `BashRuntime.TypedArguments(this, Arguments)` (the
invocation's command AST, each element checked against what bound; falls back to the leading decoys with
their typed case); guard `CommonParameterCollisionGuardTests.CaseCollidingDecoy_RecoversTheTypedFlag`. Limit:
one letter at most once per direct call (`-e` and `-E` are the same PowerShell parameter). A direct call with a
colliding bare letter that has NO decoy still fails in the binder — quote it. A command whose letters
are not in BashFlagSpecs.json is still checked through its `OptSpecSet` (`CommonParameterCollisionGuardTests`).

**Also in `Args/`:** `GnuNumber.TryParse` (head/tail `NUM`: sign, digits, multiplier suffix `b k K m M G T ... kB MB KiB`; lowercase only b/k/m; saturates at int.MaxValue).

**Batch 3a (head, tail, wc, cat, tac, nl, uniq) and the fused lane.** Each cmdlet exposes `internal static <Cmd>Args Plan(string[])` (ScanArgs + value validation: NUM, `-s`, nl style/format/width, uniq `-f/-s/-w`/METHOD) and the compiled line-stream core (`LineStreamRegistry.TryCreate`) calls it FIRST, then applies its own narrower certification — so a core can never accept an argv its cmdlet rejects (`LineStreamArgAgreementTests`). `FusedLane.StageIsUnbounded` treats every `--follow` abbreviation as unbounded (`IsFollowSpelling`), since `tail --fo` now parses as follow. The emitter builds the `-Stages` argv from static values, so single-quoting in the fallback text never reaches the cores. head/tail declare `digitOptionWording:` so a digit in option position (`-q5`, `-12x`) is GNU's `invalid trailing option -- N` / `option used in invalid context -- N` (`ArgErrorKind.MisplacedDigit`), and rewrite the obsolete first argument (`-NUM[bkmlcqvz]*` for head, `[-+]NUM[bcl][f]` for tail, with tail's arity rule) into ordinary options BEFORE the scan (`TryExpandObsoleteNum` / `TryExpandObsolete`). Legacy ps-bash extensions kept (Pester-pinned): a bare leading number is the count for head/tail (`head 5`, `tail 5`).

**Batch 3b (fold, expand, unexpand, paste, join, comm, split, strings, base64).** Same `Plan(argv)` / `ScanArgs` seam per cmdlet (pure, tested by `<Cmd>ArgScanTests`); end-to-end behavior incl. direct-call decoys in `Batch3bArgBehaviorTests`. Usage errors exit **1** (GNU coreutils; `strings` = binutils, also 1); valid-but-unsupported exit 2. Notable rules: counts/widths are decimal-only where GNU says so (`fold -w`, `base64 -w`, `strings -n`, `split -a/-l`), GNU SIZE suffixes only where GNU allows them (`split -b` via `GnuNumber`); `expand`/`unexpand` `-t` goes through `TabStopList` (uniform N, ascending list, last element `/N` or `+N`, several `-t` concatenate; past the last plain stop `expand` emits one space and `unexpand` converts nothing); `unexpand -t` implies `-a`, `--first-only` overrides it in any order, obsolete `-NUM` does not imply `-a`; `paste -d LIST` cycles single-character delimiters per column (serial: per line, restarting per file) with `\n \t \r \b \f \v \\ \0` escapes, and a `-` operand shares ONE stdin cursor (`paste - -` pairs lines); `join -o/-e` and `comm --check-order/--nocheck-order` are refused (they were silently ignored / swallowed); `comm --output-delimiter=STR` is implemented (an empty STR is NUL, as GNU 9.4). Value decoys (`fold -w`, `split -a`, `base64 -w`, `paste -d`, `join -a/-v`) are re-injected as `-x VALUE` pairs by each cmdlet's `ArgsWithDecoys`. 
**Batch 4 (stat, file, cut, sort).** Same `Plan`/`ScanArgs` seam (`<Cmd>ArgScanTests` + `CutGnuBehaviorTests`, `SortGnuBehaviorTests`). Usage errors exit **1** for stat/file/cut (GNU; `file` prints its usage text) and **2 for sort** (GNU `SORT_FAILURE`; `--sort=`/`--check=` argmatch errors are 1, `-c` disorder 1); valid-but-unsupported exit 2. Notable rules and fixes (all oracle-checked):
- **stat**: `-c/--format`, `--printf`, `-t`, `--cached=MODE` (validated, no effect); the LAST of `-c/--printf` wins and a format beats `-t`; dangling `-c` and unknown long options are errors (they were file names); `-L`/`-f` refused.
- **file** (file-5.45, its own getopt table): `-i` is `type; charset=ENC` (was type only), new `--mime-type`/`--mime-encoding`, `-F`, `-0`, `-h`/`-L` (GNU default no longer follows symlinks), `empty`/`directory`/`Unicode text, UTF-8 text` classifications; `-n -p -S` accepted no-ops, `-N` disables name padding; no operand is a usage error.
- **cut**: `CutPlan` is the one per-line engine (cmdlet + fused `CutStage` share `Plan` and `Apply`). The list is sorted/merged (overlap only, adjacent ranges stay separate for `--output-delimiter`), a delimiter-less line prints whole in field mode (even under `--complement`), `-b` and `-c` both count UTF-8 bytes (GNU 9.4; a multi-byte character split by a range leaves escaped-byte markers), `--complement`, `-n` ignored, `-d` one character and fields-only, `-s` fields-only, one list only, GNU list errors; `-z` refused.
- **sort**: `SortEngine` is shared by the cmdlet and the fused `SortStage` (which now certifies every argv `Plan` accepts). GNU key semantics: per-key options `b d f g h i M n r V` REPLACE the globals (a key with its own option does not inherit `-r`), keys are positional (`-k1.2,1.3` = characters 2-3 of the line), `-n` reads `-?digits[.digits]` (not `+`), `-g` a float prefix (text sorts below numbers), `-h` a number plus 1024-based unit, `-V` = dpkg `verrevcmp` (+ dot names first; no `.tar.gz` suffix stripping), `-u` keeps the first line of each run and uses no last-resort compare, `-c` uses the full comparison (`-cu`: equal is disorder), `-m` is a real k-way merge, `-i`, `-C`, `--check[=..]`, `--sort=WORD` (abbreviations). `-S`/`--buffer-size`, `-T`, `--parallel=N`, `--batch-size=N`, `--compress-program` are validated and ACCEPTED AS NO-OPS (they tune how GNU sorts, not what it prints; this sort never spills). Refused (exit 2): `-R`/`--random-sort`/`--random-source`, `-z`, `--debug`, `--files0-from`. An unreadable input is fatal (`sort: cannot read: F: ...`, exit 2, no output); `-` reads stdin; multi-character `-t` is an error; `-t '\0'` is NUL.
**Batch 5 (grep, sed, rg, find: the search/edit tools).** Same `Plan`/`ScanArgs` seam. All four are on `OrderedArgCommands`, so the whole argv arrives single-quoted and in order; `Invoke-BashGrep`/`Invoke-BashSed` keep a psm1 proxy ONLY for direct PowerShell calls (see "Where a command actually lives": it forwards literal strings, it interprets nothing).
- **grep** (GNU grep 3.11; `GrepArgScanTests`, `GrepGnuBehaviorTests`; usage errors exit **2**): repeated `-e`/`-f`/`--include`/`--exclude`/`--exclude-dir`/`--exclude-from`, `-ie PAT`/`-ePAT`/`-fFILE` bundles, `-A/-B/-C N` and `-NUM` (A/B beat C/NUM in any order; `-12 -3` is 3, not 123), unique-prefix long options in GNU table order, `--color[=WHEN]` (GNU's default SGR colours; `auto` = the PTY terminal signal; a bad WHEN is exit 2), `-y` = `-i`, `-V`, `--line-buffered`/`-U` accepted no-ops, `-l`/`-L` and `-h`/`-H` last-wins. Two DIFFERENT matchers among `-E -F -G -P` are `grep: conflicting matchers specified` (exit 2; the oracle refuses them, it is not "last wins"). Bad context length `grep: X: invalid context length argument` and bad `-m` `grep: invalid max count` (exit 2; a negative `-m` means unlimited). A missing `-f`/`--exclude-from` file is fatal (exit 2). Fixed on the way: context lines use `-` (`2-b2`, `f:2-b2`), non-adjacent groups (and every later file's first group) are divided by `--`, printed whenever ANY context option was given (even `-A0`), `-o` prints no context lines, and `-H` on stdin is `(standard input):` (was `<stdin>:`). The fused `GrepStage` calls `Plan` first (`LineStreamArgAgreementTests`) and runs the cmdlet's own `GrepScanner` (its `binary file matches` notice reaches stderr through `ILineStreamDiagnostics`). Nothing is refused any more: `-z -Z -a -I --binary-files -b -u -T -d -D --label --group-separator --no-group-separator --color=always -P` are implemented (`GrepSearch.cs` = the one stdin/file engine, `GrepPcre.cs` = the PCRE-to-.NET translator; oracle table `GrepOptionsGnuTests`; details and intentional differences in the command-reference grep row). The old raw-line `-E` scan is gone: it fired on the proxy's own `-E $patternArr` call and silently turned every `-e` search into ERE.

- **sed** (GNU sed 4.9; `SedArgScanTests`, `SedGnuBehaviorTests`; usage errors exit **1**): repeated `-e`/`-f` kept in command-line order, `-ne`/`-nE`/`-i.bak` bundles, unique-prefix long options (`--s` = silent, sandbox, separate), `-s`, `-z`, `-l N`, `-u -b --posix --follow-symlinks` accepted no-ops, `--sandbox` refuses `e r R w W` and `s///e`/`s///w` at parse time (GNU's `e/r/w commands disabled in sandbox mode`, status 1), `-l N` sets the `l` wrap width, `--debug` prints GNU's `SED PROGRAM:` / `INPUT:` / `PATTERN:` / `COMMAND:` / `END-OF-CYCLE:` annotations (`SedDebugFormat`). Every GNU command runs (blocks, labels/branches, hold space, `n z F l r R w W e v`, `s///w`/`s///e`, `q N` exit status) through a per-run `SedRuntime` (hold space, files, commands, debug sink); a script using them runs chronologically like GNU, one of only the original commands keeps the order `SedEngineEquivalenceTests` pins. `-i`'s suffix is ATTACHED only (`-i -e x` = no suffix, `-in` = suffix `n`) and now makes a real backup (`NAME+SUFFIX`; `*` = the base name, `-ibak/*.o`). Script errors (unknown command, bad `s`, bad `y`) exit 1 (were 2), a missing `-f` file is `couldn't open file` exit 4, `-i` without a file `no input files` exit 4, an unreadable operand exit 2 with the rest still processed. Fixed on the way: several files are ONE stream (line numbers and `$` span them; `-s`/`-i` separate them), a missing final newline of an earlier file is supplied between files, an empty file prints nothing, `-` reads the pipeline, `-e 'a\' -e text` joins into one command, `#n` first line = `-n`, `-z` works, a file whose lines all vanish is written empty. The psm1 `Invoke-BashSed` proxy no longer bundles `-e`/maps `-E`; the raw-line `-e`/`-E` scans are gone. The fused `SedStage` calls `Plan` first.

- **rg** (ripgrep 14.1 rules, NOT GNU getopt; `RgArgScanTests`, `RgBehaviorTests`, `RgFeatureTests`; usage errors exit **2**): no long-option abbreviation, attached short values (`-A2 -g*.rs -epat -tpy`), counted `-uu`, `--color WHEN` with a REQUIRED value, last of `-i/-s/-S` wins, `-A/-B` beat `-C`, repeatable `-g` (with `!negation`), `-e` and `-f` (OR; make every operand a path). The engine is split by concern: `InvokeBashRgCommand` (argv, inputs, regex), `RgSearch` (search + every output format: colour, `-o`, `-r`, `--column`/`--vimgrep`/`-b`, `-0`, `--passthru`, `-c`/`-l`, `--json`, stats), `RgWalker` (walk: prune, hidden, `--max-depth`, `-L`), `RgTypes` (+ the generated 203-type `RgTypes.Table.cs`), `RgColors`, `RgInput` (`-E`, `-z`, binary detection), `PcreToDotNet` (`-P`). Still refused (exit 2): gitignore/preprocessor/tuning options (`--pre --max-filesize --ignore-file --no-ignore-dot --null-data --crlf --engine ...`). Exit status is ripgrep's (0 match / 1 none / 2 error). **Native passthrough** (`PSBASH_RG_NATIVE`): runs first and gets the argv verbatim and in order (decoy-bound switches of a direct call are re-injected in front); it is now only needed for ripgrep's own gitignore handling / preprocessors / PCRE2. No psm1 proxy: `E` joins the `I V C W O A B` decoys, and a REPEATED bare `-e` typed at PowerShell still hits the binder (quote the flags).

- **find** (GNU find 4.9; `FindGnuBehaviorTests`; errors exit **1**): NOT getopt — `[-H|-L|-P] [-D opts] [-Olevel] [PATH...] [EXPRESSION]`. On `OrderedArgCommands` the cmdlet receives the WHOLE expression verbatim and in order (the infix `-o`/`-a`, `!`, `\( \)`, the `-exec` argv), which removed `PsEmitter.FindForceQuoteFlags` and `FindExecArgvIndices`; the cmdlet has no binder-bound parameter, so there are no decoys. The scan now separates leading options, the path list and the expression (a word after the expression began is `paths must precede expression`, it used to become a second search root), reports a value predicate without its argument as `missing argument to `-name'` (also `-exec` without its terminator), validates `-maxdepth`/`-mindepth`/`-type` (`-type f,d` = any of) and words `unknown predicate` like GNU. Tests and actions are both members of the boolean expression (precedence `! > AND > OR > ,`); the predicate/action set is listed in the runtime-command-reference find row (helpers: `FindStat` per-entry stat facts incl. the Windows owner/inode/link mapping, `FindPrintf`, `FindPerm`, `FindRegexDialect`, `FindIdentity`). Remaining refusals: `-used`, `-context`. Documented differences: awk-family `-regextype` escape extras are not translated, `%F` is the .NET drive format, owner ids on Windows are SID sub-authorities.

**Batch 6 (echo, printf, test / `[`, ls).** The first three are bash BUILTINS, so they follow bash, NOT getopt — GNU semantics would be wrong for them. They still ride the emitter opt-in (every dash word single-quoted, arrives verbatim in `Arguments`) but each has its own pure scanner, unit-tested against `wsl bash` 5.2:
- **echo** — `Args/EchoArgScan`: only a LEADING run of words matching `-[neE]+` are options (`-n` sticky, `-e`/`-E` last-wins, xpg_echo off); the first other word (`-x`, `--`, `-n-`, `--help`, `-`, `-e-n`) is printed literally and ends option parsing. No `--` handling, no abbreviations, no errors, no `--help`. Direct PowerShell calls keep the `E` decoy (case recovered from the invocation line).
- **printf** — `Args/PrintfArgScan`: `-v VAR`/`-vVAR` assigns the caller-scope variable AND `BashVariableStore` (like `read`; `NAME[i]` sets one element of the PS array) instead of printing; `--` ends options; a lone `-` is the format; any other dash-led first word is `printf: -X: invalid option` (X = its first letter; `--help`/`---` report `--`) + `printf: usage: printf [-v var] format [arguments]`, exit 2; `-v` with no name, or no format left, are usage errors (exit 2); an invalid identifier is `` `NAME': not a valid identifier ``, exit 2. A leading `--help` also prints the builtin help on stdout first (bash does). Format and arguments after the options are verbatim (`printf '%s\n' -n -v --` prints them). `V` decoy for a direct bare `-v`.
- **test / `[`** — there are NO options: every word is part of the expression. `BashTestExpr` is a port of bash `test.c` (argument-count shapes for 0..4 words, then `-o` > `-a` > `!` > primary with `( )`; `-n`/`-z`/file ops/`-v`/`-t`; `= == != < >`, `-eq…-ge` with `integer expression expected`, `-nt -ot -ef`; errors `a: unary operator expected`, `x: binary operator expected`, `too many arguments`, `syntax error: `-n' unexpected` for an option-shaped leftover, `argument expected`, `` `)' expected``, exit 2). A trailing unary operator with no operand is a plain word. 276 oracle rows in `BashTestExprOracleTests`. `[` (alias) requires and strips the final `]`; `test` keeps a trailing `]` as an ordinary word. File predicates resolve relative to the PowerShell location; `-w` never creates a missing file; `-L`/`-h` see directory links. Direct-call decoys (`E D W A O`) are re-placed in expression position from the invocation's AST (`RebuildWithDecoys`), falling back to the head. The emitter's own `[ ]` translation is bash-correct for arity-3 lists (the middle operator wins: `[ -f = -f ]`) and runs `Invoke-BashTest` for shapes it does not model (`\( \)`, `-o NAME`) instead of degrading to false.
- **ls** — `LsSpec` on the shared parser (GNU 9.4 long-option table incl. abbreviations and ambiguity order; usage errors exit **2**, but an invalid `--color`/`--classify`/`--sort` word is exit **1** with GNU's "Valid arguments are:" block). Implemented: `-a -A -l -h -R -S -t -r -1 -p -d -F -i -s`, `--all --almost-all --human-readable --recursive --reverse --directory --size --inode --classify[=WHEN] --color[=WHEN] --sort=size|time --group-directories-first`. Conflicts are last-wins by walking the tokens (`-tS` vs `-St`, `-pF` vs `-Fp`, `--classify=never`, `--color=never`); `-1` never cancels `-l` (GNU: `-l1` and `-1l` are both long). `-i` prints the inode (`FileIdentity.TryGetInode`: NTFS file index on Windows, `stat %i` on Unix) and `-s` the allocated size in 1 KiB units (`BlocksK`: whole 4 KiB allocation units, dir 4, symlink 0, empty file 0 — the true figure is filesystem-specific), both right-aligned per block and placed before the mode column. Also implemented (batch 6b, oracle GNU 9.4): the `-C`/`-x`/`-m` column layouts with `-w`/`$COLUMNS`/`-T`/`$TABSIZE`/`--format` (`LsColumns`, a port of GNU's column algorithm, tabs between columns byte for byte), `-I`/`--ignore`/`--hide`/`-B` (`LsGlob`: fnmatch FNM_PERIOD), `-n -g -o -G`, `-U -X --sort=none|extension`, `-u -c --time=WORD` (the time shown by `-l` and sorted by `-t`), and `--full-time` / `--time-style=full-iso|long-iso|iso|locale` (`LsLongFormat.Date`). Every other GNU option is valid-but-unsupported (exit 2) — they change the output (quoting `-Q -b -N -q`, `-Z`, `--time-style=+FORMAT`, `--sort=version|width`...) — rather than becoming file operands. `ls nosuch` reports through the cmdlet's own error stream (`2>/dev/null` works). **Layout** (GNU 9.4, oracle-checked in `LsGnuLayoutTests`): `-a` lists `.` and `..` (typed `LsEntry` objects named `.`/`..`; `-A` does not); non-directory and `-d` operands print first as one block, then each directory operand is its own section; a section gets a `dir:` header when more than one operand was given or `-R` is on, sections are separated by a blank line, and `-l`/`-s` sections start with `total N` (1 KiB blocks of the listed entries incl. `.`/`..`; `total 16K` under `-h`); `-R` recurses depth first in listing order, child headers are `parent/child` (no doubled slash), symlinked directories are not followed. `total`, headers and blank lines are bare text records; entries stay `PsBash.LsEntry`. **`-l` columns** (`LsLongFormat`, pure; oracle GNU 9.4): per listing block (each directory section and the operand-file block independently) the link count and size are right-aligned and owner/group left-aligned to the widest entry, one space between columns (`-h` sizes too; no fixed 8-wide size); the date is `Mon dd HH:mm` for a file modified within the last six months (GNU's 15778476 s) and not in the future, else `Mon dd  yyyy`. The widths are laid out at emit time and baked into each `LsEntry.BashText` (the ps1xml view just renders `BashText`). **Link counts are real**: Unix reads `stat %h` in the same call that fetches owner/group; Windows reads `nNumberOfLinks` of an open handle (`FileIdentity.TryGetLinkCount`, `-l` only) — NTFS reports 1 for a directory, where Linux shows 2 + the number of subdirectories (documented divergence; a symlink always shows 1). Known gap: owner/group on Windows are both `$env:USERNAME`.

**Batch 7 (du, tree, column, gzip, tar, md5sum/sha1sum/sha256sum).** Same `Plan`/`ScanArgs` seam (`<Cmd>ArgScanTests`; `ChecksumBehaviorTests`, tar behaviour tests in `InvokeBashTarCommandTests`). Usage-error exit status is per tool and oracle-checked: **1** for du, column (util-linux), gzip and the checksums; **64** (EX_USAGE) for tar *parse* errors while tar's *semantic* errors (no mode, two modes, empty archive, bad `--strip-components`) are **2**; tree exits 1. `tree` is the Steve Baker package and is NOT installed in the WSL oracle, so its table follows tree(1) 2.1 (documented divergence risk). Valid-but-unsupported is always 2. Notable rules and fixes:
- **du**: the per-letter bundle decoder used to swallow every unknown letter (`du -z d` ran) and ignored a dangling/non-numeric `-d`; now GNU usage errors. Every option of du 9.4 is implemented (`runtime-command-reference.md`); none is refused.
- **tree** (not getopt_long: long options do not abbreviate): `-L` below 1 / non-numeric is "Invalid level, must be greater than 0." (exit 1), `-I` joined/repeated/`|` alternatives, every directory operand is walked (only the first was), `-n` no-op; the rest of tree's option set refused.
- **column** (util-linux 2.39): `-s` is a SET of delimiter characters, `-o/--output-separator`, `-l/--table-columns-limit`, `-L/--keep-empty-lines` implemented; blank lines dropped unless `-L`; a short row is completed with empty cells (`x      y      `, it used to end early); ambiguity lists in util-linux table order (incl. `--columns`, `--table-*`, `--tree*`). Non-table mode stays a passthrough (util-linux fills terminal-width columns: divergence).
- **gzip**: the `long_options[]` order is the ambiguity order (`--s` = '--stdout' '--silent' '--synchronous' '--suffix'); `-h/-H/-V/-L` info options (`-L` used to compress silently), `-m/-M` accepted, dangling `-S` an error, `-10` = `-1` then the invalid `-0`; `-Z/--lzw/-b/--bits` refused. gunzip/zcat aliases unchanged.
- **tar**: every tar 1.35 long option is registered (per-letter `--X` oracle lists concatenated = argp order) so abbreviations and ambiguity match; everything not implemented is valid-but-unsupported. **Old-style first word** (`tar czf a.tgz d`, `xvf`, `cfC a.tar d f`) is normalised by `NormalizeOldStyle` before the scan (value letters `b C f F g H I K L N T V X` consume the following words in order; a bound direct-call decoy disables it). **`-C` is positional** and now works on create (`tar cf a.tar -C d f` archives `f`). Direct-call decoy `C` is `-c` or `-C DIR` as typed (`BashRuntime.TypedArguments`; Pester's `tar -xf $a -C $out`); from the transpiler every flag is single-quoted, so `-c` vs `-C` is case-exact.
- **md5sum/sha1sum/sha256sum** (`ChecksumEngine`): silent wrong output fixed — the printed name was the resolved ABSOLUTE path (now as typed; `/` for `\` on Windows; POSIX names with `\`/newline are `\`-escaped like coreutils), `printf x | md5sum` hashed `x\n` (stdin is now `RecordStreamText`: exact bytes), `--tag` and `-z` (NUL, no newline) were missing. Check mode follows coreutils 9.4: text/binary/BSD-tag lists, per-algorithm hash length, blank and `#` lines skipped, improper lines counted (`--warn` per line, `--strict` fails), `FAILED open or read` plus the stderr cause, `WARNING:` summaries, `--ignore-missing`, `no properly formatted checksum lines found`, list from stdin. Option-combination errors in GNU wording (`--warn` only when verifying, `--tag`/`-b`/`-t`/`-z` with `-c`).
**A flag the PowerShell binder rejects is a usage error with its status.** An unquoted `-O`/`-E`/`-I`/`-P`/`-W` is a
prefix of two common parameters, so the binder fails the statement before the cmdlet runs (`tr -O a b`): nothing set
the status, `$?` stayed 0, and the text was PowerShell's. The host reads the record as it is written, before the next
statement (`SdkWorker` error drain), and applies `PsBash.Core.UsageErrors.BindingFailure`: a single letter is getopt's
`CMD: invalid option -- 'O'` plus the usage hint, any other binding error keeps its text, and the status is the
command's usage status (1; 2 for builtins, grep, diff, ls, sort, tar). Oracle
`RuntimeCommandParityDifferentialTests.BinderRejectedFlag_IsAUsageErrorWithItsStatus`; mapping `Core.Tests/UsageErrorsTests`.
Known gap: such a record escapes the statement's own redirections (`2>/dev/null`, `2>&1`, `$(…)`), a PowerShell rule.

**Every command rejects an option it does not have.** INVARIANT: given an option it lacks, every command ps-bash maps
or implements writes a diagnostic to stderr, sets a failing status and does nothing else — it never runs, never
takes the word as an operand, a program, a command name or a capability, and never crashes. Guard
`Differential.Tests/UnknownOptionGuardTests` runs `NAME --bogus-xyz` for every name in `ModuleAliases.Names` ∪
`BashBuiltins.Names`; its allow-list holds only names bash itself lets through (`echo`, `true`, `:`, `false`, `test`,
`let`, `expr`) or that cannot run unattended, each with its reason. One primitive per kind:
- A GNU-style tool: the shared parser (`ArgParser` + `TryWriteParseError`; `WriteUsageError` for a usage error the
  cmdlet finds itself, e.g. `seq: invalid floating point argument: ‘x’`). A command that runs another command with its
  own arguments uses `OptSpecSet(requireOrder: true)` (getopt `"+"`: options end at the first operand, so `nohup ls -l`
  passes `-l` on); `seq` cuts at the first operand or negative number itself (`seq 2 -w 4` is an invalid float `-w`).
  Tools that are not getopt_long keep their host wording: gawk's usage text (stderr, 1), procps `ps`'s
  `error: unknown gnu long option` (1), Debian `hostname`'s message + usage on stdout (255), ncurses `tput`'s
  `invalid option -- '-'` + usage (2), debianutils `which`'s `Illegal option -X` (2), yq's `Error: unknown flag` (1).
- A bash builtin: `BuiltinOptions.FindInvalid` (bash's `internal_getopt`: the leading option words, up to `--`, a lone
  `-` or the first operand; `--help` is help; any `--word` is reported as `--`) and one report,
  `SCRIPT: line N: NAME: OPT: invalid option` + `NAME: usage: SYNOPSIS` (the `help -s` synopsis), status 2, nothing
  done. Cmdlets call `FileSystemHelpers.TryRejectBuiltinOptions`/`WriteBuiltinInvalidOption`; psm1 builtins
  `BashRuntime.BuiltinOptionError`; builtins the emitter writes (`read`, `export`, `local`, `readonly`, `enable`,
  `builtin` in `BuiltinOptions.EmittedBuiltins`, `set`, `cd`) emit `PsBuild.BuiltinInvalidOption` in place of the
  builtin (a word known only at run time: `PsBuild.RunTimeBuiltinOptionCheck`). Such a statement records its line
  (`PsEmitter.MayReportCommandNotFound`). `set --bogus` is a run-time usage error, not a refusal of the script.
  `local -Q` outside a function is `local: can only be used in a function` (1), as in bash; `caller` with no frame
  (`bash -c`) fails (1) before it reads its words.
- A pipeline's first stage runs in a child block (`PsBuild.PipefailStage`: `-Script { & { … } }`): PowerShell drops a
  `2>&1` in the top-level pipeline of a steppable pipeline, so `awk -Q 2>&1 | wc -l` printed the usage to the terminal.
  A stop that comes out of a stage's `Begin` (the downstream `head` closed first) keeps that stage's status.

**Migrating a command:**

1. Declare `static readonly string[]` valid-but-unsupported names (a `string[]` field keeps the
   collision guard's classifier scan working) and a `static readonly OptSpecSet`
   (`allowAbbrev: true, gnuInfoOptions: true` for GNU tools).
2. Add `internal static ParsedArgs ScanArgs(string[] args)` as the test seam.
3. In the cmdlet: `PrependDecoys` → keep the exact `--help`/`--version` early exits →
   `ScanArgs` → `TryWriteParseError` → `TryHandleInfoOptions` → read `Has/Last/Operands`.
   A value-bearing decoy (`touch`'s `D` for `-d`) is re-injected as the two elements `"-d", value`.
4. Before deleting the old scan, diff old vs new over an argv corpus (bundles, `--`, long forms,
   abbreviations, unknown and unsupported flags, lone `-`, dash operands after `--`) and check
   every divergence against GNU (`wsl bash`); pin the result as an expected-value table
   (`TeeArgScanTests`, `CpArgScanTests`, `MvArgScanTests`, `RmArgScanTests`, `MkdirArgScanTests`,
   `RmdirArgScanTests`, `LnArgScanTests`, `TouchArgScanTests`). Check the exit status too: set
   `usageExitCode:` only for tools whose GNU usage status is not 1. **Oracle-check the option
   TABLE itself** — batch 2 found ln and touch had no classifier at all (flags became link targets
   / file names) and that rmdir's "unsupported" `-Z`/`--context` do not exist in GNU 9.4.
5. Add the command to `OrderedArgCommands` and the guard map; add emitter tests.

## Escape Sequence Handling

ONE left-to-right scanner, `BashEscapes.Expand(text, EscapeDialect[, out stopped])`
(`src/PsBash.Cmdlets/BashEscapes.cs`), serves every builtin; the psm1
`Expand-EscapeSequences` / `BashRuntime.ExpandEscapeSequences` are the Echo-dialect wrapper.
The dialects differ exactly where bash's builtins do (oracle-checked, bash 5.2):

| Dialect (used by) | Octal | Also | `\c` |
|---|---|---|---|
| `Echo` (`echo -e`) | `\0NNN` only (0 + up to 3 digits); `\101` stays literal | `\xHH \uHHHH \UHHHHHHHH \e \E`; `\"` stays literal | stops ALL output incl. the newline |
| `PrintfB` (`printf %b` arg) | `\0NNN` and `\NNN` | as Echo | stops all output, including the rest of the format |
| `PrintfFormat` (printf format) | `\NNN` = 1-3 digits INCLUDING the first (`\0101` = `\010` + `1`) | `\xHH \u \U \e \" \' \?` | literal (not special) |

All dialects: `\\ \a \b \f \n \r \t \v`; an unknown escape keeps its backslash. `\0` yields a
real NUL char, which survives pipes, `tee` and `>` (`printf 'x\0' > f` is 2 bytes). `\xHH` / `\NNN` name
BYTES: a run of bytes >= 0x80 that is valid UTF-8 becomes that character (`EscapedTextBuilder` in
Transpiler; `printf '\xe2\x82\xac'` is U+20AC and every output boundary writes E2 82 AC, exactly bash's
bytes). A run that is not valid UTF-8 (a lone `\xe9`/`\351`, overlong, truncated) becomes one
escaped-byte marker per byte (U+DC80..U+DCFF), written back as the single original byte by every output
boundary — see "Raw bytes" below. `$'…'` is expanded by the
emitter's own `ExpandAnsiCEscapes` (Transpiler cannot reference Cmdlets; both go through the same
`EscapedTextBuilder`); it truncates the word at the first NUL, as bash's C strings do.

`tr` SETs are not a dialect of `Expand`: `BashEscapes.ExpandTrSet` does escapes, `[:class:]` and `a-z`
ranges in ONE pass so an escaped `-`/`[` stays a literal. `\NNN` is 1-3 octal digits, every other unknown
escape (`\q \x \e \c`) DROPS the backslash (oracle: GNU tr 9.4 — `tr '\q' X` translates `q`), and a lone
trailing backslash is literal plus `tr: warning: an unescaped backslash at end of string is not portable`
on stderr. How `tr` sees the record terminator is in `runtime-command-reference.md` (tr row).

`printf %b` reads the RAW argument text (not the int/double coercion used by `%d`), so `\0101`
keeps its leading zero.

### Raw bytes (escaped-byte markers) — implemented

ps-bash text is .NET `string` (UTF-16) end to end, but the data it carries is BYTES (`printf '\351'`,
`cat binary`, a native tool's output). One shared codec, `PsBash.Core.RawBytes`
(`src/PsBash.Transpiler/RawBytes.cs`, in the leaf assembly every layer references), makes the string a
lossless carrier — Python `surrogateescape` / Cygwin style:

- **Decode** (bytes to string): valid UTF-8 decodes normally; **every byte of an invalid sequence** (a lone
  `E9`, overlong `C0 80`, truncated `E2 82`, stray continuation byte, `FF`, a UTF-8-encoded surrogate)
  becomes one marker char `U+DC00 + byte`, i.e. `U+DC80..U+DCFF` (lone LOW surrogates).
- **Encode** (string to bytes): a marker char becomes the single original byte; everything else is UTF-8.
  `decode` then `encode` is the identity on ANY byte sequence (`RawBytesTests`: all 256 values, every
  two-byte pair, random and mostly-valid-UTF-8 inputs, arbitrary chunk boundaries).
- **Why a low surrogate, not the private-use area:** valid UTF-8 can never decode to a surrogate, so a marker
  cannot come from valid input and cannot be confused with text a user typed. The only residual case is a
  marker char that directly follows a HIGH surrogate: by definition that is a (valid) surrogate pair, a
  supplementary-plane character, and it encodes as such (U+10080 is `D800 DC80`, not byte 80). A *lone* high
  surrogate is not binary data and gets the standard U+FFFD. A marker can therefore only appear when some
  decoder produced it, or when string surgery splits an emoji — documented, not defended.
- The decoder is hand-written (`Utf8.ToUtf16` + `Rune.DecodeFromUtf8` for the maximal invalid subsequence):
  .NET refuses lone surrogates from a `DecoderFallback` ("String contains invalid Unicode code points").
  `RawBytes.Encoding` is the same codec as a normal `System.Text.Encoding` (code page 65001, stateful
  `Decoder`/`Encoder` across chunk boundaries, no preamble) for `StreamReader`/`StreamWriter`, `Console`,
  `ProcessStartInfo.Standard*Encoding` and PowerShell's `$OutputEncoding`.

The pipeline stays strings. Filters, transformers and the fused line-stream cores need no change: a marker is
an ordinary non-ASCII char to them (`LineStreamRawBytesParityTests` pins fused vs unfused), and valid UTF-8 text
is byte-for-byte what it was.

**Boundary list — converted** (each reads through `RawBytes` decode, or writes through `RawBytes` encode):

| Boundary | Where |
|---|---|
| File readers | `BashFileSystem.OpenRawReader` (no BOM sniffing, for byte-exact reads) and `OpenDocumentReader` (UTF-8 BOM skipped, UTF-16 BOM honoured — the long-standing "BOM is transparent" policy of the line tools and whole-document parsers); `ReadTextLines/ReadLines/ReadAllText*`; `head`/`tail` readers, `wc`, `strings`, `base64 -d FILE`, `tar -O` |
| `cat` | Reads a **binary** file (NUL in the first 8 KB, the grep/rg heuristic) byte-exactly — no CRLF rewrite, no BOM strip — via `ReadTextLines(exactIfBinary: true)`; a text file keeps the CRLF/BOM-transparent policy. The fused `CatFileStage` makes the same call. `split` always reads exactly |
| Stdin of a simple command (`cmd < file`) | `Invoke-BashCat file \| cmd` (exact records, a missing final newline kept; a native / unmapped consumer gets `ForEach-Object { Get-BashText $_ }` text). `Get-Content` remains for compound redirects (`while read … done < f`, `$(<f)`) where text lines are the contract |
| Script text | script file and piped-stdin script (`Program.cs`), `TranspileCache` (hash key, disk entries), IPC request bodies |
| Escape producers | `BashEscapes` (`printf` format / `%b`, `echo -e`), the transpiler's `$'…'` (`EscapedTextBuilder`), `tr` SET `\NNN` (a range such as `\200-\377` works: markers are consecutive) |
| Native children | `Console.OutputEncoding = RawBytes.Encoding` in the host (PowerShell decodes a native command's stdout with it, so `findstr . bin` keeps its bytes; also `$(...)` of native output); `$OutputEncoding` set in the runspace (`SdkRunspace`) for text piped INTO a native stdin; `BashRuntime.RunChildProcess` (`StandardOutput/ErrorEncoding`, used by `bash -c` and the tool wrappers) |
| IPC | `HostProtocol` frames (stdout, stderr, request body/path/argv/ENV, sentinels): every base64 payload is `RawBytes.GetBytes` / `GetString` |
| Console | `RawConsole.Install()` (host + launcher): `Console.OutputEncoding` = the codec, so `Console.Write(line)` writes a marker as its byte. The PTY byte pump already moved raw bytes |
| File writers | `Invoke-BashRedirect` (`>`, `>>`), `tee`, `split`, `sort -o`, `uniq OUTPUT`, `sed -i`, the `less` temp file, the psm1 process-substitution temp file and `Write-BashFileText` (via `BashRuntime.WriteRawText`), the failure-tee log |
| Byte consumers | `wc -c` (`RawBytes.GetByteCount`), `cut -b`, `head -c` / `tail -c`, `base64` encode and decode (`-d` writes the decoded bytes exactly — it used to drop a final newline), `md5sum`/`sha1sum`/`sha256sum` (stdin), `gzip` (see below), `jq @base64`/`@base64d` |
| `gzip` | `-c` emits the EXACT compressed bytes (the old base64 detour is gone), `-d`/`zcat` output is the exact decompressed bytes, and with no file operand the pipeline is the input (`gzip -c f \| gzip -dc`) |

**`wc` follows GNU in a UTF-8 locale** (oracle-checked): an invalid byte counts toward `-c` only — it is not a
character (`-m`/`-L`) and neither starts nor ends a word (`printf 'a\xffb c' \| wc` = 2 words, 4 chars,
5 bytes; `printf '\xe9\n' \| wc -w` = 0). A UTF-8 BOM is counted (`wc -c` is the file's size).

**Deliberately left, with reason:**

- **argv and environment of a native child.** The OS passes UTF-16 (Windows) or re-encodes (Unix); a marker
  cannot become a raw byte there. Values with markers are not honoured by native children.
- **File names with invalid bytes**, same reason.
- **Launcher stdin (forwarded, with limits).** A redirected launcher stdin is the stdin of a `-c` command:
  streamed to the host as raw-byte `STDIN:` frames (HostProtocol `STDIN-FEED:1` header, `<<<STDIN-EOF>>>`) once the host
  asks for it (`<<<STDIN-WANTED>>>`, at the command's first read of that stdin), decoded through `RawBytes` into LINE records (a missing final newline is an exact
  record), pulled lazily through a `StdinCursor` bound to `$global:__BashStdIn`; the frame pump is bounded
  (back-pressure reaches the launcher). Only scripts whose transpile can read stdin forward anything
  (`BashTranspiler.TranspileWithLauncherStdin`), so a command that ignores stdin never blocks on an open pipe.
  A script whose readers all have an input of their own (`read x <<< q`, `echo q | { cat; }`, `{ read x; } < f`) never asks,
  so `while read -r f; do ps-bash -c '...'; done < list` keeps its list (model: `models/races/stdin-on-request.kdl`). Known
  limits, both unlike bash: once asked, the launcher forwards ALL of its stdin, also for one `read`; and a program is
  fed whether it reads or not. Such a script in such a loop needs `< /dev/null`.
  Not forwarded: a piped *script* (`cat s.sh | ps-bash` reads the script from stdin, as before), the interactive
  shell; function bodies read their own pipe, not the shell's stdin. `PSBASH_NO_STDIN_FORWARD=1` disables.
- **Record terminator.** The framed IPC stream ends each record with LF on every platform (it was
  `Environment.NewLine`, i.e. `\r\n` on Windows). Evidence: bash and Git Bash write LF into files and pipes, and a
  Windows console renders LF as a newline by itself, so CRLF served no consumer. In-process callers and the
  interactive PTY keep the platform newline.
- **Regex `.` matches a marker as one character**; GNU in a UTF-8 locale does not match an invalid byte.
  `printf '%5s'` / `${#x}` count a marker as one character.
- **`$HOME/.psbashrc`, history, config, AI assist** — text, not data; unchanged.
- **`read` / interactive typing** — keyboard text; the interactive PTY path is a raw byte pump already.
- **`sed -i` / whole-document parsers** (`jq`, `yq`) keep the BOM-tolerant document reader.

Tests: `RawBytesTests` (codec), `HostProtocolRawBytesTests` (frames), `RawBytesCmdletTests` (round trips,
counters, gzip/base64/split), `LineStreamRawBytesParityTests` (fused lane), `RawBytesEndToEndTests` (the
built `ps-bash.exe` writes bytes; native child `findstr`), `RawBytesDifferentialTests` (41 bash-oracle cases,
cassette-replayed).
## Temp File Strategy

All temp files are written under a `ps-bash/` subdirectory of a temporary folder: the host's own (`HostTempPath`) for what
outlives a command, the caller's (`ShellTmp.Scratch`) for `mktemp` and process substitution. Both follow `TempFolder`; see
`paths.md` "Folders that a variable names". Never call `Path.GetTempPath()`.

### ModuleExtractor

Path: `ps-bash/module-{version}-{hash}/` (hash = first 12 hex of the embedded content's SHA-256). A Windows process with
administrator rights: `%ProgramFiles%\ps-bash-modules\module-{version}-{hash}\` (`host-lifecycle-contract.md`, Runtime Directory).

Extracts the embedded module files (`PsBash.psd1`, `PsBash.psm1`,
`PsBash.Format.ps1xml`, the cmdlet DLLs) from the assembly's manifest resources into a
content-stamped directory. A `.extracted` marker file (holding the hash) signals that
extraction completed successfully; a marker with a different hash is deleted and the files
are re-extracted.

**Invariant: a published file is never rewritten in place.** Another host process may have the cmdlets DLL
memory-mapped from this directory; truncating it is a SIGBUS on macOS/Linux and a sharing violation on Windows.
Every file (the marker too) goes through `ModuleExtractor.PublishFile`: staged as `.{name}.{guid}.tmp` in the same
directory, then renamed over the destination (Windows, destination in use: the old file is renamed aside first). A
destination already holding the same bytes is left alone. Guard: `Core.Tests/ModuleExtractorPublishTests`.

Old directories: every process holds `{dir}/.inuse` open shared for its life. Once per process,
`PruneStaleExtractions` removes each other extraction whose `.inuse` it can open exclusively
(flock on Unix); a directory without `.inuse` (an older release) only after 7 days and, on
Windows, only when none of its DLLs is loaded.

### Host Worker

Path: `ps-bash/module-{version}/`

Uses the same version-stamped directory as `ModuleExtractor`. The host process
loads the extracted module into its runspace before executing transpiled scripts.

### Invoke-ProcessSub

Path: `ps-bash/proc-sub/psub-{random-filename}`

Used for process substitution (`<(command)`). Creates a temp file with a random name,
streams the scriptblock's output into it as it is produced (`ProcessSubFileWriter`), and
returns the path. On error, the temp file is cleaned up. On success, the caller is
responsible for cleanup (`psub-*` files older than 5 minutes are reaped on the next call).
The directory is also `mktemp`'s default; its files are never reaped (they are the script's),
and the host removes only its empty subdirectories older than 10 days.

## Adding a New Command

> **Default: write a binary cmdlet**, not a psm1 function — `src/PsBash.Cmdlets/InvokeBash{Name}Command.cs`,
> using the `BashRuntime` helpers below. Reach for a psm1 function only when the command
> needs runspace/script scope a static cmdlet cannot hold (the job-control case above).
> Either way you still add the emitter switch case (`PsEmitter.TryEmitMappedCommand`),
> the `Set-Alias` in the psm1, the `BashFlagSpecs.json` entry, and the reference-table row.
> Check the colliding-flag rules in
> [runtime-migrated-cmdlets.md](./runtime-migrated-cmdlets.md) **before** picking flag
> letters — a bare `-e`/`-i`/`-o`/`-p`/`-w` hard-crashes the binder and `-c`/`-d`/`-v` is
> silently swallowed.

The psm1-function recipe (for the rare case that is the right answer):

1. **Define the function** following the naming convention `Invoke-Bash{Name}`.

2. **Choose an arg parsing strategy**:
   - Simple boolean flags: use `ConvertFrom-BashArgs` with `New-FlagDefs`.
   - Value-bearing flags: use the manual while loop pattern.

3. **Collect pipeline input** at the top of the function:
   ```powershell
   $Arguments = [string[]]$args
   $pipelineInput = @($input)
   ```

4. **Pick the record kind**: a filter passes original objects through (preserving typed
   properties like LsEntry.Name); a transformer emits fresh text. Split multi-line items
   defensively and honor the missing final newline (see Pipeline record kinds).

5. **Support file mode** if applicable: use `Resolve-BashGlob` on operands, read files
   with BOM-aware UTF-8 decoding, normalize `\r\n` to `\n`.

6. **Emit output** using the right function:
   - `Emit-BashLine -Text $s` for text output (splits on `\n`, one object per line)
   - `New-BashObject` for typed objects (LsEntry, CatLine — single-line, preserves type)

7. **Register the alias** at the bottom of the module:
   ```powershell
   Set-Alias -Name 'foo' -Value 'Invoke-BashFoo' -Force -Scope Global -Option AllScope
   ```

8. **Add help and completion metadata** to `$script:BashHelpSpecs` and
   `$script:BashFlagSpecs`.

## `install` Command

`Invoke-BashInstall` copies files and sets attributes, with special handling for
in-use binaries on Windows.

### Supported flags

| Flag | Description |
|------|-------------|
| `-d` | Create directories |
| `-D` | Create leading path components |
| `-m` | Set mode (tracked, not enforced on Windows) |
| `-v` | Verbose output |
| `-s` | Strip (no-op on Windows) |
| `-t` | Target directory |
| `-S` | Swap suffix (default: `.old`) |

### Windows binary swap

When the destination file already exists and is locked:

1. Move existing file to `{dest}{suffix}`
2. Copy new file to destination
3. Schedule deferred deletion of the old file (via `MoveFileEx` with `MOVEFILE_DELAY_UNTIL_REBOOT`)

This reproduces the Unix `install` behavior where a running binary can be replaced
because the inode remains open; on Windows the equivalent is rename-then-copy.
