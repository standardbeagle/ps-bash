---
paths:
  - "**/*.Tests/**"
  - "tests/**"
---

# TESTING. Full QA bar (directives cited in code as "qa-rubric Directive N"): `docs/testing/qa-rubric.md` — read on demand.

文言：用tman；神諭先斷言後；負例為主；勿眠；改錯必附回歸測試。

## RUN
`tman build | tman test | tman test-proj src/X.Tests --filter "..." | tman pester` — never bare dotnet. Don't run the full Cmdlets.Tests to verify a targeted change; `--filter` the affected classes.
Linux: `fleet-run -- '<dotnet test …>'` (picks build3 or beagle-ab by fit through their tman queues; run_in_background, no sleeps or loadavg checks; `fleet-run done` when finished; from Windows via `wsl.exe -e bash -lc`). See CLAUDE.md.

## ORACLE FIRST
Bash is the oracle. Prefer differential tests (real bash vs ps-bash: stdout+stderr+exit; goldens under `CanonicalEnv` via `AssertOracle.GoldenAsync`, regenerate with `UPDATE_GOLDENS=1`). Hand-written asserts only for ps-bash-specific surface; say why in one line.
Mutating commands (cp/mv/rm/tee…): `FsStateOracle.EqualAsync(setup, command)` (`Differential.Tests/Oracle/`); record with `PSBASH_ORACLE_RECORD=1`.

