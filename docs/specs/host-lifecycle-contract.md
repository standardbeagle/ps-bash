# Host Lifecycle Metadata and Ownership Contract

This contract defines how launchers decide whether the canonical per-session
`ps-bash-host` (one daemon per `(user, session)`; see "Interaction With
`IpcTransportFactory`") can be reused, replaced, or left alone. It is intentionally
a design contract only: current behavior may be simpler until the lifecycle
implementation lands.

## Goals

- Keep the canonical endpoint from `IpcTransportFactory` as the single source of
  truth (now per-`(user, session)`, see below).
- Make host reuse decisions from explicit metadata plus a health handshake, not
  from endpoint presence alone.
- Distinguish endpoint cleanup from process cleanup.
- There is one transport: an AF_UNIX socket (Windows 10 1803+ included). The named-pipe transport was removed.

## Scope: this contract governs the shared `Daemon` host only

This contract covers the **shared, reusable** `ps-bash-host` — the one reached
through `IpcWorker.StartAsync` with `Lifetime.Daemon` on the canonical per-session
endpoint. As of the pooled-host change this is the **default** path for `-c`,
stdin-pipe, and script-file modes (the launcher in `src/PsBash.Shell/Program.cs`),
as well as the `ps-bash host restart` subcommand (`src/PsBash.Shell/HostCommands.cs`).

**Pooled isolation.** A `Daemon` host serves each connection from its own isolated
runspace, drawn from a warm `WorkerPool` (`src/PsBash.Host/Runtime/WorkerPool.cs`)
and **discarded on release**. So daemon reuse is fast (no per-command runspace
cold-start) without leaking session state between commands — each `-c` still gets a
structurally clean PowerShell session, and concurrent launchers each hold their own
distinct runspace (bounded by `PSBASH_POOL_MAX`). Warm spares are created on
dedicated (LongRunning) threads so warm-up never starves the host's async accept /
health-handshake loop. Pool size: `PSBASH_POOL_WARM` (default 2) warm spares,
`PSBASH_POOL_MAX` (default: CPU count clamped to [2, 8]) cap on in-use runspaces.
`PSBASH_POOL_WARM=0` is valid: the host reports ready immediately (there is no
warm-up to wait for) and each connection builds its runspace on demand.

**Isolated runspaces, one command per host.** Isolation is per connection (own
runspace, discarded on release); command *execution* is NOT parallel inside a host. The host
holds a one-permit **execution lease** (`HostServer.TryEnterExecution`) across every launcher-framed
command, because bash variables (`$env:NAME`) and the working directory
(`Environment.CurrentDirectory`) are process-global and shared by all runspaces. A framed request that
finds the lease taken is refused at once with `HostProtocol.ExecBusyExitCode` (before STARTED, nothing
ran, no stdin read) and the launcher re-sends it to another **executor slot**
(`executor-slots.md`); requests that cannot move (queries, interactive) wait for the lease. Concurrency
comes from several host processes, not from a queue. True in-process concurrency would need
invocation-scoped env/cwd, or separate processes (`PSBASH_PER_INVOCATION=1` gives
each launcher its own host).

Two host populations are explicitly **out of scope**:

- **`Lifetime.PerInvocation` hosts** (opt-in via `PSBASH_PER_INVOCATION=1`). Each is
  private to one launcher invocation on a process-local endpoint, is owned by that
  launcher's `IpcWorker`, and is killed on `DisposeAsync`. There is no discovery, no
  sidecar ownership classification, and no reuse — so none of the
  Reusable/Obsolete/Stale/Unsafe machinery below applies.
- **Interactive hosts.** The interactive REPL (`ps-bash -i`, and the bare REPL)
  does **not** go through `IpcWorker` at all. `Program.RunHostUnderPtyAsync`
  (and the legacy inherited-stdio fallback in `Program.cs`) spawns
  `ps-bash-host --interactive --launcher-pid=<pid>` **directly** via
  `PtySpawner` / `Process.Start`. An interactive host therefore:

  - is **never discovered** — it binds no canonical endpoint and the launcher
    never probes one before spawning;
  - **publishes no reuse sidecar** — there is no `HostMetadata` record another
    launcher could read to attach to it;
  - is **bound to exactly one launcher and one PTY** — it is fresh per session
    and exits when that launcher disconnects (PTY master EOF; or
    `ParentDeathWatcher`, armed via `--launcher-pid`, if the launcher dies
    abruptly).

  This is deliberate: an interactive host is PTY-bound, so sharing one across
  launchers would route one terminal's keystrokes into another's. A fresh host
  per interactive session is guaranteed *structurally* — the interactive path
  bypasses the discovery/reuse machinery entirely rather than relying on a
  runtime guard. The interactive host also does not honor the host's idle
  timeout the way a `Daemon` host does (see `IdleShutdown` remarks in
  `src/PsBash.Host/Server/IdleShutdown.cs`): its lifetime is its single session,
  not an idle-reaped daemon's. Regression-pinned by
  `PtySpawnTests.TwoInteractiveSpawns_GetDistinctHostPids` and
  `PtySpawnTests.InteractiveLaunchPath_NeverSelectsDaemonLifetime`. See also
  `docs/specs/pty.md` §10.5.

**Process exit is explicit.** Every host path ends in `Environment.Exit` once
`Main`'s work is done (`PsBash.Host/Program.cs`). Returning from `Main` is not
enough: PowerShell runs runspace pipelines on FOREGROUND threads, and a runspace
that a user command leaves open (a background job `&` opens the psm1's runspace
pool; nothing closes it) keeps the process alive after the idle timer fired and
the server drained. Before this, every daemon that had run a background job
lingered indefinitely. Regression-pinned by
`ProcessLifecycleTests.IdleDaemon_AfterBackgroundJob_ExitsInsteadOfLingering`.

## A daemon is never in a live launcher's process tree (Windows)

The launcher sets `WindowsHostSpawn.DetachTrampoline` to its own exe; a host is then started through
`ps-bash.exe --psbash-spawn-detached <host> <args>`, which spawns the host (same NUL-only handle list) and exits with
its pid. An agent harness stops a timed-out or cancelled command with `taskkill /T /F`, which finds descendants by
parent pid: a host that was the launcher's child died with it, and every other session command running on that shared
daemon failed with `host process exited with code 1` (no host-log exit line: the kill gives no chance to log). The
trampoline has exited before the command runs, so the walk does not reach the host. If the trampoline cannot run the
launcher starts the host directly. Pinned by `ProcessLifecycleTests.LauncherTreeKilledMidCommand_SharedHostItStartedSurvives`.
`ps-bash host gc` therefore never treats "parent gone" alone as orphaned (`HostCommands.ShouldGc`): it stops a host
only when no sidecar names it, its parent is gone, and it is past start-up.

## Session anchor lifetime: a daemon ends with its session

A `Daemon` host outlives the launcher that spawned it (that is the point: the next `-c` in the
session reuses it warm), but it must not outlive the **session**. When the endpoint was keyed by
the automatic session anchor (no `PSBASH_IPC_ENDPOINT`, no `PSBASH_SESSION`, top level — not
nested), the spawning launcher passes that anchor to the host as
`--session-anchor=<pid>:<startTicks>` (`ProcessIdentity.SessionAnchorArg`,
`HostConnector.SpawnAndWaitAsync`). The host's `SessionAnchorWatcher` polls it every second; once the
pid is gone **or now belongs to a different process** (start time differs: PID reuse; start times come from
`ProcessIdentity.StartTicksOf`, equal in every process, see `platform-dependencies.md` §Process information), it calls
`IdleShutdown.ShortenTimeout(5 s)`: the host exits 5 s after the last command ends. The host log
records `session anchor <pid>:<ticks> exited; idle 5s with no connection`.

The host records its anchor in its sidecar (`sessionAnchor`). A launcher nested in a host's command
joins that host's session, and a slot it spawns there is anchored on the same session
(`IpcTransportFactory.EnclosingHostAnchor`), not on the enclosing host: the slot serves the whole
session's commands, so it must not die with a sibling slot. Only a host that records no session (a
private host, `PSBASH_SESSION`, an older build) anchors what it starts on itself. REGRESSION: slots
were anchored on the sibling that ran the nested command (chains like x6 -> x5 -> base); when the
install's drain retired an idle x2, the x3 anchored on it hung up an agent's command (exit 125).

