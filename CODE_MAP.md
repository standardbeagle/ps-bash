# CODE_MAP — ps-bash structural index

Evergreen nav map (loaded every session — keep small; edit on structure moves only). Detail → `docs/specs/*`.

## Pipeline

`bash → BashLexer → BashParser → AST → PsEmitter → BashTranspiler` (**PsBash.Transpiler**)
`→ IpcWorker` (**Core**) `→ ps-bash-host` (**Host**: SdkWorker, one SDK runspace) `→ Invoke-Bash*` (**Module** psm1 + **Cmdlets**).
Launcher `ps-bash.exe` (**Shell**) talks IPC to `ps-bash-host.exe` (**Host**).

## Projects

| Project | Role | Key files |
|---|---|---|
| **Transpiler** | bash → PS | `Parser/BashLexer.cs`, `Parser/BashParser{,.Simple,.Words}.cs`, `Parser/Ast/*`, `Parser/PsEmitter{,.*}.cs`, `Parser/FusedLane.cs`, `Parser/PsBuild{,.*}.cs`, `Transpiler/BashTranspiler.cs` |
| **Core** | IPC + module plumbing | `Runtime/IpcWorker.cs`, `Runtime/ModuleExtractor.cs`, `Runtime/Compaction/*`, `Runtime/Ipc/*` |
| **Host** | SDK runspace + interactive shell | `Runtime/{SdkRunspace,SdkWorker,WorkerPool}.cs`, `Resources/SdkRunspaceSetup.ps1`, `Shell/*` (LineEditor, CompletionEngine, …) |
| **Cmdlets** | ~100 binary `Invoke-Bash*` (**commands live here**) | `*Command.cs`, `Args/*`, `LineStream/*`, `BashRuntime{,.*}.cs`, `FileSystemHelpers{,.*}.cs`, `Media/*` |
| **Module** | psm1: aliases, BashObject, job control | `PsBash.psm1`, `BashFlagSpecs.json` (single flag-spec source) |
| **Shell** | AOT launcher | `Program.cs`, `Args.cs` |
| **Testing** | harness | `CanonicalEnv`, `PsBashRunner`, `ProcessSpawn` |

Tests: `*.Tests`, `Differential.Tests` (bash oracle), `Canary.Tests`, `Escalation.Tests`.

## Where to find X

