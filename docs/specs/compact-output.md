# Compact Output Specification

An opt-in mode for agents and CI: a non-interactive command's output without the text that tells nothing. Off by
default. The rules below come from replaying recorded agent sessions
([report](../testing/agent-call-corpus-report.md)).

Source files:
- `src/PsBash.Core/Runtime/Compaction/FilterEngine.cs` — the rules and the choice of a filter (pure, no I/O).
- `Compaction/OutputCompactor.cs` (cutting a failure, what counts as error text), `CompactionText.cs` (lines, runs),
  `FilterStage.cs`, `FilterLibrary.cs`, `Filters/*.json` (built-in filters).
- `Compaction/CompactedOutputWriter.cs` — buffers the frames and prints the result; `IpcWorker.cs` makes one per command.
- `src/PsBash.Transpiler/Parser/CompactCommandChain.cs` — recognizes `git add … && git commit … && git push …`.
- `src/PsBash.Shell/Args.cs`, `Program.cs`, `CompactOverridePolicy.cs` — flag → env, launch-time override.

---

## 1. Enabling it

| Surface | Effect |
|---------|--------|
| `--compact-output` / `--caveman` / `--wenyan` | enable (the latter two are aliases) |
| `--no-compact-output` | disable, even if the env var is set |
| `PSBASH_COMPACT_OUTPUT` | enable when truthy (`1`/`true`/`yes`/`on`, via `EnvFlags.IsTruthy`) |
| `PSBASH_COMPACT_COMMAND` | the command as the user typed it; the filter is chosen by it |
| `PSBASH_COMPACT_ROUTE` | internal opaque route selected by the launcher from a parsed command shape |

**Precedence:** the CLI flag wins over the env var. `Program.cs` resolves
`shellArgs.CompactOutput ?? EnvFlags.IsTruthy("PSBASH_COMPACT_OUTPUT")` and re-writes
`PSBASH_COMPACT_OUTPUT=1|0` so downstream layers read one stable switch.

**Scope:** only the non-interactive path (`IpcWorker.QueryAsync` — i.e. `-c`, stdin
pipe, script file). The interactive REPL is unaffected.

---

## 2. The rules (`FilterEngine.Apply`)

1. **A success keeps every line**, however long, except lines a filter for that program knows as noise. The text is what
   was asked for: cutting `cat`, `sed -n` or `grep` output cost agents lines they used later.
2. **A failure never loses its error text** (`OutputCompactor.IsErrorText`), whatever a filter says.
3. **The result is never longer than the output.** If it would be, the output is passed on byte for byte, each frame to
   its own stream. There is no header and no stream prefix: the exit status is the process's own.

Stages:

- **Lines.** Frames are cut at `\n`; text without a newline goes on in the next frame of its stream.
- **Filter** (§3), if the command is one program with a filter.
- **Runs.** A run of equal lines of one stream becomes the first line and `[the line above N more times]`, where that is
  shorter.
- **Cut**, only for a failure (status ≠ 0, or the idle timeout) of a program with a filter, of more than 120 lines: the first 30, the last 60, and
  every error line with 2 lines before and 6 after it, in order. Each gap reads `[N lines left out]`.

A failure of anything else keeps every line: `cat a; grep x b` fails when `x` is not found, and its text is what was
asked for.

When lines of a failure were left out, the whole output is saved to a file, named on the last line:
`[full output: …/tee/….log]`.

## 3. Filters

A filter (`Filters/*.json`, user and project folders through `FilterLibrary`) names a program and its first arguments. It
applies only when the output is that program's alone: a single simple command, after any `cd DIR &&` and with at most a
`2>&1`. A pipeline, a list or another redirect has no filter.

Built-in filters only have `skip` rules, for progress and restore lines, passed tests, hints and blank lines. There is
none for `git diff` or `git log`. `git status` without arguments runs as `git status --porcelain=v1 -b`.

A user's filter may also use `keep`, `replace`, `matchOutput` (success only) and templates; rules 2 and 3 still hold.
`onFailure` without `{{body}}` is printed before the output, not in place of it. A pattern that is invalid or runs out of
time drops no line, and where a filter fails altogether the output is passed on as it was.

The launcher recognizes a literal `git add … && git commit … && git push …` and sets `PSBASH_COMPACT_ROUTE`; its filter
drops git's progress lines and keeps the commit's name and the server's answer. Expansions, redirects, environment
prefixes, other operators or more commands do not match.

## 4. How it runs

When `PSBASH_COMPACT_OUTPUT` is truthy, `IpcWorker.QueryAsync` buffers every response frame and `CompactedOutputWriter.Finish`
prints the result when the command ends (or on the idle timeout, status 124). So there is no streaming, and the two
streams keep their text but not the moment it appears. A command that prints more than 32 MB or 200,000 frames is
streamed unchanged from there on.

## 5. Notes

- Tests: `PsBash.Core.Tests/Compaction/CompactionRulesTests.cs` (the rules), `FilterEngineTests.cs`, `BuiltinFiltersTests.cs`.
- `EnvFlags.IsTruthy` is the one parser of truthy variables.
- To measure a change: `tools/corpus-replay`, layer `compact`.