A command still running 10 s after the anchor is gone (`SessionAnchorWatcher.HangupGrace`) is **hung
up**: the watcher cancels the host, which stops the command and exits. The log records `session
anchor <pid>:<ticks> exited; hung up N command(s) still running 10s later`. Nobody waits for such a
command: a launcher exits when its own parent dies, and the host stops a dead launcher's command when
it sees the disconnect, so what remains hangs off a process that outlived the session (or a
disconnect that went unseen). Waiting for it kept daemons alive for good: after one Claude Code
restart, daemons logged that they would exit after their last command and never did; seven orphaned
hosts on that desktop ran for 25+ minutes at about half a core each. bash does the same to a
session's jobs when the session leader dies.

Every non-interactive host also ends its process within 30 s of starting to shut down
(`ShutdownBackstop`): if disposal or `Environment.Exit` hangs, it logs `forced exit: …` and kills
itself. The deadline is longer than the stuck-command watchdog's 20 s, so a command that ignores
its stop still gets its own verdict first.

Why shortening the idle timer and not cancelling outright (as `ParentDeathWatcher` does for a
private host): the endpoint name embeds the anchor's pid **and** start time, so once the anchor
is gone no new launcher can ever resolve this endpoint — the only work left is what is already
connected, and cutting it off at once would fail a command that is about to finish. A grace
longer than the configured idle timeout never extends it.

**Why this exists (GH #7).** The anchor walk (`ProcessAncestry.SelectSessionAnchor`) climbs
through recognized shells/agents only. An agent whose own process name is not recognized, and
that runs each command in a fresh shell, makes that per-call shell the anchor. Every call then
keys a new daemon, and before this watcher each one idled for the full 600 s — an agent session
left a stack of ~65 MB `ps-bash-host` processes. With the watcher each such daemon exits ~5 s
after its call. Recognized-agent sessions are unchanged: one warm daemon for the session, which
now exits when the agent does instead of 10 minutes later.

Not watched (idle timeout only, `PSBASH_HOST_IDLE_SECS`, default 600 s): an explicit
`PSBASH_SESSION` (the caller owns the grouping; no process represents it), an explicit
`PSBASH_IPC_ENDPOINT`, the per-user fallback, and slot daemons (already 60 s). A
`PerInvocation` host is private to its launcher and dies with it (`--launcher-pid`).

Regression-pinned by `SessionAnchorWatcherTests.Daemon_ExitsAfterItsSessionAnchorDies` (real
daemon, idle pinned at 600 s, stand-in anchor killed → host exits; verified red without the
watcher), `IdleShutdownTests.ShortenTimeout_*`, `ProcessIdentityTests`, and
`IpcTransportFactoryTests.ResolveEndpoint_*Anchor*`.

## Nested invocations run on another executor slot

A command executing inside a `Daemon` host may itself start a ps-bash: `bash -c '…'` in a script, awk
`"cmd" | getline`, `xargs bash -c`, a `.sh` that calls `ps-bash`. That child cannot be served by the host
running its parent: the parent holds that host's execution lease for its whole command, and the child waits for
the lease while the parent waits for the child. (A child of a different build would instead retire the host as
obsolete, and the parent saw `host connection reset after the command started executing`, exit 125.)

**Mechanism (executor slots, `executor-slots.md`).** There is no marker in the environment any more.
The child connects to its normal endpoint, is told `ExecBusyExitCode` before anything runs, and the launcher
recognises that it is a descendant of the busy host (`ProcessAncestry.IsDescendantOf`, parent-chain walk), so
it moves to slot k+1 at once: `IpcTransportFactory.ResolveSlotEndpoint(base, k)` = the endpoint plus `-x<k>`
(a unix path that would overflow `sun_path` becomes a hashed name), brought up by the normal Daemon path
(`EnsureHostReachableAsync`: HostSpawnLock single-flight, BuildIdentity replace, optimistic local reuse). A
slot daemon is kept warm for repeated nested calls and idles out after 60 s (the launcher passes it
`--idle-secs=60`, or the user's `PSBASH_HOST_IDLE_SECS` when that is less: `HostIdleWindow.NestedHostArgument`;
the host prefers the argument, `IdleShutdown.TimeoutFor`) because nothing reaps it when its parent host goes away.
The launcher never sets the variable in its own process around the spawn: the process environment is every
thread's, so a host or child another thread started meanwhile inherited it (guard
`Core.Tests/ProcessEnvironmentWriteGuardTests`). When all
`MaxExecSlots` (6) slots are occupied by an ancestor chain the launcher falls back to a private
`PerInvocation` host. `PSBASH_PER_INVOCATION=1` is unchanged: such launchers always get a private host. After
every framed command the host moves its process cwd out of the caller's directory (a persistent host must not
pin it, or Windows cannot delete it). The nested launcher is also resolved to the `ps-bash` beside the host
process (`InvokeBashBashCommand.ResolvePsBashExecutable` tier 0), i.e. the SAME build as the host.
Regression-pinned by `NestedInvocationTests` (explicit and default endpoint, 1–2 levels, awk getline,
`NestedBashC_RepeatedCalls_ReuseOneWarmNestedHost` via `$$`), `HostServerTests.ExecutionLease_*`,
`IpcWorkerExecutorSlotTests`, `IpcTransportFactoryTests.ResolveSlotEndpoint_*` and
`SdkWorkerEnvironmentTests.LauncherFramedCommand_DoesNotSetTheRetiredNestingMarkers`.
## Runtime Directory

