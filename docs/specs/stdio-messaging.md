# Stdio messaging: output channels, fds and credit

Status: **stage 1 implemented** (2026-11): background jobs write through an in-host channel mux. **Stage 2 (wire
channels) is designed here, not built.** Companion to [background-jobs.md](background-jobs.md) §12 (the first
user) and [host-lifecycle-contract.md](host-lifecycle-contract.md) (the IPC framing it extends).

## 1. Why

Before this work, the only producer allowed to write to a session's stdout/stderr was the foreground command. The
IPC stream carries `STDOUT` frames (a bare base64 line) and `STDERR:` frames, written by one queue per connection
(`IpcOutputQueue`). Anything else that should reach the user had to borrow that path or be buffered:

- background jobs (`cmd &`), whose output was collected and printed at `wait`;
- nested shells (`bash -c` inside a command), which stream through the foreground today;
- later, the foreground command itself, so that it is one producer among several.

The goal is one messaging layer with these properties:

- every producer writes `(fd, bytes)` on its own channel;
- the launcher writes each channel's data to its real fds in arrival order;
- flow control is per channel, so one flooding producer blocks only itself;
- channels have explicit open and close.

## 2. Stage 1: the in-host mux (implemented)

Types live in `src/PsBash.Transpiler/Stdio/OutputMux.cs` (namespace `PsBash.Core.Stdio`). They sit in the
Transpiler assembly because the host, the cmdlets and the module all load it.

| Type / member | Role |
|---|---|
| `OutputMux` | One per session (`SdkWorker.JobOutput`, exposed to the module as `$global:__BashJobOutput`). |
| `OutputMux.Open(name)` → `OutputChannel` | **Open** message: a new producer, id unique within the mux. |
| `OutputChannel.Write(fd, text, abandoned)` | **Data** message: `fd` 1 = stdout, 2 = stderr (any fd number is carried). |
| `OutputChannel.Close()` | **Close** message: the producer ended. Text it already queued is still delivered. |
| `OutputMux.Attach(sink, newLine)` / `Detach()` | Connect or disconnect the session's real output (the running command's stdout/stderr path). |
| `OutputMux.TakePending()` | Drain the queue without a sink. The interactive prompt uses this. |
| `OutputMux.WindowChars` | Per-channel credit while detached (default 64 Ki chars, about a pipe buffer). |

### 2.1 Delivery and flow-control rule