- **bash cmd → cmdlet**: `PsEmitter.TryEmitMappedCommand` (passthrough only).
- **Emitted PS text** (quoting incl. Unicode quote/dash marks, exit-code, `[void]`, splat): `Parser/PsBuild{,.*}.cs` — never hand-concat in PsEmitter (guard `PsQuoteMarkGuardTests`). Bare-or-quoted for number-shaped words (`1e5`, `08`): `Parser/PsNumberLiteral.cs` only. Bash quote removal on raw text: `Transpiler/BashQuoting.cs`.
- **Variables, arrays, assignment (emission)**: `Parser/PsEmitter.*.cs`: `Variables` (`$x`, `${x...}`), `Arrays` (literals, elements, slices), `Assignments` (`x=v`, `x=v cmd`), `Declare` (`local`/`declare`/`readonly`/`export`), `Namerefs`, `VariableTables` (what the emitter knows of each name; subshell/function scope); their PS text `PsBuild.Variables.cs`, `PsBuild.Arrays.cs`. A guard that reads these sources: `PsBash.Testing/EmitterSources.cs`.
- **Bash data never becomes PS code** (psm1 builds no code from values; unparseable text runs as PS only via `Transpiler/PowerShellFallback.cs`): guard `BashDataNeverCodeGuardTests`. Spec `emitter-strategy.md` §Bash data never becomes PowerShell code.
- **Command flags**: `Cmdlets/*Command.cs`; shared argv parser `Cmdlets/Args/{ArgParser,OptSpec,ParsedArgs}.cs` + emitter opt-in `PsEmitter.OrderedArgCommands`.
- **Destructive FS / spawn**: `FileSystemHelpers.Destructive.cs` (`Delete*Force`, `ClearReadOnly`); `BashRuntime.ChildProcess.cs` (`RunChildProcess`).
- **Operand names; what a failing command says**: `FileSystemHelpers.Operands.cs`; `FileSystemHelpers.Diagnostics.cs` (errno texts, usage and option errors).
- **`=~` (POSIX ERE, never .NET regex)**: `PsEmitter.BuildEreWord` → `PsBuild.EreTest` → `BashPatternMatch.EreTest` → `Parser/BashEre*.cs` (guard `EreNoDotNetRegexGuardTests`). Spec `regex-ere.md`.
- **Words (emission)**: several parts as one string `Parser/PsEmitter.WordJoin.cs`, braces `PsEmitter.BraceExpansion.cs`, word splitting `PsEmitter.Fields.cs`.
- **Glob**: `PsEmitter.IsGlobWord` (`PsEmitter.Globs.cs`) → `ConvertToBashGlobCommand.cs` → `BashGlob.cs`; shopt in `InvokeBashShoptCommand`.
- **Any bash pattern** (glob, case, `[[ == ]]`, `# % / ^ ,`, GLOBIGNORE, compgen -X): ONE compiler `Parser/BashPattern.cs`, runtime facade `Cmdlets/BashPatternMatch.cs`, emitted via `PsBuild.Pattern*` (`PsEmitter.Patterns.cs`); guard `PatternCompilerGuardTests`. Spec `emitter-strategy.md` §Bash patterns.
- **Pipeline records → lines** (`printf a` is a piece, not a line): `Cmdlets/LineAssembler.cs` in every line consumer; a record's lines only via `BashRuntime.SplitRecord`, its bytes only via `BashRuntime.RecordBytes` (`Transpiler/StdoutRecord.cs`; guards `RecordSplitGuardTests`, `RecordBytesGuardTests`). Spec `runtime-functions.md` §Partial lines.
- **Redirects, stdin (emission)**: output redirects, descriptor table `Parser/PsEmitter.Redirects.cs` + `PsBuild.Redirects.cs`; what a command reads (`<`, here-documents, stdin scope) `PsEmitter.Stdin.cs` + `PsBuild.Stdin.cs`; a command-less `exec` `PsEmitter.ExecRedirect.cs`.
- **Loops, trap DEBUG (emission)**: `for`, `while`/`until`, `select`, `while read`, `break N` labels `Parser/PsEmitter.Loops.cs`; the action before each command `PsEmitter.DebugTrap.cs`, whether a unit sets one `PsEmitter.DebugTrapMode.cs`.
- **Redirect's script block** (`{ ...; } 2>x`, `while ... done <f`): `PsEmitter.RedirectGroup` only (passes a `return` on; guard `RedirectGroupGuardTests`).
- **Compound-command stdin**: `PsEmitter._inStdinScope`, `PsBuild.StdinScope`, `Parser/StdinReaders.cs` (words via `PsEmitter.StdinOperands`, quote-removed), "does it read stdin?" probe `Parser/PsEmitter.StdinProbe.cs`, `Cmdlets/SharedStdin.cs`; natives get it as process stdin via `Cmdlets/NativeStdinBridge.cs`; a job host / `nohup` child via a held lease (`HoldFor`) and `Transpiler/Platform/PipeHandoff.cs`.
- **Launcher stdin into `-c`**: `Shell/Program.cs`, `Ipc/LauncherStdinPump.cs`, `HostProtocol.Stdin.cs` frames, `Server/LauncherStdinFeed.cs`, `Transpiler/StdinCursor.cs`.
- **Pipelines (emission)**: stages and their status `Parser/PsEmitter.Pipelines.cs`; the fused call `PsEmitter.FusedPipeline.cs`.
- **Fused pipeline**: `FusedLane.cs` → `InvokeBashFusedPipelineCommand.cs` → `LineStreamStages.cs` + `LineStream/*`.
- **External-tool wrapper** (psav/ffmpeg ref): `InvokeBash{Tool}Command.cs` + `Media/*` (plan first, run second).
- **Size arguments** (`du -B 1M`, gnulib `xstrtol` / `human.c`): `GnuSizeNumber.cs`, `GnuBlockSize.cs`.
- **A large command** (`InvokeBash*Command.cs` keeps arguments and flow): **ls** `LsListing.cs` (layout), `LsEntry.cs`; **find** `FindExpression.cs`, `FindWalker.cs`, `FindSink.cs`; **tar** `TarArchive.cs` (read), `TarExtract.cs`, `TarCreate.cs`; **ps** `PsProcessSource.cs`, `PsFormat.cs`; **grep** `GrepSearch.cs` (match, print), `GrepFileSearch.cs` (operands, walk); **rg** `RgRun.cs`, `RgSearch*.cs`; **awk** `AwkMachine{,.Builtins}.cs`.
- **diff**: `DiffEngine.cs`, `DiffFormat.cs`, `DiffPlan.cs`. **jq**: `Jq*.cs`. **sort**: `SortEngine.cs`. **cut**: `CutPlan.cs`. **uniq** (which lines are equal, which runs print): `UniqRuns.cs`, for the cmdlet and the fused lane. **sed** script parser `InvokeBashSedCommand.Script.cs`, engine `SedEngine.cs`, files `SedFiles.cs`, delimited text (address/`s`/`y`): `SedDelimited.cs` only, regex compile `SedRegex.cs`, escapes `SedEscape.cs`. **GNU regex → .NET** (sed/grep/expr/find): `GnuRegex.cs` only.
- **Completion**: `Shell/CompletionEngine.cs` → `TabCompleter`. **Aliases**: `Shell/AliasExpander.cs`. **History `!!`** (REPL + `history -p`): `Transpiler/HistoryExpander.cs`.
- **AI assist**: `Shell/CommandAssist*.cs`. **z/zi**: `Shell/SqliteFrecencyStore.cs`.
- **Compact output**: `Runtime/Compaction/OutputCompactor.cs`, one command's frames `CompactedOutputWriter.cs`.
- **One command in the host**: `Host/Runtime/SdkWorker.{RunCommand,Output,Environment}.cs` (status, where its output goes, the shell it starts in).
- **Host startup / autoload**: `SdkRunspace.cs` + `SdkRunspaceSetup.ps1`; cold start `RunspaceTemplate.cs`, `EnginePrimer.cs`, trace `Server/StartupTrace.cs` (spec `host-lifecycle-contract.md` §Cold start).
- **Script policy (AppLocker, App Control), creating a runspace**: `Cmdlets/ScriptPolicy.cs` only (guard `ScriptPolicyGuardTests`). Spec `host-lifecycle-contract.md` §Script policy.
- **Host must survive input** (recursion bound, host log, stuck-command poison): `Parser/NestingGuard.cs` (every recursive descent enters it), `Host/Server/HostLog.cs`, `Host/Runtime/StuckCommandWatchdog.cs`. Spec: `host-lifecycle-contract.md` §No input may take the host down.
- **Who holds a file open** (Windows, for an error message): `Cmdlets/RestartManager.cs`, then `WindowsHandleScan.cs`; asked by `FileTransfer.cs` (`LockHolders`) and `WindowsFileLockers.cs`.
- **Child process + tree (spawn/kill/suspend/identity, Job Object / pgroup)**: `Transpiler/Processes/JobProcess*.cs`; cmdlet children reach it via `Cmdlets/ChildStdio.cs` (`SpawnedChild.KillTree`). Spec: `background-jobs.md` §6, `stdio-messaging.md` §4.6.
- **Embedding lends its terminal to programs** (vim/htop in an in-process session): `Transpiler/HostTerminal.cs` + `Cmdlets/HostTerminalLookup.cs` (lookup hook, `WritesToHost`). Spec `host-terminal.md`.
- **Nested shell (`bash -c`, `#!` script) in the host**: `Cmdlets/NestedShell.cs` (from `InvokeBashBashCommand`), store `ScalarOverlay.ForShell`, per-shell tables `BashShellState.ShellNameTables`, `$$` `BashRuntime.ShellPid`. Spec `executor-slots.md` §5.
- **Background job (`cmd &`) in its own host process** (`-Isolated` jobs = `PsEmitter.JobNeedsOwnProcess`; `PSBASH_BG_MODE=process|inproc` overrides; `BashBgJobTable.WantsOwnProcess`): `Host/Runtime/BashJobProcess.cs` + `JobHostSpares.cs`, state copy `Cmdlets/BashStateSnapshot.cs`, `kill` routing `Transpiler/BackgroundJobTable.cs`. Spec: `background-jobs.md` §11.
- **Live job output / output channels + credit**: `Transpiler/Stdio/OutputMux.cs` (attached in `SdkWorker.Output.cs`), live-job marking `Parser/PsEmitter.LiveJobs.cs`, `Cmdlets/BashJobOutput.cs`. Spec: `stdio-messaging.md`, `background-jobs.md` §12.
- **Daemon / IPC / pool / nesting / spawn lock**: `IpcWorker.cs` (send, retry, report), `Ipc/*` (`HostConnector.cs` = find, start, replace a host, model `models/races/host-reuse.kdl`; `ExecutorSlots.cs`; `HostExchange.cs` = one request and its frames; `HostLivenessWatchdog.cs`; wire format `HostProtocol*.cs`; `WindowsHostSpawn.cs` = no handle inheritance, `HostSpawnLock.cs`), `WorkerPool.cs`; daemon ends with its session = `Host/Server/SessionAnchorWatcher.cs`. Spec: `host-lifecycle-contract.md`.
- **Workspace cache**: `Cmdlets/WorkspaceCache.cs` (small files' bytes, LRU; hits checked against a stat, or the directory listing for a tree search on Windows; own writes also notify), used by `BashFileSystem.OpenRead`. Parallel scanning: `Cmdlets/ScanAhead.cs`. Directory listings are never cached. Spec `workspace-cache.md`.
- **Starting a resolved program file** (`#!` on Windows, no x-bit, PATHEXT): `Transpiler/ProgramFile.cs` `Plan` at every site (guard `ProgramFileGuardTests`). Spec `program-files.md`. A Windows `.cmd`/`.bat` always through `cmd.exe` with `Transpiler/Processes/BatchFile.cs` quoting (§Batch files).
- **Arithmetic** (`$(( ))`, slice bound, indexed subscript, `unset 'a[i]'`, `declare -i`): ONE evaluator `Parser/BashArithmeticParser.cs` + `Cmdlets/BashArith.cs` via `Invoke-BashArith`; the only shortcut is `BashArithmeticParser.TryPlainDecimal` (PS: `PsBuild.ArithPlainDecimal`/`ArithValue`). Guard `ArithmeticOperandGuardTests`. Spec `emitter-strategy.md` §One arithmetic evaluator.
- **Bash variable by name** (scalar = store only, array = PS var only): `Cmdlets/BashVariableLookup.cs`; loops bind the store (`PsBuild.SetShellScalar`). Guard `ShellVariableStorageGuardTests`. Grown dense array = persistent `Cmdlets/BashVector.cs` via `BashIndexedArray` (test `IList`, not `object[]`). Spec `environment-model.md` §8.
- **In-process job's own scalars** (copied at `&`, keyed by its runspace): `Transpiler/ScalarOverlay.cs`; its `$env:` = `Cmdlets/JobEnvironmentProvider.cs`; programs via `Cmdlets/JobProgramLookup.cs`. Spec `background-jobs.md` §3.
- **Reserved-name case** (`path` is not `PATH` on Windows): `Transpiler/BashNameCase.cs`; mapped in AST ctors + by-name primitives, printed via `ToBash`/`ToBashText`. Spec `environment-model.md` §12.
- **Export attribute / a child's environment**: `Transpiler/ShellExports.cs` (the table + `RemoveUnexported`), `Cmdlets/BashVariableStore.cs` (`ApplyTo`, `GetExported`), emitted via `PsBuild.MarkExported`/`TempExportBegin`. Spec: `environment-model.md`.
- **A session's secrets** (embedding: never in the process env, granted to children, listed masked): `Transpiler/ShellSecrets.cs`, host setup `Cmdlets/ShellSecretsSession.cs`. Spec `environment-model.md` §13.
- **Paths**: out to the script `Transpiler/BashPath.cs` (`ToShell` → `C:/x`; PS `BashRuntime.ToShellPath`), in `RuntimePath`/`WindowsPath` (`NormalizeOperandPath`, `BashRuntime.MapPath`) — never a separator `Replace` (guard `PathMappingGuardTests`). Spec `paths.md`.
- **Device names** (`/dev/stdout`, `/dev/null`, `/dev/fd/N`, …): `Transpiler/DevicePath.cs` `Classify` is the only list; choke points `RedirectFileWriter.OpenFile` / `BashFileSystem.OpenRead` → `Cmdlets/DeviceStreams.cs`, never a file (guards `DevicePathGuardTests`, `DeviceChokePointTests`). Spec `paths.md` §Device names.
- **Warning about a system setting** (`PSBASH_NO_WARN`): `Transpiler/SystemWarnings.cs` (ids, text), `Core/Runtime/StartupWarnings.cs` (launcher, once per user). Spec `system-warnings.md`.
- **Canonical name** (`readlink`, `realpath`; links followed per component): `Cmdlets/CanonicalPath.cs`; name quoting in messages `Cmdlets/GnuQuote.cs`. Spec `paths.md` §Canonical names.
- **Bytes vs text**: `Transpiler/RawBytes.cs` at every text↔bytes boundary — never `Encoding.UTF8` on data; streams `Cmdlets/ByteRecordStreams.cs`. CRLF in line readers (the CR of a CRLF ending is dropped): `Transpiler/CrLf.cs` via `BashRuntime.SplitRecord` (`SplitRecordExact` for byte copiers).
- **OS/arch-dependent facts** (signal numbers + wait status, `struct stat`, system tool paths/`/bin/sh`, parent pid/zombie/pgroup/uid/umask, winsize `ioctl`, termios, AF_UNIX path budget): `Transpiler/Platform/` only (`OsSignals`, `PosixStat`, `SystemTools`, `ProcessInfo`, `TerminalIoctl`, `TermiosLayout`, `UnixSocketPath`); guards `OsSignalsGuardTests`, `PlatformDependencyGuardTests`, `PlatformProbeGuardTests`. Spec `platform-dependencies.md`.
- **Embedded DLL extraction**: `ModuleExtractor.cs` (list = `EmbedCmdletsDll` in `PsBash.Core.csproj`).
- **Strata**: `src/Strata.props`.

## Specs & rules

Specs index: `docs/specs/README.md` (read on demand, never `@`-link). Path-scoped rules in `.claude/rules/` load by glob.