All per-user runtime artifacts — extracted module, IPC sockets, `.host.json`
sidecars, spawn locks and failure-tee logs — live under one runtime directory
resolved by `PsBashRuntimeDirectory`:

- **Windows**: `%TEMP%\ps-bash`. `%TEMP%` is already per-user and ACL-protected,
  so the fixed name is not attacker-reachable.
  A process with administrator rights uses `%TEMP%\psb-admin` instead: a host is kept per user **and per rights**.
  Its module copies are in `%ProgramFiles%\ps-bash-modules` (`AdministratorModuleDirectory`), made with rights for SYSTEM
  and Administrators only. Owner and rights are checked on every use; any other state raises
  `InsecureRuntimeDirectoryException`. It keeps no transpile cache and no index of module
  commands on disk.
- **POSIX**: `$XDG_RUNTIME_DIR/ps-bash` when `XDG_RUNTIME_DIR` is a non-blank
  absolute path, else `$TMPDIR/ps-bash-<uid>`. `$TMPDIR` (usually `/tmp`) is
  world-writable, so a fixed `ps-bash` name would let another local user
  pre-create the extraction dir, replace the socket, or plant a sidecar.

On POSIX the directory is created 0700 and **validated on every use**: it must
be a directory, be owned by the current uid, and have no group/world write bit
(a symlink is judged by `lstat`, not its target). Any other state raises
`InsecureRuntimeDirectoryException` (an `IOException`) and the launcher refuses
to use the path. Sockets are bound only after this check, inside the 0700
directory, then narrowed to 0600. The sidecar kill gate additionally probes the
recorded PID's live uid (`/proc/<pid>/status` on Linux) so a planted
`owner=<victim>` record cannot authorize killing another user's process.

### A host is kept per user and per rights (Windows)

A host runs a launcher's command with its own rights, and one user has processes with and without administrator rights.
So the two kinds have a runtime directory each, and `ProcessRights` + `UnixSocketTransport` check every connection by
asking Windows for the process at the other end and its token; the name of the socket, its sidecar and the environment
prove nothing, because the user can write to both directories.

| End | Rule | When Windows does not say who the other is |
| --- | --- | --- |
| Host with administrator rights | serves only launchers that have them | the connection is closed |
| Host without | serves any launcher of the user | served |
| Launcher with administrator rights | gives commands only to a host that has them; may signal and retire (`host drain`, `kill`) any host of the user | refused |
| Launcher without | never uses a host that has them | allowed; such a host closes the connection itself |

A host of 0.15.15 or older makes no such check. On Windows the sockets of users and sessions are therefore named `user-…`, not
`host-…` as before, so no launcher of a newer version finds one; it ends by itself once idle. The peer is known by its
process id: an id used again within the instant between connecting and the check would be judged by its new owner.

"Administrator rights" is an enabled membership in `BUILTIN\Administrators`. A launcher that is refused (only possible with
an explicit `PSBASH_IPC_ENDPOINT`) ends with status 125 and says why; it never replaces that host,
nor a live one whose rights Windows does not tell. `host list`, `host gc`
and `kill` know the hosts of both directories (`IpcTransportFactory.AllHostSidecars`).

## Metadata Record

Each host owns a JSON metadata record beside the endpoint identity:

- `pid`: operating-system process id of the host.
- `executablePath`: full path to the host executable that created the record.
- `protocolVersion`: `HostProtocol.ProtocolVersion`.
- `buildIdentity`: the same build identity advertised by the health payload.
- `endpoint`: canonical endpoint string returned by `IpcTransportFactory`.
- `transportScheme`: `unix`.
- `startedAt`: UTC instant when this host began startup.
- `lastSeen`: UTC instant written after successful health checks and updated by
  the host while serving.
- `owner`: stable user identity for the endpoint owner. On Windows this must be
  the current user SID when available, with account name only as display data.
  On POSIX this must include uid when available, with user name as display data.

The record path is derived from the canonical endpoint:

- `<endpoint>.host.json`, next to the socket path.

A host that cannot write it (two attempts) serves without it and logs `host metadata not written`, with the
path and the error, in the host log.

A separate lifecycle lock may be stored beside the metadata record. The lock is
for writers racing to start or replace a host; it is not proof that a host is
alive.

## Validation States

A launcher classifies the current host state before taking action:

| State | Requirements | Launcher action |
| --- | --- | --- |
| Reusable | Metadata parses; owner matches the current user identity; endpoint and transport scheme match `IpcTransportFactory.ResolveEndpoint()`; protocol version is compatible; build identity is accepted by the caller policy; process id is alive and corresponds to the recorded executable when the platform can verify it; health handshake returns the expected `HostProtocol.HealthPayload`; `lastSeen` is fresh enough for diagnostics. | Reuse the running host. |
| Obsolete | Owner and endpoint match, but protocol version or build identity is incompatible, or the executable path no longer matches the requested host binary. | Start or wait for replacement under the lifecycle lock. Endpoint cleanup may be needed, but process cleanup is only allowed if ownership checks pass. |
| Stale | Metadata or endpoint remains but no compatible health handshake succeeds; pid is absent, dead, or cannot be verified; or `lastSeen` is beyond the stale threshold and health probing fails. | Remove only stale metadata and endpoint artifacts owned by the current user. Then start a replacement. |
| Unsafe to touch | Owner does not match; metadata endpoint/scheme does not match the canonical endpoint; executable path points outside the expected host binary policy; pid is alive but not the recorded executable; metadata is malformed in a way that prevents ownership validation; or filesystem permissions/ACLs are broader than owner-only. | Do not delete endpoint artifacts and do not kill processes. Fail with a host ownership error that names the unsafe reason. |

Validation must not treat endpoint presence as process ownership. A socket file,
metadata file, or pipe name can be stale, spoofed, or left by a crashing process.
The health handshake is required for reuse; ownership validation is required
before cleanup.

### Stale-artifact reaping is compare-then-delete

`StaleArtifactReaper` is the janitor that removes artifacts left by hosts killed
before they could clean up. It deletes **only** artifacts whose owner is provably
gone, and it re-reads the sidecar immediately before deleting: it reads the
sidecar, classifies the owner dead, then re-reads and requires the sidecar to
**still** name that same dead PID. If a new host rebound the endpoint in the race
window and rewrote the sidecar, the re-read sees a different PID and the reaper
leaves the sidecar and its companion socket untouched. Without this
compare-then-delete step a rebinding host's freshly bound socket could be unlinked
under it.

### A socket file is removed only when nothing listens on it

