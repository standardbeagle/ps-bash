# Executor slots: one command per host, launcher-side spill

Status: IMPLEMENTED in the host (lease + BUSY) and the launcher (slot spill). Supersedes the global exec gate and the
nested-host machinery (`PSBASH_INSIDE_HOST`, `PSBASH_NEST_DEPTH`, `-nested<d>` endpoints). Deviates from the hub/ACQUIRE
broker sketched in `background-jobs.md` section 4.2: there is no broker process; the host itself arbitrates with a lease.

## 1. Problem

A bash command reads and writes variables as `$env:NAME` and the working directory as the process cwd, both
process-global. So one host process can run only one command at a time. The old design enforced that with a static gate
inside the host and queued everything behind it, which deadlocked when a command started a ps-bash of its own (the child
queued behind its parent). The workaround was a marker env var plus a per-depth "nested" host.

## 2. Design

**Host lease.** `HostServer` owns a one-permit lease. For a framed command request that carries a launcher environment
block, `Connection` tries the lease without waiting. If it is taken the host answers with a single EXIT frame,
`HostProtocol.ExecBusyExitCode` (76), BEFORE the Started sentinel, before any output, and before any stdin frame is
consumed. Nothing ran. Requests that cannot move to another host (queries and completion with no environment block,
interactive sessions) wait for the lease instead.

**Launcher spill.** `IpcWorker` (the slots: `ExecutorSlots`) treats exit 76 with no Started and no stdin frames delivered as "try another slot".
Slot 0 is the normal endpoint; slot k is `ResolveSlotEndpoint(base, k)` (suffix `-x<k>`, hashed to a short name if the unix
path would overflow: only under an explicit endpoint or a chosen session name, since an automatic session's name leaves room). Slots are separate daemons started on demand and kept warm. Policy:

- **Nested** (the launcher is a descendant of the busy host, found by walking the parent chain, bounded): the busy host is
  waiting on us, so spill immediately to the next slot; if every slot (`MaxExecSlots` = 6) is busy, run on a private
  per-invocation host.
- **Contended** (an unrelated launcher): back off briefly and retry slot 0; after the spill delay (default 250 ms,
  `PSBASH_EXEC_SPILL_MS`) move to a healthy slot, or start one. **Overflow:** if every slot stays busy past the grace
  (`PSBASH_EXEC_OVERFLOW_MS`, default 2000) and one of the session's overflow tickets is free (`ExecOverflowTicket`,
  `PSBASH_EXEC_OVERFLOW_MAX`, default 2, at most 16; an OS file lock held for the command, dropped on exit or death),
  run on that ticket's **overflow slot** `-x<MaxExecSlots+1+i>` (`IpcTransportFactory.OverflowSlot`): a slot daemon
  like the others (session anchor, 60 s idle window), so the next overflow command reuses it warm. Only the ticket
  holder sends it commands; BUSY there is the previous holder's command still stopping, so the launcher waits on it.
  Otherwise go round again. A slot whose busy host is of another release is passed over at once, and from the last slot on
  that means an overflow slot without the grace or, with no ticket free, a private host: until the old hosts have finished,
  a session can hold more hosts than the bound that follows. Memory bound per session: 7 slot hosts + the ticket cap. A slot host is ~70-150 MB
  private fresh and can grow toward ~840 MB warm, capped by `HostMemoryGuard`. REGRESSION: going round was the only
  option, so six long builds made every further `bash -c` wait minutes. REGRESSION: the overflow then ran on a
  private host started and killed for the one command (~3 CPU-seconds, ~5 s of wall each); one Claude session running
  ~7 agents keeps its 7 slots busy with long commands and started 60-310 of them an hour, hooks included.
- **Stateful** hosts (named sessions with one pinned runspace) never receive spill from unrelated launchers; a nested
  launcher still spills, because it cannot wait on its own parent.