1. **Attached.** A write is delivered to the sink at once, on the producer's thread, under the mux lock. The order
   across channels is therefore the arrival order. The sink applies whatever back-pressure is downstream (the
   batcher, then `IpcOutputQueue`'s bounded queue, then the socket), and that blocks the producer, as a full pipe
   blocks its writer.
2. **Detached.** A write is queued only while its channel holds fewer than `WindowChars` queued characters (the
   channel's credit). An empty channel always accepts one chunk, so a single oversized chunk cannot wedge it.
3. **Out of credit.** The producer blocks until either:
   - credit returns, through `Attach` (the queue is flushed in order) or `TakePending`; or
   - its `abandoned` check returns true. The check is polled every 50 ms. When it fires, `Write` returns false and
     drops that one chunk.

   The abandon check is what lets `PowerShell.Stop()` or a kill end a producer that is blocked on output. Without
   it, Stop() would wait on a thread that waits for credit that never comes.
4. **Memory bound.** Queued data is at most `WindowChars` × open channels, plus one chunk per channel.
5. **Sink failure.** If the sink throws (for example, the launcher went away), the exception is swallowed. The
   sink's owner handles the failure (the foreground command's own `BeginStop`), and the producer does not die.

### 2.2 Locking rule (no deadlock)

Lock order: producer → mux lock → the sink's `outputLock` → batcher → `IpcOutputQueue`.

- The foreground command takes `outputLock` but never the mux lock while holding it.
- `Attach` and `Detach` run outside `outputLock`.
- `IpcOutputQueue` back-pressure is released by its drain task, or by the command's cancellation when the client
  disconnects. So the bottom of the chain always makes progress or fails.

### 2.2a The shell's fd 1 / 2 moved by `exec` (implemented)

The descriptor table (`shell-fds-and-bash-source.md` "The descriptor table") owns the shell's fd 1 / 2. The foreground
sink offers each write to `ShellStdio.TryDivert(fd, text)` before delivering it (`SdkWorker.RunCommand`): while the
table's fd 1 or 2 has an entry (`exec >log` in a function), the write goes there instead. A table entry that copies the
ORIGINAL stdout / stderr (`exec 3>&1`) writes through `ShellStdio.Terminal`, the undiverted sink, under `outputLock`
(a re-entrant take when a divert writes it). Job output (`JobOutput.Attach`) uses the undiverted sink. No table lock is
held while a sink is called.

### 2.3 Compatibility

Stage 1 changes nothing on the wire. Job output is folded into the running command's STDOUT/STDERR frames, and a
frame is always a whole sink call, so a job's text never lands inside a foreground record. Old launchers work
unchanged.

## 3. Stage 2: channels on the wire (next step, not built)

### 3.1 Frames

Each frame is one line on the existing framed stream.

| Direction | Wire form | Meaning |
|---|---|---|
| host → launcher | `<base64>` | Unchanged: data on fd 1 of the foreground command (channel 0). |
| host → launcher | `STDERR:<base64>` | Unchanged: data on fd 2 of channel 0. |
| host → launcher | `CHOPEN:<id>:<name>` | A producer channel opened (`id` > 0). |
| host → launcher | `CH:<id>:<fd>:<base64>` | Data from channel `id` on fd `fd`. |
| host → launcher | `CHCLOSE:<id>[:<status>]` | The producer ended; optional exit status for `jobs` and `wait` notifications. |
| launcher → host | `CREDIT:<id>:<bytes>` | The launcher wrote `bytes` of channel `id` to its fds: credit returned. |

A frame with no channel id is channel 0, the foreground command. This is what keeps the protocol backward
compatible: a host only sends `CH*` frames after the launcher's hello has advertised `channels`. Against an older
launcher it stays on stage 1 and folds channel data into channel 0.

### 3.2 Launcher rule

The launcher writes frames to its real fds in arrival order and does not reorder across channels. Arrival order is
production order, because the host serializes onto one output queue.

`fd` ≥ 3 is reserved for `exec N>` passthrough. A launcher that does not support an fd sends it to fd 2 with a
one-time warning.

### 3.3 Flow control

- Each channel starts with `WindowBytes` of credit (default 64 KiB).
- The host decrements a channel's credit as it frames that channel's data, and blocks the producer at zero, using
  the abandon rule of §2.1.
- The launcher returns credit after each write to its fd. A launcher whose stdout is a full pipe therefore stops
  returning credit, and only the channels writing to it stall. Channel 0 keeps today's queue-based back-pressure
  until it moves onto credit too.

### 3.4 Migration order

1. Background jobs: stage 1 now, then stage 2 frames so that output keeps flowing after the foreground command
   returns, while the session is alive.
2. Nested shells: a nested `bash -c` opens a channel instead of borrowing the foreground's writers.
3. The foreground command becomes channel 0 with explicit credit. `STDOUT` and `STDERR:` stay as its aliases.

## 4. Child-process stdio merge invariant (implemented)

**Rule.** When a script merges a child process's stderr into its stdout (`2>&1`, `&>f`, `>f 2>&1`, `|&`, a merging
group/subshell/loop `{ ...; } 2>&1`, `exec 2>&1`), the child gets ONE pipe or file handle for fd 1 and fd 2, so the
order of its writes is kept by construction, as in bash (one open file description, `dup2`). Two pipes read by two
threads and merged afterwards have no order to keep: `printf 'echo one\necho two >&2' | sh 2>&1` printed `two` first.
A post-hoc merge of two separately read streams must never decide the order.