A replacement binds before it writes its sidecar, so a dead sidecar owner does not make the socket stale. Every
removal of a socket file first checks `UnixSocketProbe.NothingListens` (a refused connect). That covers the reaper,
a host's bind (`UnixSocketTransport.ListenAsync`, which removes a crashed host's leftover file), and a host's own
dispose, since after `RetireEndpoint` the path may belong to a replacement. On POSIX, deleting a live socket's file
succeeds silently and leaves that host running unreachable. A host whose endpoint is already served gets
`EndpointInUseException` and exits 0 with a host-log line. That includes losing a bind race; on Windows this used
to be an unhandled "address already in use", a FATAL crash. `RetireEndpoint` is the one deliberate removal of a
possibly live socket. Guard: `Core.Tests/Runtime/Ipc/UnixSocketGuardTests`; behavior: `TransportTests`.

### A daemon host closes only the fds it inherited

A host spawned as a daemon (`PSBASH_HOST_DETACH=1`, POSIX) points fd 0-2 at `/dev/null`. It also closes the
launcher's pipes that leaked into fds 3 and up, since otherwise a caller reading the launcher's output never sees
EOF. It closes a pipe only if it came through the exec, meaning it has no `FD_CLOEXEC` (`InheritedFdDetach.IsInherited`).
The .NET runtime opens all of its own descriptors with `O_CLOEXEC`, its signal pipe included. Closing that pipe
aborts the host on the next signal: the first child that exits sends SIGCHLD, the runtime's write gets EBADF, and
it calls abort. The old rule, "every pipe at 3+", held only while the detach ran before any runtime pipe existed.
It broke once POSIX signal handlers were registered earlier in `Main`, and every native program run on a Linux daemon
host killed it. The rule does not depend on startup order. Test: `Host.Tests/Server/InheritedFdDetachTests`.

## Endpoint Cleanup vs Process Cleanup

Endpoint cleanup means removing bind artifacts so a replacement can claim the
canonical address:

- Cleanup may unlink the socket path and remove the metadata record
  only after ownership validation says the artifacts are stale or obsolete.

Process cleanup means terminating a running host process. It is a separate,
higher-risk action and is allowed only when all of these are true:

- The metadata owner matches the current user.
- The pid is alive and still resolves to the recorded executable path.
- The host is obsolete and cannot complete a graceful shutdown request, or it is stuck (below).
- The cleanup code owns the replacement attempt under the lifecycle lock.

If any identity or executable check is inconclusive, the process is unsafe to
touch. The launcher may clean stale endpoint artifacts only when artifact
ownership is proven; it must not kill the process.

## Retiring a host never interrupts a command

A host runs one command at a time under its execution lease. To retire a host
of another build or another protocol (after an install or an update),
`HostRetire` first **claims** that lease with a command of its own
(`Start-Sleep`, sent with an environment block so a busy host refuses it with
exit 76 instead of queueing it). Only once the host has STARTED the claim is it
told to shut down; the claim's connection then closes. The only command the
shutdown can end is the claim.

A host counts as retired when it gave its whole answer to the shutdown
(`shutdown=accepted` and exit 0; it starts to shut down only after that), or when
nothing listens at its endpoint any more. Any other result, such as no answer
within 10 s or a connection that closes early, is `ShutdownUnconfirmed`: the host
lives on, the claim has ended, and someone's command may already run there.

A busy host, and one that did not confirm its shutdown, is left alone:

- **Launcher.** Any host that answers `ps-bash-host ...` with another build
  identity or protocol is asked with the claim first (its body is one plain
  line, which every protocol with executor slots reads alike), and retired only
  when the claim succeeds and the host confirms the shutdown. So is a live host its sidecar names that answers no
  health request in time: a long command can keep the machine that busy. When it
  is busy, or did not confirm the shutdown, the launcher releases the spawn lock and goes to the next executor
  slot at once; past the last slot to an overflow slot of its own ticket, and
  past that to a private host. Once it has seen that a host is of another
  release it never sends its command there, not even to be refused: the host
  could be idle by then, and protocol 3 runs a `BODY:` line as text. A later
  launcher retires the host once it is idle. A host that never answers a shutdown
  therefore keeps its slot, and each launcher that tries it waits about 10 s: a
  spill never ends a process. Not covered: launchers of two
  releases that keep replacing each other's idle hosts in one session, where a
  host can change between the look and our command. A host that answers the
  health request but not the claim (nothing within 10 s, or from before executor
  slots) still takes the graceful-shutdown-then-kill path. A host of another
  build that answers after our own connection broke or timed out is not taken
  for a stuck one. Model: `models/races/host-retire-obsolete.kdl`, its states in
  `models/races/host-retire-obsolete.md`.
- **Install.** `install-local.ps1` records the old build's daemon hosts before
  it swaps the binaries, then runs `ps-bash host drain --host PID=ENDPOINT ...`,
  which retries each busy host every second until it is idle, up to
  `PSBASH_INSTALL_DRAIN_MS` (default 10 minutes). A host that did not confirm its
  shutdown is retried too, and reported `unresponsive` if that is still so at the
  deadline. A host whose process exited,
  or whose endpoint another host now owns, is skipped. A host anchored on one
  being drained (`--session-anchor=<its pid>:...`) dies with it, so it is drained
  too, and the edge is passed as `--anchored PID=ANCHOR_PID`: the drain claims
  the anchor's lease while the dependent lives (no command starts there, and a
  launcher spills past it instead of retiring it) and shuts it down through that
  claim once the dependent is gone. Hosts still busy or unresponsive at the
  deadline are stopped, and the script names what each was running (its child
  processes). Interactive hosts and private `--launcher-pid` hosts are never
  touched.

REGRESSION: the install shut down the canonical host and force-killed every
other daemon host, and the first new-build launcher to reach each older-build
slot host shut it down and killed it. Either way, agents' long commands ended
with exit 125. After that was fixed, the launcher still did so to every host of
another release, because only a rebuild of the same version answers our payload.
Later still, a shutdown request that failed or timed out counted as a retired
host: the launcher waited 5 s and killed it with the command started since.

## When a host counts as stuck

A missed health look only raises suspicion: an overloaded machine, or the command the host runs, can keep it from answering
within 750 ms. Whether a recorded host is stuck is decided in one place, `HostConnector.TryClaimUnlessStuckAsync`, under
the spawn lock and before anything of the host is ended or unlinked. It claims the host's lease as above:

- The host answers BUSY, or STARTED: it is alive. After a timed-out call the claim is released, and the host, its socket and
  its sidecar stay. A launcher that came to replace the host goes to the next slot past a busy one and retires an
  idle one through the claim.
- It says neither for a whole window (`HostRetire.AnswerTimeout`, 10 s), and its process used less than 100 ms of CPU time
  in it: it is stuck. The process is ended, if the sidecar proves that it is ours, and the socket and the sidecar are removed.
- It says neither but did use CPU time: it is asked for another window, at most `HostStartupDeadline.MaxExtensions` (3)
  times. A host that gives no answer in all four (about 40 s) spins, and counts as stuck.
- No live process of ours is recorded: there is nothing to watch, and one claim without an answer is enough.