## MUST
- Bug fix = regression test that fails pre-fix, at the right layer (lexer/parser/emitter/transpiler/e2e/cmdlet).
- Negative cases are primary: missing file/cmd, broken pipe, child crash, alias loop, unquoted var with spaces/globs, IFS mutation.
- Var expansion/exec features: injection probes (`;`, `$(…)`, `{}`, backtick, heredoc with `"`/`$`).
- No `Thread.Sleep`/`Task.Delay`; PTY tests wait for the prompt with a fixed env, bounded only by the hang guard.
- NO VERDICT FROM THE CLOCK: no test passes or fails because of how fast or loaded the machine is. Never assert elapsed time (`X < N ms`, `InRange` of seconds, "parallel beats serial", "took at least N"). Check the property itself: an ORDER/EVENT (hold the producer on a gate; the first record arrives before it is released), a COUNT (values produced before the stop, processes spawned), an INJECTED CLOCK (`JobTurn.Next(.., clock)`, `JobClock(launched)`; step time, don't wait it out), the REQUESTED delay (`InvokeBashSleepCommand.Sleeping`), or a held child that outlives the guard (so "it ended" can only mean "it was stopped").
- HANG GUARDS (a bound that exists only so a hang fails instead of blocking) use `PsBash.Testing.HangGuard.Limit` (minutes) — never per-test seconds. A pipeline that must end goes through `BoundedPipeline.Invoke`/`StopWhenReady` (Cmdlets.Tests; stops it on a hang; guard `BoundedPipelineGuardTests`). A held child lives ≥2× `HangGuard.Limit` (`ProcessTreeStopTests.Holds_OutlastTheHangGuard`). A precondition that load can miss (a `timeout` budget that ran out before the child started) is retried with a larger budget, never failed.
- SPEC CASES: a case expected to pass runs under at least `SpecRunner.HangGuard` (= `HangGuard.Limit`), re-armed by each chunk of output in-host. Only a KNOWN GAP keeps a short exact cap (`KnownGapTimeout`/`RealLauncherGapTimeout`): running out of it judges XFAIL, its expected verdict, so load can hide an XPASS but never fail a run. `PSBASH_SPEC_BUDGET_MIN` only schedules (SKIP, next slice).
- A test that writes the PROCESS ENVIRONMENT (C#, or a script's `$env:X =` / `Remove-Item env:X` in an in-process runspace) runs in `[Collection(ProcessEnvironmentCollection.Name)]` (`DisableParallelization`, one per test project; split the few env tests out of a big class) and writes through `PsBash.Testing.ProcessEnv` (`Set`/`Preserve`/`PreserveAll`: restores the PRIOR value, never null): beside parallel classes GrepOptionsGnuTests' `TERM`/`GREP_COLORS` broke tput and grep `--color` (guard `PsBash.Testing.ProcessEnvironmentGuard` IL walk + `ProcessEnvironmentGuardTests` in every test project).
- SKIPS need `[SkippableFact]`/`[SkippableTheory]`: under plain `[Fact]`/`[Theory]` a `Skip.If`/`IfNot`/`SkipException` FAILS — also when reached via a helper (`AssertOracle.EqualAsync`), lambda, async body or ctor. Guard: `PsBash.Testing.SkipUsageGuard` (IL walk) + `SkipUsageGuardTests` in every test project (add one to a new project).
- PLATFORM FACTS are derived, never guessed: `\`→`/` is Windows-only (`docs/specs/paths.md`) → `OperatingSystem.IsWindows() ? "C:/x" : <bash result>` (guard `Core.Tests/WindowsPathExpectationGuardTests`); dir size/block counts come from the host off Windows (`FindPredicateTests.FsFact` → GNU find), not "ext4 = 4096".
- A file ANOTHER process writes during the test (pid file, marker) is read with `PsBash.Testing.PublishedFile` (`TryRead`/`ReadWhenReady`): `File.Exists` then `File.ReadAllText` races the writer and throws a sharing violation (guard `Core.Tests/PublishedFileGuardTests`).
- An ACCESS TIME a test sets goes through `PsBash.Testing.AccessTimePin` (`Set`, and `Run` around the check that reads it): with last-access updates on (Windows default), whatever reads a new file (Defender, the indexer) moves it to now between the set and the check (`ls -u`, `find -anewer`, fleet s24m; guard `Core.Tests/AccessTimePinGuardTests`).
- A test that redirects a child's stdout/stderr sets `StandardOutputEncoding`/`StandardErrorEncoding` = UTF-8 beside it (or spawns via `PsBash.Testing.ProcessSpawn`): unset, Windows decodes with the console code page and `é` became `├⌐` on one machine only (guard `Core.Tests/TestStdioEncodingGuardTests`).
- Platform-locked tests declare `[Trait("Platform",…)]`/`[SkippableFact]` with a reason; never silently no-op.
- Cmdlet tests: `CmdResult.Run(pwsh, script)` then `.AssertSuccess()` / `.AssertFailed(exit, "stderr")` — never output-only.
- Binary cmdlet with a common-param-colliding short flag (`-e -i -o -p -w -c -d -v`) needs a DIRECT-invocation test (`Invoke-BashFoo -e …`): Pester (release gate) calls cmdlets directly; xunit force-quotes and hides the break.

## SPEC CASE ISOLATION
A spec case must not observe or affect another case or the checkout (`docs/specs/spec-suite.md` 3.4). Own per case: cwd (`CaseDir`; the launcher process STARTS there), shell state (in-host `BashShellState` restore; launcher = new process). Shared, so such a case runs alone: `/tmp`, `~`, `$HOME`, interactive history (`CaseIsolation.UsesSharedLocation`). New per-case state goes into those primitives, never a `cd`/`export` glued in front of the script. No absolute writes elsewhere (`> /zz` works elevated on Windows), no timing races against nested-shell start (`timeout 0.5 $SH`). Guards: `Spec.Tests/CaseIsolationTests`, `SharedLocationGateTests`. Junk in a checkout root (`a[`, `F`, `foo.txt`) = a snippet run WITHOUT a case dir (`tman dev -c` in the repo root): `cd "$(mktemp -d)"` first.

## RELEASE GATE
Pester (`tests/PsBash.Tests.ps1`) + Core.Tests block publish; Cmdlets.Tests is continue-on-error. Run `/pester` before tagging.

## NAMING
`Transpile_{Input}_{ExpectedBehavior}`.