**The one primitive.** `Cmdlets/ChildStdio.cs`: `ChildStdio.Start(psi, ChildStdioMode)` → `SpawnedChild`
(`StandardError` is null when merged). Merged:

- Windows: `CreateProcessW` with `hStdOutput == hStdError` (one inheritable pipe end) and a
  `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` naming only the child's handles.
- Unix: `posix_spawn` with `dup2(pipe, 1)` and `dup2(pipe, 2)` as file actions.

Both go through `JobProcess` (§4.6), merged or not: there is one spawn path.

`BashRuntime.RunChildProcess(..., mode)` (buffered) and `BashRuntime.StartChildProcessStreaming(..., mode)` (streaming,
`StreamingChildProcess` reads one stream when merged) are built on it.

**Knowing that a merge is in force.** `Cmdlets/StderrMerge.JoinsStdout(cmdlet)`: the command runtime's
`ErrorMergeTo == Output` (its own `2>&1`) or an error pipe that IS its output pipe (an enclosing block's `2>&1`), and
the stage that pipe feeds does not split stderr off again: `2>f` and `2>&1 >/dev/null` are emitted as a PowerShell
`2>&1` into `Invoke-BashRedirect -ErrorPath f` / `-Path $null -PassErrors`, which
`InvokeBashRedirectCommand.KeepsStderrWithStdout` answers. The SMA internals are read by reflection; unreadable means
"not merged" (the old behavior) and `ChildStdioTests.StderrMerge_CanReadThePipelinesMergeState` fails.
`StderrMerge.Redirected(cmdlet)` is the first half alone: the cmdlet's stderr goes down the pipeline at all (merged, or
split off to a file or `/dev/null`). The emitter treats a merge whose one target is `/dev/null` (`>/dev/null 2>&1`,
`&>/dev/null`) as no merge: output nobody reads has no order to keep.

**Programs run directly.** PowerShell runs a native command with two pipes. The emitter
(`PsEmitter.NativeMergeRunner`) prefixes a literal program name with `Invoke-BashNative -- ` when bash merges its
stderr: its own redirects (`RedirectsMergeStderr`, a dup-tracking walk), a pipe stage before `|&`, or an enclosing
compound command with a merging redirect (`_stderrMergeDepth`). `Invoke-BashNative` resolves NAME; a program under
`JoinsStdout` runs through `ChildStdio` (piped input fed, else the inherited stdin), anything else (function, cmdlet,
alias, a split-again stage, a Windows `.cmd`/`.bat`) runs unchanged as a steppable pipeline of `& NAME ARGS`.

**Sites** (every way ps-bash starts a child whose output reaches the script):