This is asked by a launcher whose call timed out or lost its connection (`RetireIfUnresponsiveAsync`), after two missed
looks, and by one about to replace a recorded host that answers no health request (`SpawnOrReplaceHostAsync`). The latter
looks once more at a host it found stuck, and goes to the next slot if it answers by then. The price: with a host that
really hangs, the exit 124 comes 10 to 40 s later, and the spawn lock is held for that time.

REGRESSION: two missed looks were enough. On an overloaded machine, a launcher whose own call timed out ended the host with
somebody else's command on it (exit 125). Model: `models/races/host-reuse.kdl`, variant `wedged-under-a-command`. Tests:
`IpcWorkerTimeoutTests`.

## Concurrency

Multiple clients may race to start, observe, or upgrade the host. They coordinate
through a short-lived lifecycle lock beside the metadata record:

1. All clients first probe the canonical endpoint and accept a reusable host.
2. If the host is absent, stale, obsolete, or starting, clients try to acquire
   the lifecycle lock with an atomic create/open operation.
3. The lock holder revalidates metadata and health after acquiring the lock. If
   another client already produced a reusable host, it releases the lock and
   reuses that host.
4. The lock holder may retire stale endpoint artifacts, spawn the replacement,
   write metadata, and wait for a healthy handshake.
5. Losers back off and continue probing until a reusable host appears or the
   startup timeout expires.
6. Lock files themselves can become stale. A client may break a stale lock only
   when the lock owner process is dead or the lock timestamp is beyond the
   startup timeout and no healthy host answers.

The **startup timeout** is `PSBASH_STARTUP_TIMEOUT` seconds, else a positive
`PSBASH_TIMEOUT` (legacy), else **60s** (`IpcWorker.ParseStartupTimeout`). It was 20s
until runspace init was observed to exceed that on a slow machine (OneDrive-synced
`PSModulePath`; GitHub #6). A host that exits during startup still fails immediately.

**The startup timeout is a checkpoint, not a verdict** (`Ipc/HostStartupDeadline`). Every
launcher wait on a starting host keeps its ONE clock there: the spawner waiting on its own host,
a launcher waiting on the spawn-lock holder's host (named by `PendingHostSpawn` until it listens, then by its sidecar), and the wait on
a host that answered `starting`. When the timeout passes, a host that is alive and has used CPU
since the last checkpoint is still starting and gets another full window, at most
`HostStartupDeadline.MaxExtensions` (3) times. A host that is idle at a checkpoint is stuck and
fails there. Rationale: a cold start on a loaded machine is correct but slow. With
`PSBASH_TIMEOUT=15` (inherited as the startup timeout) a differential run failed with "did not
accept connections within 15s", exit 125. `ContentionAwareWaitGuardTests` forbids a bare
`UtcNow + _startupTimeout` in Core. `PendingHostSpawn.Judge` deliberately stays time-only. It
anchors on the pending host's own start time, so every later launcher agrees when a host whose
launcher died has had long enough. Past that, a host that did come up is not pending any more (see the next list).

This gives single-host-per-**session** behavior: one daemon per `(user, session)`,
where the session token is an explicit `PSBASH_SESSION` or, when unset, the
launcher's **stable session anchor** — the nearest shell/agent ancestor of the
launcher, folded with that ancestor's process start time
(`ProcessAncestry.FindSessionAnchor`). The immediate parent is deliberately **not**
used as-is: a Bash-tool call may be launched through a fresh short-lived shim, so
using the parent verbatim spawns a new daemon per call and never reuses a warm
host. The anchor walk climbs past such transient launchers to the nearest
recognized shell (`bash`, `pwsh`, …) or agent (`node`, `opencode`, `claude`, …),
stopping at a shared service/build host (e.g. `dotnet`) that is not a per-session
owner, and falls back to the immediate parent when nothing is recognized. Repeated
`-c` invocations from one shell / agent share an anchor → resolve the same
endpoint → reuse one warm daemon; independent shells / agents resolve distinct
anchors, so load spreads instead of contending on a single per-user host.

The token is `<anchorPid>-<anchorStartTimeUtcTicks>`, not a bare PID: a PID is not
unique **over time**, and Windows reuses PIDs. Folding in the anchor's start time
makes a recycled PID a distinct session key, so an unrelated process can never
attach to a previous session's stale daemon (and inherit its stale environment —
see R06). The token is **per-session, not per-invocation** — warm reuse within a
session is preserved; only independent sessions diverge. When no session token is
available the endpoint degrades to the historical per-user name (`host-{user}`).
The canonical endpoint remains stable for a given session; lifecycle metadata and
the lock make replacement decisions explicit, scoped to that endpoint.

### Known gap: the process environment is NOT per-invocation

Each `-c` gets an isolated **runspace** (discarded on release), and
`Connection.PerInvocationReset` clears the PowerShell globals a transpiled
command may set. Neither covers `$env:`, which in .NET is **process-wide** state
owned by the host, not the runspace. So an `export` outbound-escapes its
invocation:

```bash
ps-bash -c 'export LEAKTEST=hello'
ps-bash -c 'echo "${LEAKTEST-unset}"'   # ps-bash: hello   ·   bash: unset
```

Real bash cannot do this — each `bash -c` is a separate process.

**Fixed in R06.** The launcher now captures its full environment block and sends
it with every framed request (`HostProtocol` `ENV:<base64 name>,<base64 value>`
lines; a pre-R06 frame has none and decodes to `null`). The host resets its
process environment to **exactly** that block before running the command —
entries are set to the launcher's value and every variable *not* in the block is
removed — so a var changed or unset in the launcher is observed, and an
`export` from a previous invocation does not survive. A `null` block (the
in-process interactive path, or a legacy launcher) leaves the environment
untouched. `ENV:` lines are recognised only in the frame's leading header
position (before the first body line), so a Command/Stdin body that contains an
`ENV:`-prefixed line — heredoc data, say — is delivered to the command verbatim.
On Windows the reset's keep-set comparison is case-insensitive to match the OS,
so a launcher entry whose casing differs from the daemon's existing instance is
retained rather than set-then-deleted. End-to-end coverage:
`ProgramEndToEndTests.Command_{Changed,Removed}EnvVar…`
and `…ExportInOneInvocation_NotVisibleToNext`; protocol/worker coverage in
`HostProtocolTests.RoundTrip_*WithEnvironment_*` and
`SdkWorkerEnvironmentTests`.

**Why a naive save/restore bracket would be wrong.** Snapshotting the environment
on connect and restoring it on release would race: the pool runs up to
`PSBASH_POOL_MAX` connections *concurrently in one process*, and they all share
the single process environment block. Two overlapping commands would restore
each other's snapshot and corrupt both. The R06 implementation sidesteps the race
by reusing the **host's execution lease** (`HostServer`): a host already serialises command
execution because bash variables and cwd are process-global, so the environment reset runs
inside that lease and no other runspace is executing during the swap — the
"serialized env epoch" the earlier analysis called for.

Two further divergences share this root cause (bash variables modeled as
environment variables):