- The slot choice is sticky for the life of the launcher process.
- **Joining the enclosing session.** A launcher whose parent (or the first ancestor above at most 3 plain shells) is a
  registered `ps-bash-host` resolves that host's base endpoint (`ProcessAncestry.FindEnclosingHost`,
  `IpcTransportFactory.EnclosingHostBase`: sidecar with that PID, written after the process started; a `-x<k>` slot maps
  back to its base) and so reuses an idle session host or spills to the session's slots. Without it the default
  session anchor was the host itself, and every host started one more full daemon (one per host). Agent runtimes
  (node, claude, python) are not climbed; an explicit `PSBASH_IPC_ENDPOINT`/`PSBASH_SESSION` wins; an unregistered host
  (an interactive terminal's) keeps the anchored session.
- **Inside the enclosing session.** Such a launcher starts at the slot AFTER the enclosing host's own slot
  (`ExecutorSlots.FirstSlotPastEnclosingHost`; past `MaxExecSlots` = an overflow slot, see below): the enclosing host is running the
  command that started it, and the slots below were busy when that host's own launcher spilled past them. Every BUSY it
  still meets counts as nested (spill at once, never the contended back-off). The ancestry walk alone cannot see this:
  slot hosts are spawned detached (Windows trampoline), so a launcher started by slot k's command never descends from
  the host waiting on slot k. Before this, each nested `bash -c` at depth 2 (or under a per-invocation host) paid the full
  spill delay, about 300 ms, plus one BUSY round trip per lower slot.
- **Nested, every slot busy.** It must not wait on the slots (they may be its own ancestors), so it takes a free
  overflow ticket at once (no grace) and runs on that ticket's warm overflow slot; only with every ticket held does it
  start a private host. A ticket is exclusive, so its slot is never an ancestor's (an ancestor on an overflow slot holds
  that slot's ticket); the unguarded ticket of a runtime directory without lock files is not used here. A slot it
  spawns is anchored on the enclosing host's session (host-lifecycle-contract.md §Session anchor lifetime).
  REGRESSION: it went straight to a private host; with ~7 agents keeping the slots busy that was 15 of the 25 private
  hosts started in the 25 minutes after overflow slots were installed.

The sequential warm path is unchanged: slot 0, lease free, no extra round trip.

## 3. Properties

- No deadlock by construction: a command never waits on a lease held by its own ancestor.
- No process-wide queue: a busy host costs a launcher one tiny round trip, not a wait.
- Idle slots exit after 60 s (the spawning launcher passes the host `--idle-secs=60`, `HostIdleWindow.NestedHostArgument`,
  never its own environment set around the spawn, which every thread shares; slot 0
  keeps 600 s), so burst parallelism does not leave daemons behind. A slot host (endpoint `-x<k>`,
  `IpcTransportFactory.IsSlotEndpoint`) also warms 1 runspace, not 2 (`WorkerPool.SlotHostWarm`; `PSBASH_POOL_WARM`
  overrides): it runs one command at a time. `ps-bash host list` shows every host with its role and memory.
- The spec suite runner (`spec-suite.md`) uses N slots for N-way parallel cases.

## 4. Tests

Host: a second concurrent framed command is answered with exit 76 and no output while the first runs; the lease is
released when the first finishes (also on error and on cancellation). Launcher: slot endpoints derive and parse back;
a nested launcher spills at once; a launcher inside the enclosing session spills at once even when it does not descend
from the busy host, and starts past the enclosing host's slot; a contended launcher spills only after the delay; a
stateful host does not spill unrelated launchers. Behavioural: `NestedBashC_RepeatedCalls_ReuseOneWarmNestedHost` still holds (the nested slot is warm).

## 5. Measured trade-off

Process-mode background jobs still miss the cold-miss speed bars in `background-jobs.md` section 7.3 (`{ :; } & wait`
3505 ms vs 935 ms in-process); the user approved proceeding anyway, and the default stays in-process.

A nested shell (`bash -c`, `bash file`, a `#!` script) used to be a launcher process on a slot host, never the
enclosing host: the enclosing host is running its parent, and bash variables are the process environment, so two
commands cannot share a host. That cost about 1 s per nested shell on a warm slot, the first nested shell after 60 s idle
cold-started the slot host (7 s on a loaded machine, 2026-11-17), and eight started at once from one script queued for
slots: 8 parallel `./stub.sh &` took 1.8 s in v0.14.0 and 15-22 s from v0.14.2 (this lease) to v0.15.7, Windows.

Now a nested shell runs in the enclosing host (`Cmdlets/NestedShell.cs`), in a pooled job runspace with a scalar store
of its own (`ScalarOverlay.ForShell`: the caller's exported variables plus what a shell binds at start), its own
readonly/declare/nameref tables (`BashShellState.ShellNameTables`) and its own `$$` (`BashRuntime.ShellPid`). Its output,
stderr and status are the `Invoke-BashBash` cmdlet's; its stdin is the cmdlet's pipeline input. The launcher still runs
what it does not model: `-i`, `-l`, `-s`, the program on stdin, options other than `-e -u -x -v -f`/`-o NAME`, an exported
`SHELLOPTS`, a parse error, a `.ps1`, and a script whose text uses `trap`, `kill`, `umask`, `ulimit`, `suspend`,
`disown` or `logout` (still process state here), or an `exec` that may run a command. A script whose every `exec` is a command
of its own that only redirects (`exec 3>g`) stays in the host (`PsEmitter.ExecOnlyRedirects`). The launcher process does not get the
caller's descriptors from 3 up (`intentional-differences.md`). `PSBASH_NESTED=process` sends every nested shell to the launcher.
The script runs as one invocation with no `try` around it (inside one, PowerShell makes a statement-terminating error
such as failglob's end the whole block, where bash ends only the line); `NestedShell.End` (status, then cleanup) runs
as a second invocation once it is over, from a pool thread: a multi-statement batch on a ReuseThread runspace never
starts its second statement. A program it runs reads the shell's stdin through `Invoke-BashNative` (`JobStdin`).
The spec suite still gives a case `SpecRunner.NestedShellAllowance` per nested shell rather than timing these starts.

## 6. Concurrent-launcher test

`ConcurrentLaunchersTests` (Differential.Tests) starts 4 real launchers at once against one private session (own
`PSBASH_SESSION`, shared daemon, `PSBASH_HOST_IDLE_SECS=15` so its hosts exit on their own): each sets a variable, sleeps, and
prints it. A first burst creates the slot daemons; the second is checked for the right output per launcher (no state shared
across slots). The "they overlapped" timing check runs only with `PSBASH_PERF_TESTS=1`: on a memory-starved machine (3.8 GB
free, hosts of 0.5 to 1 GB each) the six-slot burst measured SLOWER than serial (22 to 37 s for 8 launchers of a 2 s command),
which is a property of the machine, not a slot bug, but it means slot spill has not been shown to give a speedup here.