| Site | Merged path |
|---|---|
| nested `bash`/`sh` (`-c`, script, program on stdin) | `InvokeBashBashCommand` → `StartChildProcessStreaming(mode)` |
| program run directly, incl. in `$( )`, groups, subshells, loops, `|&` stages | `Invoke-BashNative` |
| `env`, `command`, `flock`, foreground `nohup` (`InnerCommand`), `xargs`, `find -exec/-ok`, `time` | `InvokeBashNativeCommand.MergedProgramPath` + `RunMerged` (under `Redirected`: one pipe when `JoinsStdout`, else stderr through the cmdlet's error stream so `2>f` reaches the file; PowerShell's nested `& $c` wrote it straight to the host's stderr) |
| `timeout` | runs the command line with `2>&1` appended, so its program goes through `Invoke-BashNative`; under `2>f` the nested pipeline's errors are merged back (`MergeMyResults`) and re-written on the cmdlet's error stream |
| awk `system()`, `print \| "cmd"` | `AwkShell` passes `ChildStdioMode` from awk's own merge state |
| `nohup` to a file, `nohup x &` | `DetachedProcess`: fd 1 and fd 2 are already one file handle |

Not merge sites (the child's output is data, not passed through): awk `cmd | getline`, sed `e`, the psgit / psav
wrappers, `traceroute`, `stat`/`id`/`ps` probes. They still start through `ChildStdio` (§4.6). Interactive `less`
owns the console and is the one raw `Process.Start`.

**Known gap.** A function called with a merge (`f 2>&1`, `{ f; } 2>&1` where `f` is a function) whose body runs a
program: the body is emitted once, before any call site, so its programs are not routed through `Invoke-BashNative`
and keep PowerShell's two pipes.

**Known gap: an inherited merge.** A child is merged only when THIS shell's script merges (`StderrMerge.JoinsStdout`).
A shell whose own fd 1 and fd 2 are one pipe because its PARENT merged (`{ bash t.sh; } 2>&1`, where t.sh runs
`bash s.sh`) starts its children with two pipes, so their stdout/stderr order is decided by two reader threads. Under
load the order flips (`ShellLanguageGapDifferentialTests.AssignmentError_UnderErrexitOrPosix_EndsTheShell` on a 4-core
CI runner, v0.15.2). Fix direction: the launcher tells the host when its fd 1 and fd 2 are the same file (`fstat` dev/ino,
Windows `GetFileInformationByHandle`), and that counts as a merge in force.

**Guards.** `Core.Tests/ChildStdioGuardTests` (no raw `Process.Start` outside `ChildStdio` and named exemptions; every
streaming spawn states its mode; every run-by-name cmdlet consults the merge), `Cmdlets.Tests/ChildStdioTests` (the
primitive keeps write order), `Differential.Tests/StderrMergeOrderDifferentialTests` (child × merge form against bash).

### 4.6 Child lifetime: a stop ends the whole tree, and no wait depends on a pipe (implemented)

**Rule.** Stopping a child (Ctrl+C / pipeline stop / `timeout` / a budget) ends its whole process tree by
construction, and the wait after it never depends on an orphan closing a pipe.

`Process.Kill(entireProcessTree: true)` does not give that: it finds descendants by parent pid at kill time, so a
grandchild whose parent already exited (`(sleep 30 &); sleep 30`, `cmd /c start /b x`) is not found. It keeps running
and keeps the stdout/stderr pipes open, and a wait that reads to EOF then lasts until the orphan exits.

**The one primitive.** `Transpiler/Processes/JobProcess*.cs` (the same class background-job hosts use,
`background-jobs.md` §6). `ChildStdio.Start` starts every child through it (and gives it the exported variables
only, `environment-model.md` §4):

| | Windows | POSIX |
|---|---|---|
| Containment | `CreateProcessW` suspended → `AssignProcessToJobObject` (kill-on-close job) → `ResumeThread`: no descendant can exist outside the job | `posix_spawn` with `POSIX_SPAWN_SETPGROUP`: the child leads its own process group |
| Stop (`SpawnedChild.KillTree`) | `TerminateJobObject` | `kill(-pgid, SIGKILL)` |
| Inherited handles | exactly fd 0/1/2 (handle list) | exactly fd 0/1/2 (`dup2` of close-on-exec pipe ends) |
| Exit status / wait | the process handle, on the calling thread | a `waitpid` thread sets an event; the caller waits on it |

`SpawnedChild.WaitForExit(ms, stop)` waits on the process and the stop token only. No thread-pool callback sits between
a cancel and the return, and no pipe is part of the wait.

**After a stop** (`BashRuntime.WaitBuffered`, `StreamingChildProcess.Kill`): `KillTree`, a 2 s bound for the leader's
exit status, a 2 s bound shared by both drains (every writer is dead, so EOF is immediate), then the drains are
abandoned. **After a normal exit**: the drains get one 5 s grace in total (something the child left running may still
hold the pipes), then the capture is returned without them. `SpawnedChild.Dispose` never joins a reader.

**A wait with no time limit still has a stop.** Where bash waits as long as the child runs (awk `close()` of an output
pipe, the exit of a streaming child), the wait is `SpawnedChild.WaitForExit(Timeout.Infinite, stopToken)`: it ends at
the exit or at the stop, never only at the exit. awk: `AwkShell` tracks every child it starts (getline commands AND
output pipes, also one whose `close()` is already waiting) and `KillAll` (StopProcessing) cancels `AwkShell.StopToken`
and ends each tree; a stopped `close()` throws `PipelineStoppedException` so the program does not go on.
Guard: `ProcessTreeKillGuardTests.Cmdlets_EveryUnboundedWaitForExit_HasAStopPath`.

**Streaming child: pipe EOF ends the reading, not the wait** (`StreamingChildProcess.Complete`). A child that closed its
stdout and stderr and keeps running is waited for and its own status is returned (bash 5.2:
`bash -c 'exec >&- 2>&-; sleep 1; exit 3'` → 3 after 1 s); it was reported 124 and killed. Its output waits for the
pipeline thread in a buffer of at most `StreamingChildProcess.BufferChars` (64 Ki chars, about a pipe buffer); a full
buffer blocks the reader thread and so the child's write, as a full pipe does, so a fast child holds bounded memory.

**Known gap (streaming output latency).** A cmdlet can emit only while the pipeline thread runs it: its own
Begin/Process/End, i.e. when an input record arrives or at the end. While the upstream stage is busy without producing
(`sleep 5 | bash -c 'echo hi'`), the child's output waits (bounded) and appears when the upstream yields; bash shows
`hi` at once. Closing it needs output that bypasses the pipeline thread (a foreground output channel, §3).

**What survives, as in bash** (oracle: bash 5.2 + coreutils `timeout` on Ubuntu 24.04):

| Case | bash | ps-bash |
|---|---|---|
| child exits normally, left `x &` running | `x` lives | `x` lives: `Dispose` after a normal exit releases the tree (`JobProcess.Release`) |
| `timeout N cmd`, cmd has `x &` or an orphan `(x &)` | killed (SIGTERM to the process group) | killed |
| stop, cmd started `setsid x` | `x` lives (left the group) | POSIX: lives (left the group). Windows: a process created with `CREATE_BREAKAWAY_FROM_JOB` lives (the job allows breakaway) |
| `nohup x &` / `x &` typed at ps-bash itself | `x` lives | lives: `DetachedProcess` / a background job is never inside a foreground child's tree |
| Ctrl+C, cmd is a non-interactive shell with `x &` | `x` lives (an async child ignores SIGINT) | **killed**: a stop is one thing here, the tree (`intentional-differences.md`) |
| child still running when its `SpawnedChild` is disposed | n/a | killed |

**POSIX terminal case.** When the host is its terminal's foreground job (`JobProcess.IsTerminalForegroundJob`: an
interactive ps-bash), a child stays in the host's process group: in a group of its own it would be a background job
of that terminal and be stopped (SIGTTIN) on its first read. The terminal's Ctrl+C reaches that whole group itself;
a programmatic stop there ends the leader and what is still linked to it by parent pid.

**Sites.**

| Site | Stop path |
|---|---|
| `RunChildProcess` (probes, `git`, `rg`, sed `e`, awk `system()`, psav) | `WaitBuffered` → `SpawnedChild.KillTree` |
| `StartChildProcessStreaming` (nested `bash`/`sh`, `Invoke-BashNative`, `env`/`command`/`xargs`/`find -exec`/`time`/`flock` under a redirected stderr) | `StopProcessing` → `StreamingChildProcess.Kill` → `KillTree` |
| awk `cmd \| getline`, `print \| "cmd"` (open, or in `close()`) | `AwkShell.KillAll` → `AwkCommandStream.Kill` / each pipe child's `KillTree`; `StopToken` ends `close()`'s wait |
| `traceroute` | `KillTree` on `Stopping` |
| `timeout` | stops its nested pipeline; a program under it is one of the rows above |
| background job host (`PSBASH_BG_MODE=process`) | `JobProcess` directly (`background-jobs.md` §6) |

**Known gap.** A program PowerShell itself starts (a plain `prog args` with no stderr merge, and `& $c` inside
`env`/`xargs`/... with no redirected stderr) is not started by `ChildStdio`: PowerShell's native-command processor
kills only that process on a stop. Routing every program through `Invoke-BashNative` closes it.

**Guards.** `Core.Tests/ProcessTreeKillGuardTests` (every `.Kill(` in product code is inventoried with its reason;
`Kill(entireProcessTree` is forbidden in `PsBash.Cmdlets`; `WaitBuffered` kills through the primitive and never joins a
drain unbounded), `Cmdlets.Tests/ProcessTreeStopTests` (a parent with a grandchild holding the pipes, live-parent and
orphan shapes, for the buffered path, the streaming path and `timeout`: the grandchild's pid is gone after a stop and
alive after a normal exit), `Core.Tests/Runtime/JobProcessTests` (the primitive).

### 4.7 A program's stdin: the cursor owns one pipe (implemented)

**Rule.** The shell, its programs and its background jobs read ONE stdin at ONE position, as bash's readers share one
open file description. A program's stdin is decided in one place, `NativeStdinBridge.ProgramStdin`, and a cursor's
input reaches programs through one pipe the cursor owns, `Cmdlets/CursorPipe.cs`.

**The tap.** A compound's stdin is a `StdinCursor` (records + pushback). When a program needs it, `CursorPipe.Hold`
attaches a tap to the cursor (`StdinCursor.TryAttachTap`) and starts one pump that writes the cursor's records into an
anonymous pipe; the program gets the pipe's read end. While the tap is attached, EVERY read of the cursor goes through
it: the shell's `read`, `Count`, `PushFront` and a cmdlet's `TryDequeue` read the pipe the programs read (byte at a
time, so a `read` takes one line and leaves the rest for the next reader, as bash's `read` on a pipe). Only the pipe
reads the cursor past its tap (`TryTakeUpstream`/`PushFrontUpstream`). "No tap" and the take, count or put-back that
follows from it are one step under the cursor's lock: a tap that attached in between had the pump move the records away,
and the shell's `read` reported an end of input that was not there. One reader pulls from the source at a time; one that
waits its turn there is woken by an attached tap and reads the pipe, as the pump may stay at a silent source for good. Model: `models/races/stdin-tap.kdl`.
A `read` that takes one line of a record of several leaves the rest in the cursor in the same step
(`StdinCursor.TryDequeuePart`): taken whole and put back, the rest missed the pipe of a program that attached in between,
which read the records behind it. Model: `models/races/stdin-rest-of-line.kdl`. What `PushFront` puts back while a tap is
attached (`read -n`, `read -d`) stays in front of the pipe, where only the shell's reads find it.

**Holders and teardown.** A second program, a job's program, `env`/`command`/`time`'s program: each holds the SAME pipe
(holder count). A shell read while programs hold it counts as a reader. The last one out tears down: cancel the pump,
drain what is left in the pipe, join the pump, put the drained bytes (as records) and any pushback back at the front of
the cursor, detach the tap, then mark the pipe Closed. A holder or reader that arrives while it is Closing waits for
Closed, then reads the cursor directly or opens a new pipe, so the input keeps its order across holders. A shell read
with no holder left tears down first.

**Who gets what** (`ProgramStdin`):

| The command's stdin | The program's stdin |
|---|---|
| a cursor that can cancel a wait (a compound's stdin, a promoted queue, a job's inherited cursor) | the cursor's pipe |
| a queue (legacy) | a pipe of its own fed from the queue, the rest put back at exit |
| the shell's own stdin, foreground | the process stdin (inherited) |
| none / not bridgeable, inside a background job | end of input (an empty stdin), never the foreground's |

`NativeStdinBridge.Enter` (a program PowerShell starts itself, `& prog`) also swaps the process stdin to the pipe for
the call, only in the foreground and one at a time (`SetStdHandle` / `dup2(fd, 0)`). A job never swaps it.

**A process that is not a child ps-bash waits on in place** holds the pipe as a LEASE (`NativeStdinBridge.HoldFor`,
`PipeHandoff.Lease`: a holder released once, when the process is done):

| Process | How it gets the read end | Lease released |
|---|---|---|
| a job in a host process of its own (§12.6 of `background-jobs.md`) | `BackgroundJobStdin.ForProcess` takes it; `BashJobProcess.Start` offers it to the running job host (`PipeHandoff`), whose first line is `PsBuild.AdoptJobStdin`: `$global:__BashStdIn = [BackgroundJobStdin]::Adopt(token)` | when the job ends, BEFORE its handle completes, so the unread rest is the shell's again when `wait` returns |
| `nohup prog &` | `BackgroundJobStdin.ForProcess`; the spawn's fd 0 (`DetachedProcess.SpawnChild(..., stdin)`) | when the child exits (`DetachedJob`: an exit callback, no waiting thread), BEFORE the job reports done, so `wait` returns with the rest the shell's |
| foreground `nohup prog` (detached form) | `HoldFor(SharedStdin.Get)` | when the child exits (`DetachedJob`; a stopped wait leaves it held) |

`PipeHandoff` (`Transpiler/Platform/PipeHandoff.cs`) is the only way a pipe goes into a process already running:
Windows `DuplicateHandle` into the receiver (inheritable there, token `w:<handle>`); Linux the receiver opens
`/proc/<sender>/fd/<fd>` (token `p:<pid>:<fd>`) NON-BLOCKING, since a FIFO open waits for a writer and the pump has
closed its writer once the input ended, then clears `O_NONBLOCK`; macOS, which has no `/proc`, sends the descriptor
itself (`SCM_RIGHTS`) over a Unix socket (token `u:<socket path>`). The receiver's cursor is ADOPTED (`CursorPipe.Adopt`):
no pump, never torn down, every read and every program (`ForChild` hands the adopted handle itself) reads the shell's
pipe at the shared position. A job that cannot get the pipe reads end of input.

**The macOS socket.** One offer is one socket, `/tmp/psb-ph-<pid>-<n>.s`, mode 0600. The sender duplicates the read end,
serves it to the first caller only, and only when `getpeereid` names its own user, then closes and unlinks the socket; an
offer nobody takes ends after 30 seconds. The receiver sets close-on-exec on what it gets. A socket that cannot be made or
reached gives no pipe, and the job reads end of input. `nohup prog &` needs none of this (a spawn's fd 0).

**nohup and stdout.** GNU nohup leaves a non-terminal stdin alone, so `nohup` passes the shell's stdin when there is
one (message `nohup: appending output to 'nohup.out'` without "ignoring input"). A background `nohup prog &` whose
stdout is not redirected still writes `nohup.out` where bash would write the inherited stdout (`runtime-functions.md`
§nohup: the detached child must not hold an agent's output pipe).

**Why.** Each program had its own pump. The foreground program of `while read x; do /usr/bin/true & /usr/bin/echo $x;
done` joined a pipe the background one held, the rest of the input sat in it when both exited, and `read` found the
cursor empty (`a end`). A background program that reads nothing (`sleep 1 &`) starved the shell's reads the same way
(`a=`). A program that started during a put-back opened a second pipe and read the records behind the put-back first
(`a=2 b=1`). `RunMerged` (`env X=1 cat`, `command`, `time`) inherited the process stdin and read nothing.

**Known limits.** While a program holds the pipe, the shell's reads are byte at a time (bash's are too on a pipe), and an
in-process record read through it becomes a text line. The pump can wait behind an upstream reader blocked on a silent
source; that delays a reader, it does not deadlock. The queue path keeps a pipe per program.

**Guards.** `Core.Tests/StdinOwnershipGuardTests` (`InheritStdin` is set only by the bridge and the primitives; only
`CursorPipe` reads past the tap; only the bridge swaps the process stdin; a lease comes from `HoldFor`; only
`BashJobProcess`/`BackgroundJobStdin` offer and adopt a pipe; a job-host launch carries the stdin),
`Cmdlets.Tests/PipeHandoffTests` (handoff, adopt after the writer closed, a job's line and the shell's rest),
`Cmdlets.Tests/DetachedProcessRedirectTests` (a given stdin), `Cmdlets.Tests/CursorPipeTests` (a shell read
through the pipe, pushback order, holders coming and going on 8 threads keep the order, two programs share one pipe),
`Shell.Tests/JobStdinEndToEndTests` (each race repeated 20 times in one script), `Differential.Tests/JobStdinDifferentialTests`.

## 5. A program's output is written byte for byte (implemented)

**Rule.** Where a program's stdout or stderr goes to a file or to another program and nothing in between reads it as text,
every byte arrives as the program wrote it: a CR before an LF, a last line without a line end, bytes that are not UTF-8.
What reads the output as text (`$(prog)`, `prog | while read l`, `prog | grep x`) gets the lines without their CR, as for a
file (`intentional-differences.md`, "CRLF line endings").

**Why ps-bash starts the program.** PowerShell's native-command processor hands a program's output on as one string per line:
the CR, and whether the last line ended, are gone before any ps-bash code sees them.

**Which programs.** The emitter decides from the script text (`PsEmitter.WantsExactOutput`): a redirect of fd 1 or 2 to a file
or to a descriptor above 2, on the command or on an enclosing `{ }`, `( )`, `if` or loop (`_exactOutputDepth`), or a next stage
that takes bytes (`TakesOutputAsBytes`: another program, `cat`, `tee`, `od`, `base64`, the checksums, ...). It writes
`Invoke-BashNative -ExactOutput -- prog args`. For a name known only at run time the word is
`(Resolve-BashCommand ... -ForRunner)`, which gives a program's path and the words that lead its operands. When the name turns
out to be a function, a cmdlet or a `#!` file, `Invoke-BashNative` runs it as it does under `2>&1` (section 4). The cmdlet is
the pipe stage itself, not a block around it: a steppable pipeline inside a script block loses the marks beside a record.
`command`, `env`, `xargs`, `find -exec`, `time` and `flock` look at the stage they feed instead (`ChildOutputForm.WrittenAsBytes`).

**How the bytes travel** (`ChildOutputForm`). Before `Invoke-BashRedirect` with a file, each piece read is one exact record.
Before anything else a record is a line whose CR, and the first line's byte-order mark, stand beside the text
(`StdoutRecord.BesideProperty`): writers write them, readers of text do not meet them.

**stderr.** Unredirected in a console host it is inherited, as PowerShell does (`fzf > f` draws its list there); otherwise it
goes through the cmdlet's error stream, and unchanged when a redirect takes it (`2> f`).

**Known gaps.** The body of a function and the text of a nested shell are emitted before their caller's redirect is known, so
in `f() { prog; }; f > g` and `bash -c 'prog' > g` the program goes through PowerShell as before. A `#!` file started through
its interpreter on Windows does too.

**Guard.** `Differential.Tests/FileBytesTests`: every form that ends in a file, with CRLF text, no final line end, binary data,
nothing, more than a pipe holds, and a program that fails half way, against bash's bytes.

## 6. A program's piped input (implemented)

**Rule.** A program that ends, or closes its stdin, before it read everything keeps what it printed and its status, and the
stages before it stop, as bash's producer dies of SIGPIPE: `yes | prog`, `seq 20000 | prog > f`, `prog < big`.

**Why ps-bash feeds the program.** PowerShell's native-command processor writes the pipeline's records to the program from the
pipeline thread. When that write fails it reports `Broken pipe`, and on Linux and macOS what the program printed is dropped.

**How.** A program in a later pipe stage or with a `< f` is started by `Invoke-BashNative -PipedInput`. Its stdin is written by a
thread of its own (`StreamingChildProcess.WriteStdin`), many short records in one write, at most 64 KB waiting. When a write
fails the cmdlet finishes the program, emits all its output and asks the stages before it to stop (`UpstreamStop`). In a
console host a last stage stays with PowerShell, which gives the program the terminal.