- **Non-exported variables reach a program PowerShell starts.** Every assignment lands
  in the process environment; the export attribute is kept beside it
  (`ShellExports`, `environment-model.md`), so `env`, `printenv`, nested shells and
  every child ps-bash starts itself see exported variables only. A plain `prog args`
  started by PowerShell still inherits all of them.
- **Windows environment names are case-insensitive**, so `$x` and `$X` are the
  same variable where bash treats them as distinct.

### Step 1 of the fix is in place: `BashVariableStore`

Every cmdlet read/write of a bash VARIABLE now goes through
`PsBash.Cmdlets.BashVariableStore`, and every child-process spawn calls
`BashVariableStore.ApplyTo(startInfo)`. Today the store *is* the process
environment and `ApplyTo` is a no-op, so behavior is byte-for-byte unchanged —
the point is that the ~100-site audit is already done. Making the store
per-invocation becomes a change to those two method bodies plus a `sessionMode`
switch, instead of a tree-wide hunt.

### Step 3 feasibility — measured, not assumed

The remaining step is making `$env:` itself per-invocation. The emitter renders
bash variables as literal `$env:NAME` in ~67 places, so a C#-side overlay alone
would be invisible to the emitted script — the *drive* has to change. Probed
directly against pwsh:

| Question | Answer |
|---|---|
| Is `$env:` resolved through a session-state PSDrive? | **Yes** — `Remove-PSDrive Env` makes `$env:X` read empty |
| Does removing `Env:` break external command resolution? | **No** — PowerShell uses the real process PATH internally, not the drive |
| Do child processes still inherit the real environment? | **Yes** — unaffected by the drive |
| Can a replacement `Env:` drive be session-scoped? | **Yes** — writes to it do not reach the process environment |

So the mechanism is sound and the two risks that would have killed it are
cleared. What is NOT viable is the free version: backing the drive with the
built-in **Variable** provider maps `Env:` onto the same table as PowerShell
variables, so `$env:x` and `$x` become the same cell. ps-bash emits loop
variables as bare `$i` and bash variables as `$env:i`, so that would collide them
outright — the failure mode already on record as `psm1-toplevel-loopvar-leak`.

Step 3 therefore needs a **custom provider** over a per-runspace dictionary,
plus routing `BashVariableStore` through `SessionState` (cmdlets have it;
the static helpers do not) and seeding the drive per invocation. Semantics it
must preserve, all verified available on a replacement drive: unset reads as
`$null` while set-to-empty reads as `""` (the `${X:-w}` vs `${X-w}` split),
`Remove-Item` returns a name to null (`unset`), and enumeration (`env` /
`printenv`).

Two things keep it from rotting, both mutation-tested:
`BashVariableStoreGuardTests.NoCmdlet_ReadsOrWritesABashVariable_ThroughEnvironmentDirectly`
and `...EverySpawnSite_AppliesTheMaterializationSeam`. Host CONFIGURATION knobs
(`PSBASH_*`, `NO_COLOR`, `USERNAME`, `PATH`) are deliberately exempt and must keep
reading the real process environment — `BashRuntime.IsHostConfigTruthy` is named
for that contract, which is how the guard tells the two apart when the variable
name arrives as a parameter.

### Implementation (single-flight spawn)

Steps 1-6 are implemented by `ExecutorSlots.EnsureHostReachableAsync` and `HostConnector.TryReachHostAsync` (the
`Lifetime.Daemon` path) plus `HostSpawnLock`
(`src/PsBash.Core/Runtime/Ipc/HostSpawnLock.cs`):

- The lock is an exclusively-opened file (`FileShare.None`) under
  `<runtime-dir>/spawn-{scheme}-{hash(endpoint)}.lock`. It is **endpoint-scoped**,
  so an isolated test endpoint (`PSBASH_IPC_ENDPOINT`) never serializes against the
  real per-user daemon, and the `Lifetime.PerInvocation` path — whose endpoints are
  process-local and uncontended — never acquires it.
- Step 6 (stale-lock breaking) is handled by the OS: a file handle is released on
  `Dispose` **or on process death**, so a crashed lock holder cannot deadlock the
  herd — the next launcher's `TryAcquire` simply succeeds. A file handle (unlike
  `System.Threading.Mutex`) is not thread-affine, so it survives the `await` in the
  spawn path.
- The lock holder runs `SpawnOrReplaceHostAsync` (classify → retire an idle
  obsolete host, or leave a busy one and go to the next slot → kill wedged owned host → retire artifacts → spawn); losers poll health
  and reuse the winner's host the moment it answers.
- **A lock holder can die mid-spawn** (Claude Code cancels a status-line command still
  waiting on a cold host, which takes 2-8 s). The lock goes with it while its host is
  still starting and not yet bound, so it is invisible. The spawner therefore records
  the host as `<endpoint>.spawning` (`PendingHostSpawn`, `pid:startTicks`) the moment it
  starts, and clears the record once the host is up or killed. The host also removes a record
  that names itself once it listens and has written its sidecar. The next holder sees no
  host answering, finds the record, and waits for that process. The wait is measured
  from the host's own start time and is bounded by the startup timeout, after which
  the host is killed so it cannot bind late and orphan its replacement. It is not killed if
  the sidecar names it or it has removed its record (`PendingHostSpawn.HasComeUp`): then it did
  come up, and only §When a host counts as stuck decides whether it may be ended. The holder
  also waits for a host answering **Starting** instead of killing it as wedged.
  Without this, each cancelled refresh left another ~150 MB host idling for 10 min.
  Regression coverage: `HostStartupStressTests.LauncherKilledMidSpawn_NextLauncher_WaitsForThatHost_SpawnsNone`.

  REGRESSION: only the launcher cleared the record. If it was killed, the record stayed, and long after, one missed
  health look of a launcher with the spawn lock was enough to kill the host, with somebody's command on it. Model:
  `models/races/host-reuse.kdl`, variant `stale-spawn-record`. Test:
  `IpcWorkerObsoleteRetireTests.BusyHost_WithTheSpawnRecordOfAKilledLauncher_MissingTheHealthLooks_KeepsItsCommand`.

  Known gap: a launcher killed between the start of the host and the record of it leaves a host that the next
  holder does not wait for. It starts a second one, and usually one of the two ends because the endpoint is in use.

Without this, concurrent cold-start launchers each reached the spawn path and left
N-1 orphan runspaces — `UnixSocketTransport.ListenAsync` unlinks-before-bind (each
racer steals the socket path, so the last binder wins and the earlier hosts are orphaned). Regression coverage:
`PsBash.Host.Tests/Server/HostStartupStressTests.ColdStartHerd_ConcurrentDaemonLaunchers_SpawnExactlyOneHost`
(a `Category=Stress` test; see `scripts/test.sh --stress`).

## Interaction With `IpcTransportFactory`

`IpcTransportFactory.ResolveEndpoint()` continues to be the source of truth for
the endpoint and transport scheme. The resolved name now carries a per-**session**
segment (`host-{user}-s{token}`, token = `PSBASH_SESSION` or
`{anchorPid}-{anchorStartTicks}`); lifecycle code derives metadata and lock paths
from the resolved `(scheme, endpoint)` pair, so each session's metadata/lock are
naturally isolated. The session segment is the **only** discriminator added — a
per-*process* (per-invocation) suffix must NOT be added to the canonical endpoint,
because that would defeat warm-pool reuse (every command would cold-start its own
daemon). `Lifetime.PerInvocation` is the dedicated path for process-local
endpoints (`ResolvePerInvocationEndpoint`).

Transport: always `unix`. When the runtime directory is too long for an automatic session's full name plus a slot
suffix (`RuntimeDirectoryIsLong`; macOS's default `$TMPDIR` can be), the session's start time is hashed to 10 digits, then
the user part hashed, so every slot name still maps back to its base. The user is told once (`system-warnings.md`,
`long-temp-path`). When even the shortest such name does not fit, the sockets and sidecars alone go to
`/tmp/ps-bash-<uid>` (same 0700 and owner checks; Windows `%LOCALAPPDATA%\ps-bash`), the name carrying a hash of the runtime
directory (`IpcTransportFactory.SocketDirectory`). Any other canonical path over the `sun_path` budget gets the user part hashed,
then fails with an `IOException` that names `TMPDIR` and `PSBASH_IPC_ENDPOINT`; there is no
fallback transport. A process that cannot create the runtime directory (for example a read-only
restricted-token sandbox) fails the same way, with the cause named. The named-pipe transport and
its restricted-token ACL handling were removed in 0.14.

`IpcTransportFactory.RetireEndpoint()` remains endpoint cleanup only. For `unix`
it may unlink the socket path after lifecycle validation has decided cleanup is
allowed.

## A script that does not parse is never silent

The host parses the WHOLE transpiled script before running any of it, so a PowerShell-level
parse failure (an emitter defect, or raw PowerShell with a stray `}` reaching the host through the
launcher's PowerShell fallback) means nothing ran — not even the statements before the bad one.
`SdkWorker.RunCommand` reports it on the stderr sink as `ps-bash: parse error: <PowerShell message>`
and returns **2**, bash's syntax-error status (the launcher's own bash `ParseException` path, in
`-c`, stdin and script-file mode, already exits 2). A runtime error stays exit 1. This holds for
the shared `Daemon` host and `PSBASH_PER_INVOCATION=1` alike — it is host behaviour, independent
of lifetime. Coverage: `PsBash.Host.Tests/Runtime/SdkWorkerParseErrorTests` (worker level) and
`PsBash.Shell.Tests/ProgramEndToEndTests.UnparseableScript_*` (launcher, -c / -s × daemon /
per-invocation).

## No input may take the host down

A host runs one command at a time under its execution lease (env vars and cwd are
process-global), so one hostile command used to cost every session: a stack overflow killed the
process, and a command that could not be stopped held the lease forever. The rules:

- **Recursion is bounded.** Every recursive scanner/parser/evaluator cycle enters `NestingGuard`
  (lexer `ScanBalancedParens`, `BashParser.ParseCompoundOrSimple`, `ParseBracedVar`, the arithmetic
  parser, the `test` evaluator). Past 1000 levels, or near the end of the thread's stack, it throws a
  normal parse error. The emitter's two recursion entries (`Emit(Command)`, `EmitBracedVar`) probe the
  stack too. Transpiles run inline; one that runs out of stack (not the depth cap) is retried on a
  large-stack worker (`NestingGuard.WithStackFallback`) — inline, because a thread hop costs
  milliseconds on an STA caller. A new recursive descent MUST enter the guard.
- **Transpile-time expansion is bounded.** Brace expansion beyond 1,000,000 words is a parse error.
- **Script digits never overflow.** A number the script wrote is parsed with a non-throwing parse: a positional
  index through `PositionalIndex.TryParse` (saturates at `int.MaxValue`, an unset parameter, as bash), a cmdlet
  count through `BashRuntime.ParseCountClamped`. `${99999999999999999999}` forwarded to a nameref threw
  `OverflowException` out of the transpile. Guard: `Core.Tests/ScriptDigitParseGuardTests` (no throwing integer parse
  in `Transpiler/Parser`).
- **Regex matches time out.** `HostRegexTimeout` sets the process default (15 s) before any `Regex`
  exists; a managed match cannot be stopped any other way.
- **A cancelled command that will not stop poisons the host.** `StuckCommandWatchdog` (daemon only):
  20 s after a command's cancellation fired, the host logs the reason and exits; launchers respawn.
- **`kill $$` ends the command, not the host.** `$$` is the host's pid; the kill cmdlet applies bash's
  outcome (the script dies of the signal, status 128+N) to the current command. A signal from another shell
  (`sh -c "kill -USR1 $$"`, or a real SIGUSR1/2 on Unix) arrives as a `Mode.Signal` request, is answered
  without the lease, and reaches only the running command (`ShellSignals.Deliver`, background-jobs.md §13).
  Nothing in that path can end the host: a malformed request fails its connection, and a failing stop is
  swallowed.
- **Every accepted connection is answered.** A failure escaping `Connection.HandleAsync` is caught
  while the stream is still open (`HostServer.TryAnswerFailureAsync`: stderr frame + EXIT 125, logged
  with type and top frame); a request that never arrives or is malformed gets EXIT 2. Only a client
  that is already gone gets no frame. (A late catch here was "Response stream closed before EXIT
  sentinel" under load.)
- **Accept never caps below connections.** The
  accept loop backs off exponentially and logs once per failure streak.- **The launcher never dumps a stack trace.** Every execute path (`-c`, `.sh`, `.ps1`) goes through
  `HostFailureGuard`: timeout → 124, host failure → one `ps-bash:` line + 125.
- **Every failure is attributable.** `~/.psbash/host.log` (`HostLog`; `PSBASH_HOST_LOG` overrides;
  rotated at 4 MB) prefixes each line with `pid=`, `ep=`, `v=`; each host logs `start` and
  `exit code=N reason=…` (idle timeout, launcher exited, client shutdown request, console signal,
  unhandled exception, or `none recorded` for an Environment.Exit outside the host / a signal). A
  start line with no exit line means an uncatchable death (stack overflow, FailFast, kill). A reset
  after STARTED tells the launcher user whether the host process exited (with its code) or a live
  host dropped the connection (`IpcWorker.DescribeStartedReset`).
- **Not covered:** PowerShell code a command runs in-process (`Invoke-Expression`, .NET calls) can
  always end the host; only a process per command could isolate it.

## Measured warm-path latency (installed 0.13.0-dev, Windows 11, warm daemon)

Mean of 20 sequential launcher invocations from a shell, output discarded (2026-10-23):

| Command | ms |
|---|---|
| `cmd.exe /c exit` (process-spawn floor) | 19 |
| `ps-bash -c ':'` | 301 |
| `ps-bash -c 'echo a \| cat'` | 328 |
| `pwsh -NoProfile -c 1` (cold PowerShell, for scale) | 389 |

So a warm `ps-bash -c` costs about 280 ms over the spawn floor, and a second command adds only about 27 ms: the cost is per
launcher invocation (launcher start, IPC connect, transpile, per-request setup), not per command. This is the number a
latency optimization (the spec suite's in-host runner, a persistent client) must beat; it has not been profiled by phase yet.

### Where the time goes (partial)

`PSBASH_TIMING=1 ps-bash -c CMD` prints `[ps-bash-timing] transpiled | host connected | executed: N ms` (ms since process start) to stderr.
Measured so far:

- `ps-bash --version` (launcher start only, no parse of a command, no IPC) costs about 106 ms in the 20-run mean above,
  so process start plus runtime init is roughly a third of a warm `-c`.
- Through `tman dev` (a per-invocation host, so the connect phase includes a cold runspace and is not the warm number):
  start to transpiled 90 to 115 ms, executed minus connected 75 to 90 ms.
- The warm-daemon split between connect and execute has NOT been measured: the installed release predates the flag and a
  dev build cannot be run against a shared daemon without `tman dev` forcing a per-invocation host. Measure it after the next release.

### Nested launcher (`bash -c` inside a command), by phase

Debug JIT dev build, Windows 11, heavily loaded machine (other agents' builds), 2026-11-15. Per-phase marks in the launcher
and host; medians of 9 warm calls per topology. A = explicit `PSBASH_IPC_ENDPOINT` (middle shell on slot 0); B = default
nested path (joins the enclosing host's session; middle shell on slot 1, inner launchers depth 2).

| Phase (warm) | ms |
|---|---|
| `Invoke-BashBash` spawn to launcher process start | 2 to 10 |
| process start to `Main` (runtime start, Debug JIT) | 100 to 360 |
| `Main` to transpiled (Debug JIT parse + emit) | 120 to 450 |
| endpoint resolve + warm-host check (`StartAsync`) | 50 to 170 |
| one BUSY refusal round trip (connect, env-block request, exit 76) | 50 to 160 |
| host: request read to worker acquired | 1 to 30; 200 to 700 when the slot's one warm runspace is still being replaced |
| host: env reset + `echo x` + exit frame | 70 to 250 |

Removed (`executor-slots.md` "Inside the enclosing session"): in B every inner launcher met slot 0 BUSY about 8 times and
backed off for the 250 ms spill delay before spilling (slot hosts are spawned detached, so the ancestry walk never saw it
was nested), then met its own enclosing slot BUSY once more: first connect to host request went from about 360 ms to
about 120 ms, 8 refusals to 0. The launcher now also resolves and reaches the host while it transpiles. A whole warm nested
call still costs about 0.8 to 1.2 s on this machine (A and B alike): what is left is launcher process start, JIT and
transpile, plus per-command host setup. `timeout 0.5 $SH -c` cannot fit that without running `bash -c` in-process.

## Script policy

ps-bash follows the computer's script policy (AppLocker, App Control), which PowerShell reports as `SystemPolicy`. Under an
enforced policy it does not run, and says so:

| Where | What happens |
|---|---|
| a command sent to the host | the reason on stderr, status 126; the host answers health "ready", so the launcher sends the command and gets the reason |
| the interactive shell, a full-screen command | the reason on stderr, status 126, before a prompt is drawn |
| `Import-Module PsBash` | stops with the reason; no function or alias of the module is defined |
| any ps-bash cmdlet in a limited session | refused with the reason (`BashCmdlet.BeginProcessing`) |

Refused as a whole, not run in PowerShell's Constrained Language Mode: the generated PowerShell calls .NET between a script's
commands, there each such call fails on its own and the script goes on, so after a `cd` that did not happen the next command would
work in another folder.

- One place asks, and it creates every runspace: `Cmdlets/ScriptPolicy.cs`, compiled into the host too (guard
  `ScriptPolicyGuardTests`). `PsBash.psm1` asks the same at its top, before it runs any command.
- An answer Windows does not give counts as an enforced policy.
- Under an audit policy nothing changes.
- PowerShell keeps the answer for the life of a process: a policy set later holds from the host's next start.

## Cold start

A cold start is a launcher with no host to reach: it spawns `ps-bash-host`, waits until the host answers health
"ready" (its first pooled runspace is built, `WorkerPool.IsReady`), then sends the command. `PSBASH_TRACE_STARTUP=1`
writes each host phase to the host log as `startup PHASE t=Nms` (N from the host process's start; `StartupTrace`);
`PSBASH_TIMING=1` gives the launcher's side.

Measured on build4-win (Windows 11, `tman --limit-cpus`), `ps-bash -c 'echo hi'` on a fresh endpoint, median of 5 cold
starts after the first (the first after an install also extracts the module and pays a cold disk: 3-6 s):

| | 1 CPU | 4 CPUs |
|---|---|---|
| v0.15.7 / main e5e1ccec | 2115-2310 ms | 2020-2090 ms |
| + host published ReadyToRun | 1220 ms | 1150 ms |
| + template: psm1 parsed beside the session state, SDK cmdlets from metadata | 1290-1340 ms | 1045-1075 ms |
| + engine primer | 1285-1310 ms | 900-910 ms |

Host phases at 4 CPUs, everything in (ms from host process start): `main` 118, module extraction check 30, base
session state 150, rest of the template 60, runspace open 30, setup script 75, psm1 residual 175, health-ready to
first request 85, first command 55. The launcher adds about 110 (process start, transpile, spawn). Before, at 4 CPUs,
the same first runspace took 1.8 s: System.Management.Automation and the PsBash assemblies were JIT-compiled on every
host start.

- **ReadyToRun** (`PsBash.Host.csproj`, any publish with a RID): the first runspace went from 1.9 s to 1.1 s on one core.
  Off-path assemblies (Roslyn for `Add-Type`, WCF, legacy data, speech) stay IL: precompiling them added ~25 MB.
- **The template's two halves in parallel** (`RunspaceTemplate.Build`): the psm1 is read and parsed (~0.1 s) while the
  session state is built. No gain on one core.
- **Engine primer** (`EnginePrimer`): PowerShell's per-process start (runspace open, first compile) runs in an
  empty runspace beside the template. The first runspace's setup script and psm1 residual then cost ~250 ms instead
  of ~400. No gain on one core, no loss.
- **Tried, no gain:** warming one spare at a time until the first is up (the pool warms two at once): on one core
  the two shared work and the first was ready no later.
- **Left:** `CreateDefault2` (~70-100 ms), the psm1 residual (~175 ms, mostly first-time JIT of the IL cmdlets
  assembly, which is extracted at run time and so not precompiled), and the 50 ms health poll interval.
