using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using PsBash.Core.Runtime.Compaction;
using PsBash.Core.Runtime.Ipc;

namespace PsBash.Core.Runtime;

/// <summary>
/// Host process lifetime model for an <see cref="IpcWorker"/>. REFACTOR-7.
/// </summary>
public enum Lifetime
{
    /// <summary>
    /// One private <c>ps-bash-host</c> per launcher invocation. The worker spawns
    /// a fresh host on a process-local endpoint (see
    /// <see cref="IpcTransportFactory.ResolvePerInvocationEndpoint"/>), owns the
    /// <see cref="System.Diagnostics.Process"/> handle, and kills the host tree
    /// when it is disposed. The host therefore never outlives its single client,
    /// which contains the pipe-inheritance hazard within the launcher's lifetime
    /// and gives every invocation a hard process boundary.
    /// <para>Opt-in via <c>PSBASH_PER_INVOCATION=1</c>. No longer the default for
    /// <c>-c</c> — see <see cref="Daemon"/> — but retained for callers that need a
    /// fresh host process per command.</para>
    /// </summary>
    PerInvocation,

    /// <summary>
    /// Long-lived shared daemon on the canonical per-session endpoint
    /// (<see cref="IpcTransportFactory.ResolveEndpoint(string)"/>; one daemon per
    /// <c>(user, session)</c>). The worker connects
    /// to an existing healthy host if one answers, otherwise spawns one (single-
    /// flighted via <c>HostSpawnLock</c>) and leaves it running for subsequent
    /// launchers. The worker does NOT kill the host on dispose. This is the
    /// shared-socket daemon-reuse path; it pays for the cross-launcher
    /// ownership/health guardrails and the dup2-detach hang fix.
    /// <para><b>Default for the non-interactive modes</b> (<c>-c</c>, stdin pipe,
    /// script file) as of the pooled-host change: a <c>-c</c> invocation pays the
    /// host runspace cold-start only on the first call, then reuses the warm
    /// daemon. Each connection gets its OWN runspace from a discard-on-release
    /// pool (<c>WorkerPool</c>), so <b>runspace-scoped</b> state (functions,
    /// variables, imported modules) does not leak across commands.
    /// <b>Process-global</b> state is handled too: the current directory is set
    /// per invocation by the launcher's cwd preamble, and as of R06 the launcher's
    /// full environment block travels with each request and the host resets its
    /// process environment to exactly that block before running (serialized by
    /// the host execution lease), so <c>export</c> in one <c>-c</c> is NOT
    /// visible to the next — matching a fresh <c>bash -c</c>. Other callers:
    /// <c>ps-bash host restart</c> (<c>HostCommands.cs</c>).</para>
    /// <para>It is <b>not</b> used by the interactive REPL. The interactive
    /// launcher path (<c>Program.RunHostUnderPtyAsync</c> and the legacy
    /// inherited-stdio fallback in <c>Program.cs</c>) spawns its host
    /// <i>directly</i> — <c>PtySpawner</c> / <c>Process.Start</c> with
    /// <c>--interactive --launcher-pid</c> — and never reaches
    /// <see cref="IpcWorker"/> at all. An interactive host is PTY-bound and must
    /// not be shared across launchers (keystroke cross-talk); a fresh host per
    /// session is guaranteed because the interactive path bypasses this
    /// discovery branch entirely. See <c>docs/specs/host-lifecycle-contract.md</c>
    /// and <c>docs/specs/pty.md</c> §10.5.</para>
    /// </summary>
    Daemon,
}

/// <summary>
/// AOT-safe launcher-side <see cref="IWorker"/> that proxies command execution
/// to an out-of-process <c>ps-bash-host</c> over a duplex IPC transport
/// (Unix socket on POSIX, named pipe on Windows).
/// </summary>
/// <remarks>
/// <para>Two host lifetimes are supported (REFACTOR-7), selected via the
/// <see cref="Lifetime"/> argument to <see cref="StartAsync"/>:</para>
/// <para><see cref="Lifetime.PerInvocation"/> (default): the worker spawns a
/// private host on a process-local endpoint, owns the process handle, and kills
/// the host tree on <see cref="DisposeAsync"/>. There is no daemon discovery,
/// no ownership classification, and no obsolete-host handshake — the endpoint
/// is private to this launcher.</para>
/// <para><see cref="Lifetime.Daemon"/>: discovery is socket-direct against the
/// canonical per-session endpoint. If the connect fails, the host binary is spawned
/// and connect is retried until the socket accepts or the timeout elapses. The
/// host is left running for the next launcher. There is no lock file, no session
/// id, and no fallback to an SDK host worker — failure to reach the host throws
/// <see cref="HostUnavailableException"/>.</para>
/// </remarks>
public sealed class IpcWorker : IWorker
{
    // Mutable only for executor-slot spill (docs/specs/executor-slots.md): slot 0 is the endpoint the launcher resolved,
    // a busy host sends the next command to slot k = ResolveSlotEndpoint(_baseEndpoint, k).
    private string _scheme;
    private string _endpoint;
    private string _baseEndpoint;
    private int _slot;
    private readonly string _hostBinaryPath;
    private readonly TimeSpan _startupTimeout;
    private readonly TimeSpan _startupPollInterval;
    private Lifetime _lifetime;
    // Serializes ExecuteAsync / QueryAsync on this worker. One request in flight at
    // a time is already the de facto model (a launcher issues one command; the pool
    // gives each -c connection its own worker), and it makes QueryAsync's temporary
    // OutputCallback swap safe: without it a concurrent request could observe or
    // clobber the swapped-in collector and misroute output frames.
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    // PerInvocation only: the private host process this worker owns and kills on
    // dispose. Null for Daemon lifetime (the shared host outlives this worker).
    private Process? _ownedHost;
    // PerInvocation on Windows: the Job Object around _ownedHost, so a hard-killed owner takes the host AND
    // everything the host started (a background job's children) with it.
    private PsBash.Core.Runtime.Processes.WindowsProcessTree? _ownedTree;
    // Daemon only: the host PID resolved when the daemon was confirmed reachable
    // (optimistic local reuse, or a fresh spawn). Lets ExchangeOnceAsync arm its
    // liveness watchdog WITHOUT re-reading + re-parsing the sidecar per command
    // (B). 0 = not yet resolved; reset to 0 on retire/respawn so it re-resolves.
    private int _cachedHostPid;
    private int _disposed;

    /// <summary>
    /// Test seam: count of actual host <see cref="Process.Start(ProcessStartInfo)"/> calls, keyed by
    /// <c>scheme:endpoint</c>. The concurrent-cold-start test asserts single-flight
    /// spawned exactly one host for its (unique) endpoint. Keyed by endpoint so it
    /// is immune to spawns on any other endpoint running concurrently — never read
    /// in production.
    /// </summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> SpawnCounts = new();

    public Action<string>? OutputCallback { get; set; }

    /// <summary>Receives STDERR frames (exact bytes, LF included) instead of the launcher's console. Null = console.</summary>
    public Action<string>? ErrorCallback { get; set; }

    /// <summary>OS pid of the private host this worker owns (<see cref="Lifetime.PerInvocation"/>); 0 otherwise.</summary>
    public int OwnedHostPid => _ownedHost?.Id ?? 0;

    /// <summary>
    /// Freeze (<paramref name="suspend"/>) or thaw the private host this worker owns and everything it started
    /// (<c>kill -STOP</c> / <c>kill -CONT</c> on a background job in its own host, docs/specs/background-jobs.md §11).
    /// Windows: every member of the host's Job Object. POSIX: the host, then each live descendant by parent pid (its
    /// children lead process groups of their own, so a group signal would miss them). False when there is no owned
    /// host or nothing could be reached.
    /// </summary>
    public bool SuspendOwnedHost(bool suspend)
    {
        if (_ownedHost is not { } host) return false;
        int pid;
        try { if (host.HasExited) return false; pid = host.Id; }
        catch (InvalidOperationException) { return false; }
        if (OperatingSystem.IsWindows())
            return _ownedTree?.SetSuspended(suspend) ?? PsBash.Core.Runtime.Processes.JobProcess.SuspendProcess(pid, suspend);
        // Stop the host first, so it starts nothing more while its tree is walked; resume the tree before the host.
        bool any = false;
        if (suspend) any |= PsBash.Core.Runtime.Processes.JobProcess.SuspendProcess(pid, true);
        foreach (var child in PsBash.Core.Platform.ProcessInfo.Descendants(pid))
            any |= PsBash.Core.Runtime.Processes.JobProcess.SuspendProcess(child, suspend);
        if (!suspend) any |= PsBash.Core.Runtime.Processes.JobProcess.SuspendProcess(pid, false);
        return any;
    }

    /// <summary>The endpoint of the host this worker runs its command on (the executor slot it settled on).</summary>
    public string Endpoint => _endpoint;

    public bool HasExited => _disposed != 0;

    private IpcWorker(string scheme, string endpoint, string hostBinaryPath, TimeSpan timeout, TimeSpan poll, Lifetime lifetime)
    {
        _scheme = scheme;
        _endpoint = endpoint;
        _baseEndpoint = endpoint;
        _hostBinaryPath = hostBinaryPath;
        _startupTimeout = timeout;
        _startupPollInterval = poll;
        _lifetime = lifetime;
    }

    /// <summary>
    /// Test seam (R05): build a worker bound to <paramref name="scheme"/>:<paramref name="endpoint"/>
    /// WITHOUT the <see cref="StartAsync"/> discovery/spawn handshake, so a
    /// scripted in-process host double — served over a real
    /// <see cref="IIpcTransport"/> speaking <see cref="HostProtocol"/> frames —
    /// can be dialed directly and exercised through <see cref="SendRequestAsync"/>.
    /// Never used in production.
    /// </summary>
    internal static IpcWorker ConnectForTest(
        string scheme, string endpoint, string hostBinaryPath, Lifetime lifetime = Lifetime.Daemon)
        => new(scheme, endpoint, hostBinaryPath, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(50), lifetime);

    /// <summary>
    /// Start a worker against <c>ps-bash-host</c>. With
    /// <see cref="Lifetime.PerInvocation"/> (default) a fresh private host is
    /// spawned on a process-local endpoint and owned by the returned worker;
    /// with <see cref="Lifetime.Daemon"/> the worker connects to the canonical
    /// per-session daemon, spawning one only if no healthy host answers. Throws
    /// <see cref="HostUnavailableException"/> if the binary is missing or fails
    /// to come up within the startup timeout.
    /// </summary>
    public static async Task<IpcWorker> StartAsync(
        string hostBinaryPath,
        TimeSpan? startupTimeout = null,
        TimeSpan? startupPollInterval = null,
        Lifetime lifetime = Lifetime.PerInvocation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hostBinaryPath);

        ProcessIdentity? sessionAnchor = null;
        string? enclosingHostEndpoint = null;
        var (scheme, endpoint) = lifetime == Lifetime.PerInvocation
            ? IpcTransportFactory.ResolvePerInvocationEndpoint()
            : IpcTransportFactory.ResolveEndpoint(null, out sessionAnchor, out enclosingHostEndpoint);
        var timeout = startupTimeout ?? GetStartupTimeout();
        var poll = startupPollInterval ?? TimeSpan.FromMilliseconds(50);
        var worker = new IpcWorker(scheme, endpoint, hostBinaryPath, timeout, poll, lifetime)
        {
            _sessionAnchor = sessionAnchor,
            _insideEnclosingHost = enclosingHostEndpoint is not null,
        };
        if (lifetime == Lifetime.PerInvocation)
            await worker.SpawnPrivateHostAsync(ct).ConfigureAwait(false);
        else if (enclosingHostEndpoint is { } inside)
            await worker.StartPastEnclosingHostAsync(inside, ct).ConfigureAwait(false);
        else
            await worker.EnsureHostReachableAsync(ct).ConfigureAwait(false);
        return worker;
    }

    /// <summary>
    /// A launcher started by a host's command (docs/specs/executor-slots.md, joining the enclosing session). That host
    /// is running the command that started us, and the slots below it were busy when its own launcher spilled past
    /// them, so asking any of them first only buys BUSY round trips: start at the slot after the enclosing host, or
    /// on a private host when that is past the last slot.
    /// </summary>
    private async Task StartPastEnclosingHostAsync(string enclosingHostEndpoint, CancellationToken ct)
    {
        int first = FirstSlotPastEnclosingHost(enclosingHostEndpoint);
        if (first > IpcTransportFactory.MaxExecSlots)
        {
            await MoveToOverflowOrPrivateHostAsync(ct).ConfigureAwait(false);
            return;
        }
        _slot = first;
        (_scheme, _endpoint) = IpcTransportFactory.ResolveSlotEndpoint(_scheme, _baseEndpoint, first);
        await EnsureHostReachableAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The first executor slot a launcher inside the host serving <paramref name="enclosingHostEndpoint"/> tries.</summary>
    internal static int FirstSlotPastEnclosingHost(string enclosingHostEndpoint)
        => IpcTransportFactory.SlotIndexOf(enclosingHostEndpoint) + 1;

    /// <summary>
    /// A nested launcher found every executor slot busy (they may be its own ancestor chain, so it must not wait on
    /// them): run on a warm overflow slot of the session when a ticket is free, else on a private host. A ticket is
    /// exclusive, so its slot is never an ancestor's: an ancestor on an overflow slot holds that slot's ticket.
    /// REGRESSION (private-host churn): a nested launcher (a script's `bash r.sh`, `awk system()`) went straight to a
    /// private host, ~3 CPU-seconds of cold start each; with ~7 agents keeping the slots busy that was most of the
    /// private hosts still started after overflow slots existed (15 of 25 in 25 minutes).
    /// </summary>
    private async Task MoveToOverflowOrPrivateHostAsync(CancellationToken ct)
    {
        if (ExecOverflowTicket.TryAcquire(_scheme, _baseEndpoint, ExecOverflowTicket.Max()) is { } ticket)
        {
            if (ticket.Exclusive)
            {
                _overflowTicket = ticket;
                _slot = IpcTransportFactory.OverflowSlot(ticket.Index);
                (_scheme, _endpoint) = IpcTransportFactory.ResolveSlotEndpoint(_scheme, _baseEndpoint, _slot);
                if (!AssumeSlotHostsReachableForTest)
                    await EnsureHostReachableAsync(ct).ConfigureAwait(false);
                return;
            }
            ticket.Dispose();   // unguarded (no lock files): its slot could be an ancestor's
        }
        await MoveToPrivateHostAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Every slot is busy (or held by our own ancestor chain): run on a private per-invocation host instead.</summary>
    private async Task MoveToPrivateHostAsync(CancellationToken ct)
    {
        _lifetime = Lifetime.PerInvocation;
        if (PrivateHostEndpointForTest is { } scripted)
        {
            (_scheme, _endpoint) = ("unix", scripted);
            return;
        }
        (_scheme, _endpoint) = IpcTransportFactory.ResolvePerInvocationEndpoint();
        await SpawnPrivateHostAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// REFACTOR-7 PerInvocation path. The endpoint is process-local and was
    /// just minted by <see cref="IpcTransportFactory.ResolvePerInvocationEndpoint"/>,
    /// so no listener can already be answering it — there is nothing to discover,
    /// no ownership to classify, and no obsolete host to retire. Verify the
    /// binary, spawn it bound to the private endpoint, and wait for it to accept.
    /// The worker keeps the <see cref="Process"/> handle and kills the tree on
    /// <see cref="DisposeAsync"/> so the host never outlives this launcher.
    /// </summary>
    private async Task SpawnPrivateHostAsync(CancellationToken ct)
    {
        if (!File.Exists(_hostBinaryPath))
            throw new HostUnavailableException(
                $"ps-bash-host binary not found at '{_hostBinaryPath}'. Cannot start host.");

        await SpawnAndWaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Settles on an endpoint where a host of our build answers, starting one where none does. A slot whose host is of
    /// another build or protocol and runs someone's command is passed over: that host finishes, a later launcher retires
    /// it, and our command is never sent there (it could be idle by then, and an older protocol reads a request
    /// differently). Past the last slot: an overflow slot of our own ticket, and past that a private host.
    /// </summary>
    private async Task EnsureHostReachableAsync(CancellationToken ct)
    {
        while (!await TryReachHostAsync(ct).ConfigureAwait(false))
        {
            if (_overflowTicket is not null)
            {
                await MoveToPrivateHostAsync(ct).ConfigureAwait(false);
                return;
            }
            if (_slot >= IpcTransportFactory.MaxExecSlots)
            {
                await MoveToOverflowOrPrivateHostAsync(ct).ConfigureAwait(false);
                return;
            }
            _slot++;
            (_scheme, _endpoint) = IpcTransportFactory.ResolveSlotEndpoint(_scheme, _baseEndpoint, _slot);
        }
    }

    /// <summary>Reaches or starts a host of our build at the current endpoint; false when another build's busy host has it.</summary>
    private async Task<bool> TryReachHostAsync(CancellationToken ct)
    {
        // 0) OPTIMISTIC LOCAL REUSE (A). If the sidecar names a LIVE process
        // running OUR build, skip the health round-trip entirely — the command's
        // own connect, backed by the full reset→retire→respawn recovery in
        // SendRequestAsync, IS the liveness test. Two wins under overload:
        //   • one fewer host connection per command on the happy path (the health
        //     probe + the command were two separate connects);
        //   • no 750 ms health-probe that misclassifies a BUSY-but-healthy daemon
        //     as Unhealthy/Starting and shoves the launcher into a needless
        //     spawn/replace — i.e. the launcher stops manufacturing load exactly
        //     when the system is already saturated.
        // The local check is purely file/process inspection (no socket): build
        // identity proves it is not an obsolete daemon (a mismatch falls through
        // to the full replace path), and a live PID proves there is something to
        // talk to (a dead/stale sidecar falls through to spawn). Anything the
        // local check can't vouch for takes the original probe+spawn path below.
        var localMeta = HostMetadata.TryRead(_scheme, _endpoint);
        if (ShouldReuseLocally(localMeta, _hostBinaryPath))
        {
            _cachedHostPid = localMeta!.Pid; // (B) skip the per-command sidecar re-read
            return true;
        }

        // 1) Probe the canonical socket. If a compatible host answers the health
        // handshake, reuse it. A host that answers but is Starting is waited out;
        // an obsolete (protocol/build mismatch) host is handled under the spawn
        // lock below (retired and replaced once idle, passed over while busy).
        var initial = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), ct).ConfigureAwait(false);
        if (initial == HostHealthState.Healthy && CurrentHostMatchesLauncher())
            return true;
        if (initial == HostHealthState.Starting && await WaitForHealthyAsync(ct).ConfigureAwait(false))
            return true;

        // 2) No reusable host answered. Single-flight the spawn: when N launchers
        // race from cold, exactly ONE runs the classify→graceful→retire→spawn path
        // while the rest wait for its host. Without this, every launcher spawns a
        // host and — because UnixSocketTransport unlinks-before-bind and the
        // Windows pipe allows 16 instances — N-1 become orphan runspaces (the
        // concurrent-cold-start thundering herd). The lock is endpoint-scoped, so
        // an isolated test endpoint never serializes against the real daemon.
        var deadline = new HostStartupDeadline(_startupTimeout);
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            using (var spawnLock = HostSpawnLock.TryAcquire(_scheme, _endpoint, out bool lockUnavailable))
            {
                if (spawnLock is not null)
                {
                    // We hold the spawn right — run the full replace-or-spawn path.
                    return await SpawnOrReplaceHostAsync(ct).ConfigureAwait(false);
                }
                if (lockUnavailable)
                {
                    // The lock file itself couldn't be created (e.g. unwritable temp).
                    // No lock-holder will ever appear, so waiting-for-winner below would
                    // hang forever with a misleading error. Degrade to an unguarded
                    // spawn — never worse than the pre-lock behavior.
                    return await SpawnOrReplaceHostAsync(ct).ConfigureAwait(false);
                }
            }

            // A concurrent launcher holds the spawn lock. Wait for its host to come
            // up instead of spawning our own; reuse the moment it answers healthy.
            var state = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), ct).ConfigureAwait(false);
            if (state == HostHealthState.Healthy && CurrentHostMatchesLauncher())
                return true;

            // The lock holder's host is the one starting: wait on while it is (PendingHostSpawn names it).
            if (!deadline.Continue(() => HostStartupDeadline.CpuOf(PendingHostSpawn.TryRead(_endpoint))))
                throw new HostUnavailableException(
                    $"ps-bash-host did not become reachable within {deadline.Describe()} " +
                    "(a concurrent launcher held the spawn lock but no healthy host appeared).");

            try { await Task.Delay(_startupPollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
        }
    }

    /// <summary>
    /// True when a host currently answering the canonical endpoint is the same
    /// build/binary this launcher would spawn (or there is no sidecar to compare,
    /// which <see cref="HostOwnership.MetadataMatchesLauncher"/> treats as a
    /// match). Used both for initial reuse and for the wait-for-winner path.
    /// </summary>
    /// <summary>
    /// Local-only (no socket) decision for the optimistic-reuse fast path (A): may
    /// the launcher send its command straight to the daemon the sidecar describes,
    /// skipping the health round-trip? True only when the sidecar exists, names OUR
    /// build (so an obsolete daemon is NOT silently reused), and its PID is alive
    /// (so a stale sidecar is NOT trusted). Every false answer falls through to the
    /// full probe/spawn/replace path, which keeps all the ownership-safety gates.
    /// </summary>
    private bool ShouldReuseLocally(HostMetadata? meta, string hostBinaryPath)
        => ShouldReuseLocally(meta, hostBinaryPath, HostProtocol.BuildIdentityFor(hostBinaryPath), IsProcessAlive);

    // Pure seam: build identity + liveness are injected so the decision is unit-
    // testable without a real binary or a live process.
    internal static bool ShouldReuseLocally(
        HostMetadata? meta, string hostBinaryPath, string expectedBuildIdentity, Func<int, bool> isAlive)
    {
        if (meta is null) return false; // no known daemon → must probe/spawn
        if (!HostOwnership.MetadataMatchesLauncher(meta, hostBinaryPath, expectedBuildIdentity))
            return false;               // obsolete/foreign build → full replace path
        return meta.Pid > 0 && isAlive(meta.Pid); // stale sidecar → full spawn path
    }

    private bool CurrentHostMatchesLauncher()
        => HostOwnership.MetadataMatchesLauncher(
               HostMetadata.TryRead(_scheme, _endpoint),
               _hostBinaryPath,
               // Stamp the expected identity with the host binary we would spawn,
               // so a daemon running an OLDER build of the same <Version> is
               // classified Obsolete and replaced (the host records the matching
               // stamp from its own Environment.ProcessPath). Without the stamp a
               // recompiled-but-not-version-bumped host is silently reused.
               HostProtocol.BuildIdentityFor(_hostBinaryPath));

    /// <summary>
    /// The spawn/replace path, run ONLY by the launcher holding the
    /// <see cref="HostSpawnLock"/>. Re-probes under the lock (a prior winner may
    /// have brought a host up while we waited to acquire), then classifies
    /// ownership, retires an idle obsolete host, kills a wedged owned host,
    /// cleans endpoint+sidecar artifacts, and spawns a fresh host. All the
    /// ownership-safety gates from docs/specs/host-lifecycle-contract.md are
    /// preserved — single-flight only ensures one launcher executes them at a time.
    /// False when an obsolete host runs someone's command: it is left alone, and the caller goes elsewhere.
    /// </summary>
    private async Task<bool> SpawnOrReplaceHostAsync(CancellationToken ct)
    {
        // Re-derive health under the lock. A compatible host that appeared while we
        // waited for the lock means there is nothing to spawn.
        var state = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), ct).ConfigureAwait(false);
        if (state == HostHealthState.Starting)
        {
            // A host answering Starting has bound and is warming its runspace: wait for it. Falling
            // through re-probed it as Starting (not Unhealthy), proved ownership from its sidecar, and
            // killed it to spawn a replacement, every time a launcher was cancelled mid-start.
            state = await WaitForHealthyAsync(ct).ConfigureAwait(false)
                ? HostHealthState.Healthy
                : await CheckHealthAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
        else if (state == HostHealthState.Unhealthy)
        {
            if (await WaitForPendingSpawnAsync(ct).ConfigureAwait(false))
                return true; // a host a killed launcher started came up; nothing to spawn
            // What came up instead may be a host of another build, with someone's command on it by now.
            state = await CheckHealthAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        }
        if (state == HostHealthState.Healthy)
        {
            if (CurrentHostMatchesLauncher()) return true;
            state = HostHealthState.Obsolete; // answered but wrong build
        }

        // Classify what cleanup we are allowed to do BEFORE touching anything. The
        // metadata sidecar is the ownership proof; without it, only the endpoint
        // artifact may be unlinked, never a process.
        var metadata = HostMetadata.TryRead(_scheme, _endpoint);
        var decision = HostOwnership.Classify(metadata, Environment.UserName, out var unsafeReason);
        if (decision == HostOwnership.CleanupDecision.UnsafeToTouch)
            throw new HostUnavailableException(
                $"Cannot replace ps-bash-host at {_scheme}:{_endpoint} — {unsafeReason}.");
        // Only at an explicit endpoint: a host that did not say which rights it has (UnixSocketTransport) but lives on.
        if (OperatingSystem.IsWindows() && decision == HostOwnership.CleanupDecision.SafeProcessShutdown
            && !ProcessRights.MayReplace(ProcessRights.Administrator, ProcessRights.OfProcess(metadata!.Pid)))
        {
            if (StaleArtifactReaper.IsHostAlive(metadata.Pid))
                throw new HostUnavailableException(
                    $"Cannot replace ps-bash-host at {_scheme}:{_endpoint} — it is not known to run with the same rights as this ps-bash.");
            // The host ended, perhaps before a restart of the computer, and its pid may be another program's now: only
            // the socket and the sidecar are left to clean up.
            decision = HostOwnership.CleanupDecision.SafeArtifactCleanup;
        }

        // Also a live host of ours by its sidecar that gave no health answer in time: a long command can keep the machine
        // too busy for that. (Such a host of our own build is not looked at here: ShouldReuseLocally.)
        if (state == HostHealthState.Obsolete || decision == HostOwnership.CleanupDecision.SafeProcessShutdown)
        {
            // Retire it only while it runs no one's command (HostRetire). The claim is one plain line, which hosts of
            // every protocol with executor slots read alike. A later launcher retires a busy one once it is idle.
            // REGRESSION: after every install, the first launcher to reach each older-build slot host shut it down and
            // killed it mid-command, ending another agent's long command with exit 125.
            // REGRESSION: a host of another RELEASE (its payload names another build or protocol) was still ended so.
            switch (await HostRetire.TryRetireIdleAsync(NewTransport, HostProtocol.DefaultShutdownDeadlineMs, ct).ConfigureAwait(false))
            {
                case HostRetire.Outcome.Busy:
                    return false;
                case HostRetire.Outcome.Retired:
                    await WaitForListenerGoneAsync(GetShutdownDeadline(), ct).ConfigureAwait(false);
                    break;
                case HostRetire.Outcome.Unreachable when state == HostHealthState.Obsolete:
                    // It answers a health request but not the claim: give it a chance to drain and exit cleanly before
                    // we touch the endpoint. The wait is bounded, so an unresponsive host cannot block startup forever.
                    await TryRequestGracefulShutdownAsync(GetShutdownDeadline(), ct).ConfigureAwait(false);
                    break;
            }
        }

        // Re-probe after graceful attempt.
        var post = await CheckHealthAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false);
        bool weOwnIt = decision == HostOwnership.CleanupDecision.SafeProcessShutdown && metadata is not null;

        // A host that is still answering and that we cannot prove ownership of must
        // NOT be cleaned up — surface rather than risk a recycled-PID wrong kill.
        if (post != HostHealthState.Unhealthy && !weOwnIt)
        {
            throw new HostUnavailableException(
                $"ps-bash-host at {_scheme}:{_endpoint} is alive but did not shut down gracefully " +
                $"and has no ownership proof to authorize a process kill.");
        }

        // Kill the recorded owner before retiring the endpoint. Doing this on the
        // Unhealthy path too is deliberate (#8): the 250ms re-probe misclassifies a
        // slow-but-alive owned host as Unhealthy, and if we only unlink the endpoint
        // without killing it, on Windows it keeps serving the SAME pipe name — so
        // launchers then round-robin between the orphan and the fresh replacement
        // (split env/cwd, stale build). A genuinely dead host makes this a no-op.
        if (weOwnIt)
        {
            // Best effort: a host that survives is orphaned from the socket path we unlink
            // and rebind below, so it cannot split clients between two servers.
            TryKillRecordedHost(metadata!);
        }

        // Endpoint and sidecar artifacts may now be cleaned: unlink the socket file and
        // remove the sidecar so the next launcher does not see ghost ownership.
        IpcTransportFactory.RetireEndpoint(_scheme, _endpoint);
        HostMetadata.Remove(_scheme, _endpoint);

        // No healthy host running — spawn one. Verify the binary first so the
        // exception names the actual problem.
        if (!File.Exists(_hostBinaryPath))
            throw new HostUnavailableException(
                $"ps-bash-host binary not found at '{_hostBinaryPath}'. Cannot start host.");

        await SpawnAndWaitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// Best-effort termination of a host process whose ownership has already
    /// been classified as <see cref="HostOwnership.CleanupDecision.SafeProcessShutdown"/>.
    /// Re-verifies pid liveness and executable match immediately before kill so
    /// a PID reused between classification and termination cannot be hit.
    /// </summary>
    /// <returns>
    /// <c>true</c> when the recorded host is confirmed gone (already dead, PID reused,
    /// or killed and observed to exit); <c>false</c> when it is still alive after the
    /// kill attempt (permission denied / wedged handle). The caller uses this to avoid
    /// spawning a second named-pipe server alongside a surviving host (split-brain).
    /// </returns>
    private static bool TryKillRecordedHost(HostMetadata metadata)
    {
        // Never target the launcher's own process. An in-process host (tests) or
        // a recycled PID that happens to equal ours must not make the launcher
        // kill itself / its own process tree.
        if (metadata.Pid == Environment.ProcessId) return true;
        var (alive, exe) = HostOwnership.ProbeProcess(metadata.Pid);
        if (!alive) return true;
        if (!string.IsNullOrEmpty(exe) &&
            !string.Equals(
                Path.GetFullPath(exe),
                Path.GetFullPath(metadata.ExecutablePath),
                StringComparison.OrdinalIgnoreCase))
        {
            // PID was reused between Classify and now — the recorded host is gone.
            return true;
        }

        try
        {
            using var proc = Process.GetProcessById(metadata.Pid);
            proc.Kill(entireProcessTree: true);
            // Bounded wait so a wedged kernel handle doesn't stall startup; the
            // outer loop times out via _startupTimeout regardless. Returns true iff
            // the process actually exited within the window.
            return proc.WaitForExit(2_000);
        }
        catch (ArgumentException) { return true; }            // exited between probe and kill
        catch (InvalidOperationException) { return true; }    // same
        catch (System.ComponentModel.Win32Exception) { return false; } // permission denied; still alive
        catch (AggregateException) { return false; }          // the same, for part of its tree
    }

    /// <summary>
    /// Send a <see cref="Mode.Shutdown"/> request to the current host and wait
    /// up to <paramref name="deadline"/> for it to acknowledge and stop
    /// listening. Best-effort — any failure (timeout, connection refused,
    /// protocol error from an older host that does not understand the
    /// frame) is swallowed: the caller already plans to retire the endpoint
    /// and spawn a replacement.
    /// </summary>
    private async Task TryRequestGracefulShutdownAsync(TimeSpan deadline, CancellationToken ct)
    {
        try
        {
            using var sdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            sdCts.CancelAfter(deadline);
            await using var transport = NewTransport();
            using var stream = await transport.ConnectAsync(sdCts.Token).ConfigureAwait(false);
            var deadlineMs = (int)Math.Min(deadline.TotalMilliseconds, int.MaxValue);
            await HostProtocol.WriteRequestAsync(stream, new Mode.Shutdown(deadlineMs), sdCts.Token).ConfigureAwait(false);
            await HostProtocol.ReadResponseAsync(stream, _ => { }, sdCts.Token).ConfigureAwait(false);
        }
        catch (SocketException) { /* host already gone */ }
        catch (IOException) { /* old host or wedged — fall through to endpoint cleanup */ }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* deadline */ }

        await WaitForListenerGoneAsync(deadline, ct).ConfigureAwait(false);
    }

    private async Task WaitForListenerGoneAsync(TimeSpan deadline, CancellationToken ct)
    {
        // Wait briefly for the listener to actually disappear so the spawn
        // step has a chance to bind. Bounded by the same deadline so a wedged
        // host cannot stall the launcher indefinitely.
        var waitDeadline = DateTime.UtcNow + deadline;
        while (DateTime.UtcNow < waitDeadline)
        {
            ct.ThrowIfCancellationRequested();
            var state = await CheckHealthAsync(TimeSpan.FromMilliseconds(150), ct).ConfigureAwait(false);
            if (state == HostHealthState.Unhealthy) return;
            try { await Task.Delay(_startupPollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
        }
    }

    private static TimeSpan GetShutdownDeadline()
        => TimeSpan.FromMilliseconds(HostProtocol.DefaultShutdownDeadlineMs);

    /// <summary>
    /// Under the spawn lock, with no host answering: wait for a host an earlier lock holder started
    /// but did not live to see come up (<see cref="PendingHostSpawn"/>). True when it answers healthy
    /// and is our build. A recorded host still not up after the startup window is killed so it cannot
    /// bind later and orphan the replacement this launcher is about to start.
    /// </summary>
    private async Task<bool> WaitForPendingSpawnAsync(CancellationToken ct)
    {
        if (_lifetime == Lifetime.PerInvocation || _scheme != "unix") return false;
        var pending = PendingHostSpawn.TryRead(_endpoint);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            switch (PendingHostSpawn.Judge(pending, DateTime.UtcNow, _startupTimeout, static id => id.IsRunning()))
            {
                case PendingHostSpawn.Verdict.None:
                    return false;
                case PendingHostSpawn.Verdict.Abandon:
                    PendingHostSpawn.TryKill(pending!.Value);
                    return false;
            }

            var state = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), ct).ConfigureAwait(false);
            if (state == HostHealthState.Starting)
                return await WaitForHealthyAsync(ct).ConfigureAwait(false) && CurrentHostMatchesLauncher();
            if (state == HostHealthState.Healthy)
                return CurrentHostMatchesLauncher();
            if (state == HostHealthState.Obsolete)
                return false;

            try { await Task.Delay(_startupPollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
        }
    }

    private async Task<bool> WaitForHealthyAsync(CancellationToken ct)
    {
        // The host answered "starting": it is bound and its sidecar names it, so its CPU shows whether it still is.
        var deadline = new HostStartupDeadline(_startupTimeout);
        while (deadline.Continue(() => HostStartupDeadline.CpuOfPid(HostMetadata.TryRead(_scheme, _endpoint)?.Pid ?? 0)))
        {
            ct.ThrowIfCancellationRequested();
            var state = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), ct).ConfigureAwait(false);
            if (state == HostHealthState.Healthy) return true;
            // Obsolete never turns Healthy (another protocol/build): stop waiting so the caller replaces it.
            if (state is HostHealthState.Unhealthy or HostHealthState.Obsolete) return false;

            try { await Task.Delay(_startupPollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
        }

        return false;
    }

    private async Task<HostHealthState> CheckHealthAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeCts.CancelAfter(timeout);
            await using var probe = NewTransport();
            using var stream = await probe.ConnectAsync(probeCts.Token).ConfigureAwait(false);
            await HostProtocol.WriteRequestAsync(stream, new Mode.Health(), probeCts.Token).ConfigureAwait(false);

            var lines = new List<string>(capacity: 1);
            var exitCode = await HostProtocol.ReadResponseAsync(
                stream,
                line => lines.Add(line),
                probeCts.Token).ConfigureAwait(false);

            if (exitCode == 0 && lines.Count == 1 && lines[0] == HostProtocol.HealthPayload)
                return HostHealthState.Healthy;
            if (exitCode == HostProtocol.HealthStartingExitCode
                && lines.Count == 1
                && lines[0] == HostProtocol.HealthStartingPayload)
                return HostHealthState.Starting;
            // The host answered the health frame but the payload doesn't match
            // this build's expected payload — protocol or build identity has
            // drifted. Treat as obsolete so the caller can request graceful
            // shutdown rather than silently retiring the endpoint.
            if (lines.Count == 1 && lines[0].StartsWith("ps-bash-host", StringComparison.Ordinal))
                return HostHealthState.Obsolete;
            return HostHealthState.Unhealthy;
        }
        catch (SocketException) { return HostHealthState.Unhealthy; }
        catch (IOException) { return HostHealthState.Unhealthy; }
        catch (TimeoutException) { return HostHealthState.Unhealthy; }
        // A pipe whose DACL does not admit this token (e.g. a restricted-token sandbox
        // against an owner-only pipe) — unreachable, not a launcher crash.
        catch (UnauthorizedAccessException) { return HostHealthState.Unhealthy; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return HostHealthState.Unhealthy; }
    }

    // The process whose session keys this daemon's endpoint (null for an explicit endpoint,
    // PSBASH_SESSION, nested, or per-user daemons). Passed to a daemon this worker spawns so it
    // exits once the session is gone instead of idling out (GH #7).
    private ProcessIdentity? _sessionAnchor;

    private async Task SpawnAndWaitAsync(CancellationToken ct)
    {
        var args = new List<string> { $"--ipc-endpoint={_scheme}:{_endpoint}" };
        // REFACTOR-7: a PerInvocation host is private to this launcher — pass
        // our PID so the host's ParentDeathWatcher self-terminates if the
        // launcher is force-killed before DisposeAsync can run. The Daemon path
        // intentionally does NOT pass a launcher PID: a shared daemon must
        // outlive any single launcher.
        if (_lifetime == Lifetime.PerInvocation)
            args.Add($"--launcher-pid={Environment.ProcessId}");
        // The daemon outlives this launcher but not its session: it watches the anchor that
        // keyed its endpoint and exits soon after that process is gone. Without this, an
        // anchor that is a per-call shell (an unrecognized agent above it) left one idle
        // daemon per call for the full idle timeout.
        else if (_sessionAnchor is { } anchor)
            args.Add($"{ProcessIdentity.SessionAnchorArg}={anchor.ToArgumentValue()}");
        // A nested daemon (see StartAsync) idles out sooner than a top-level one: it only exists to serve repeated
        // nested calls, and nothing reaps it when its parent host goes away. The window is THIS host's argument, never
        // the launcher's own environment set around the spawn: that is the whole process's, so a host or child another
        // thread started meanwhile inherited it, and the restore raced (HostIdleWindow).
        if (_slot > 0)
            args.Add(HostIdleWindow.NestedHostArgument(Environment.GetEnvironmentVariable(HostIdleWindow.EnvVar)));

        Process? proc = null;
        bool spawnSucceeded = false;
        bool recordPending = false;
        try
        {
            // The host must never hold a handle to any of the launcher's pipes: a
            // Daemon outlives the launcher, so an inherited copy keeps the launcher's
            // PARENT from ever seeing EOF (the Bash tool hanging after every command;
            // `tman test` hanging after the suite). Each platform severs inheritance
            // at spawn — see StartHostProcess.
            proc = StartHostProcess(args);
            // A shared host outlives this launcher, which may be killed before the host binds: record
            // it so the next spawn-lock holder waits for it rather than starting a second one.
            recordPending = _lifetime != Lifetime.PerInvocation && _scheme == "unix";
            if (recordPending) PendingHostSpawn.Record(_endpoint, proc);

            // Test seam: record that this launcher actually spawned a host on this
            // endpoint. Single-flight (EnsureHostReachableAsync) must keep this at
            // exactly one per shared endpoint under a concurrent cold-start race.
            SpawnCounts.AddOrUpdate($"{_scheme}:{_endpoint}", 1, static (_, n) => n + 1);

            // One clock (HostStartupDeadline): past it, a host still burning CPU is starting, not stuck.
            var deadline = new HostStartupDeadline(_startupTimeout);
            while (deadline.Continue(() => HostStartupDeadline.CpuOf(proc)))
            {
                ct.ThrowIfCancellationRequested();

                if (proc.HasExited)
                    throw new HostUnavailableException(
                        $"ps-bash-host exited prematurely with code {proc.ExitCode}.");

                var health = await CheckHealthAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                // A private endpoint is answered only by the host just spawned: Obsolete means the binary itself
                // speaks another protocol/build (an old ps-bash-host beside a new launcher). It never turns Healthy,
                // and a command must never be sent to it, so fail now instead of waiting out the startup window.
                if (health == HostHealthState.Obsolete && _lifetime == Lifetime.PerInvocation)
                    throw new HostUnavailableException(
                        $"ps-bash-host at '{_hostBinaryPath}' is not this launcher's build " +
                        $"(it does not answer '{HostProtocol.HealthPayload}'); reinstall ps-bash and ps-bash-host together.");
                if (health == HostHealthState.Healthy)
                {
                    spawnSucceeded = true;
                    // PerInvocation owns the host process for the lifetime of
                    // the worker — keep the handle so DisposeAsync can kill the
                    // tree. Daemon leaves the host running for the next launcher
                    // and must NOT retain (or later kill) the handle.
                    if (_lifetime == Lifetime.PerInvocation)
                    {
                        _ownedHost = proc;
                        if (OperatingSystem.IsWindows())
                            _ownedTree = PsBash.Core.Runtime.Processes.WindowsProcessTree.TryContain(proc);
                    }
                    else
                        // (B) Cache the fresh daemon's PID for the watchdog now,
                        // off the spawned process handle — no sidecar re-read on
                        // the upcoming command exchange.
                        _cachedHostPid = proc.Id;
                    return;
                }

                try { await Task.Delay(_startupPollInterval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
            }

            throw new HostUnavailableException(
                $"ps-bash-host did not accept connections within {deadline.Describe()}.");
        }
        finally
        {
            // Up (the sidecar now names it) or killed below: either way no longer pending.
            if (recordPending) PendingHostSpawn.Clear(_endpoint);
            if (!spawnSucceeded && proc is not null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch { /* best effort */ }
                proc.Dispose();
            }
            else if (_lifetime != Lifetime.PerInvocation)
            {
                // Daemon: we do not retain the handle; dispose it now. The host
                // process keeps running — disposing a Process handle does not
                // terminate the process.
                proc?.Dispose();
            }
            // PerInvocation + spawnSucceeded: _ownedHost now holds the live
            // handle; DisposeAsync disposes it. Do NOT dispose here.
        }
    }

    /// <summary>
    /// The launcher's own standard input, to be forwarded to the NEXT <see cref="ExecuteAsync"/> command as
    /// that command's stdin (raw bytes, streamed from the command's first read on, end of input propagated). Null (the
    /// default) forwards nothing. The launcher sets it only when its stdin is redirected and the transpiled
    /// command can read it; a command that never reads stdin never consumes any of it.
    /// </summary>
    public Stream? LauncherStdin { get; set; }

    public async Task<int> ExecuteAsync(
        string command,
        CancellationToken ct = default,
        IReadOnlyList<KeyValuePair<string, string>>? environment = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(command);
        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await SendRequestAsync(
                new Mode.Command(command, SessionMode.Framed, environment, StdinFollows: LauncherStdin is not null),
                ct).ConfigureAwait(false);
        }
        finally
        {
            _requestGate.Release();
        }
    }

    public async Task<string> QueryAsync(string expression, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentNullException.ThrowIfNull(expression);

        await _requestGate.WaitAsync(ct).ConfigureAwait(false);
        var lines = new List<string>();
        // Safe now that _requestGate serializes requests: nothing else touches
        // OutputCallback while this swap is in effect.
        var prevCallback = OutputCallback;
        OutputCallback = line => lines.Add(line);
        try
        {
            await SendRequestAsync(new Mode.Command(expression), ct).ConfigureAwait(false);
            return string.Join('\n', lines);
        }
        finally
        {
            OutputCallback = prevCallback;
            _requestGate.Release();
        }
    }

    /// <summary>
    /// True for the exceptions that mean "the IPC connection broke" — the host
    /// was killed, the endpoint went stale, or the peer reset the socket
    /// (<c>SocketException</c> / connection refused) — as opposed to a timeout
    /// (<c>OperationCanceledException</c> → <c>TimeoutException</c>) or a clean
    /// non-zero exit. A <c>NetworkStream</c> read/write surfaces a reset as an
    /// <c>IOException</c> (often wrapping a <c>SocketException</c>); a connect to
    /// a missing/listener-less endpoint surfaces a bare <c>SocketException</c>.
    /// Both are recoverable by retiring the host and reconnecting. An oversized
    /// frame (<see cref="HostProtocol.FrameSizeExceededException"/>) is a
    /// protocol/data error, not a reset, and is excluded here so it can never
    /// re-run a side-effecting command.
    /// </summary>
    internal static bool IsTransportReset(Exception ex)
        => ex is not HostProtocol.FrameSizeExceededException
           && (ex is System.IO.IOException or System.Net.Sockets.SocketException);

    /// <summary>
    /// The host PROCESS the liveness watchdog was observing exited mid-exchange.
    /// Subclasses <see cref="System.IO.IOException"/> so the existing transport-reset
    /// recovery (retire/respawn) still recognizes it, but is a DISTINCT type so
    /// <see cref="SendRequestAsync"/> can refuse to retry it: the watched PID is not
    /// guaranteed to be the process serving this connection, so re-running would risk
    /// double-executing a no-output side-effecting command.
    /// </summary>
    private sealed class HostProcessExitedException : System.IO.IOException
    {
        public HostProcessExitedException(string message) : base(message) { }
    }

    private static int SpillDelayMs()
        => int.TryParse(Environment.GetEnvironmentVariable("PSBASH_EXEC_SPILL_MS"), out var ms) && ms >= 0 ? ms : 250;

    private int _busyBackoffMs = 5;

    // Pause between rounds over a session's busy slots (a launcher waiting for one: no overflow ticket, or inside the grace).
    private int _roundBackoffMs = 10;

    // Held while this launcher's command runs on an overflow host (the per-session bound on extra hosts).
    private ExecOverflowTicket? _overflowTicket;

    /// <summary>Test seam: slot endpoints are served by scripted hosts already listening, so skip discovery/spawn.</summary>
    internal bool AssumeSlotHostsReachableForTest { get; set; }

    /// <summary>Test seam: a scripted host already listening stands in for the private host, so nothing is spawned.</summary>
    internal string? PrivateHostEndpointForTest { get; set; }

    // Set when the endpoint came from the enclosing host (IpcTransportFactory.ResolveEndpoint): this launcher runs inside
    // a command of that host's session, so a BUSY slot is (or may be) one of its ancestors and must never be waited on.
    private bool _insideEnclosingHost;
    internal bool InsideEnclosingHostForTest { set => _insideEnclosingHost = value; }
    internal int SlotForTest => _slot;

    /// <summary>
    /// The current host refused the command because it is running another one (docs/specs/executor-slots.md).
    /// A launcher running INSIDE that command (a descendant of the host) can never wait for it, so it moves to
    /// the next executor slot at once, and to a private host when all slots are busy. An unrelated launcher
    /// backs off, then spills after <see cref="SpillDelayMs"/>; a stateful (pinned-runspace) host keeps its
    /// unrelated callers queued on it instead.
    /// </summary>
    private async Task YieldToAnotherSlotAsync(System.Diagnostics.Stopwatch busyFor, CancellationToken ct)
    {
        // Our ticket's overflow slot: only the ticket holder sends it commands, so BUSY is the previous holder's command
        // still stopping (its launcher gone, the disconnect not yet seen). Wait for it rather than take a second ticket.
        if (_overflowTicket is not null)
        {
            await Task.Delay(_busyBackoffMs, ct).ConfigureAwait(false);
            _busyBackoffMs = Math.Min(_busyBackoffMs * 2, 40);
            return;
        }

        // Inside an enclosing host's command, every busy slot of the session counts as nested: slot hosts are spawned
        // detached, so the ancestor chain of a launcher started by slot k's command stops at slot k and never reaches
        // the host that is waiting on slot k (measured: ~300 ms of contended back-off per nested `bash -c`).
        var meta = _insideEnclosingHost ? null : HostMetadata.TryRead(_scheme, _endpoint);
        int busyPid = meta?.Pid ?? _cachedHostPid;
        bool nested = _insideEnclosingHost || (busyPid > 0 && ProcessAncestry.IsDescendantOf(busyPid));
        bool pinned = meta?.Stateful == true;

        if (!nested && (pinned || busyFor.ElapsedMilliseconds < SpillDelayMs()))
        {
            await Task.Delay(_busyBackoffMs, ct).ConfigureAwait(false);
            _busyBackoffMs = Math.Min(_busyBackoffMs * 2, 40);
            return;
        }

        _busyBackoffMs = 5;
        int next = _slot + 1;
        if (next > IpcTransportFactory.MaxExecSlots)
        {
            // Every slot is busy. Nested: they may be our ancestor chain, so waiting on them is unsafe; an overflow slot
            // of our own ticket is not, and a private host is the last resort.
            if (nested)
            {
                await MoveToOverflowOrPrivateHostAsync(ct).ConfigureAwait(false);
                return;
            }
            // Contended: overflow once the slots stayed busy for the grace (short commands free one well inside it, so
            // a burst starts no host) and a ticket is free (at most ExecOverflowTicket.Max() extra hosts per session:
            // each is ~70-150 MB). Otherwise go round again. REGRESSION: going round was the only option, so with six
            // long builds in flight every further `bash -c` from an agent waited minutes.
            // The ticket's own overflow slot, a warm daemon like any slot. REGRESSION: the overflow went to a private
            // host started and killed for the one command, ~3 CPU-seconds each, 60-310 an hour under ~7 agents.
            if (busyFor.ElapsedMilliseconds >= SpillDelayMs() + ExecOverflowTicket.GraceMs()
                && ExecOverflowTicket.TryAcquire(_scheme, _baseEndpoint, ExecOverflowTicket.Max()) is { } ticket)
            {
                _overflowTicket = ticket;
                next = IpcTransportFactory.OverflowSlot(ticket.Index);
            }
            else
            {
                await Task.Delay(_roundBackoffMs, ct).ConfigureAwait(false);
                _roundBackoffMs = Math.Min(_roundBackoffMs * 2, 250);
                next = 0;
            }
        }

        _slot = next;
        (_scheme, _endpoint) = IpcTransportFactory.ResolveSlotEndpoint(_scheme, _baseEndpoint, next);
        if (!AssumeSlotHostsReachableForTest)
            await EnsureHostReachableAsync(ct).ConfigureAwait(false);
    }

    private async Task<int> SendRequestAsync(Mode mode, CancellationToken ct)
    {
        var idleTimeout = GetCallTimeout();
        bool unbounded = idleTimeout <= TimeSpan.Zero;
        var compactOutput = EnvFlags.IsTruthy("PSBASH_COMPACT_OUTPUT");
        var compactFrames = compactOutput ? new List<OutputFrame>() : null;
        var command = CommandLabel(mode);
        var compactRouteKey = compactOutput
            ? Environment.GetEnvironmentVariable("PSBASH_COMPACT_ROUTE")
            : null;

        // Self-healing retry for a mid-command transport RESET (host killed,
        // endpoint gone stale, connection refused). The reset is recoverable —
        // but ONLY when the host never ACKNOWLEDGED that execution started (R05),
        // so a side-effecting command can never double-execute. The host emits
        // HostProtocol.StartedSentinel immediately before it runs the command and
        // before any output; a reset observed after it — even for a command that
        // produced no stdout (`echo x >> f`, `rm`, `mkdir`) — may mean the
        // command already ran, and is surfaced as an error instead of retried.
        // `framesDelivered` remains a second guard for output-observed (still
        // unsafe) resets. Any reset, retried or not, also retires/respawns the
        // host so the NEXT invocation starts clean rather than re-hanging on the
        // corpse. Timeouts are NOT retried here: they throw TimeoutException from
        // ExchangeOnceAsync (see below).
        const int maxAttempts = 2;
        System.Diagnostics.Stopwatch? busySince = null;
        for (int attempt = 1; ; attempt++)
        {
            // startedReceived is flipped by the response reader on the STARTED
            // acknowledgement (R05); framesDelivered on the FIRST output frame.
            // Both are read in the catch filter to gate the retry: only a reset
            // with neither observed is safe to re-run.
            bool startedReceived = false;
            bool framesDelivered = false;
            try
            {
                int exit = await ExchangeOnceAsync(
                    mode, command, compactRouteKey, idleTimeout, unbounded, compactFrames,
                    () => framesDelivered = true, () => startedReceived = true, ct).ConfigureAwait(false);
                // The host's execution lease was taken: it refused BEFORE running anything or reading any
                // stdin, so the command is re-sent to another executor slot without using a retry.
                if (exit == HostProtocol.ExecBusyExitCode && !startedReceived && !framesDelivered
                    && _lifetime == Lifetime.Daemon)
                {
                    busySince ??= System.Diagnostics.Stopwatch.StartNew();
                    await YieldToAnotherSlotAsync(busySince, ct).ConfigureAwait(false);
                    attempt--;
                    continue;
                }
                return exit;
            }
            catch (Exception ex) when (IsTransportReset(ex))
            {
                // A watchdog-detected host death (HostProcessExitedException) is NOT
                // retried, even pre-output. The watchdog watches a cached/sidecar PID
                // that is not guaranteed to be the process actually serving THIS
                // connection: a concurrent launcher replacing the daemon mid-exchange
                // makes the watched PID die while our real peer keeps running our
                // command. Retrying then re-runs a no-output side-effecting command
                // (`echo x >> f`, `rm -rf dir`) a second time. A GENUINE transport
                // reset — observed directly on our own read as a SocketException/plain
                // IOException — still retries pre-output (the common self-healing path).
                bool watchdogDeath = ex is HostProcessExitedException;
                if (attempt < maxAttempts && !startedReceived && !framesDelivered && !watchdogDeath)
                {
                    // Pre-output, pre-STARTED reset: retire the broken host, bring
                    // up a healthy one (reuse if it still answers, else spawn
                    // fresh), and retry. A genuine inability to get a host
                    // (re-spawn fails) surfaces as HostUnavailableException — let
                    // it out.
                    await RetireAndRespawnAsync(ct).ConfigureAwait(false);
                    continue;
                }
                // Output already streamed (unsafe to retry) or retries exhausted. In
                // compact mode the frames buffered before the reset were about to be
                // silently dropped (they were never streamed and completion was never
                // reached) — flush them as a partial digest so the user sees the output
                // collected so far, then surface the failure. Best-effort: a flush error
                // must not mask the original transport reset.
                if (compactFrames is { Count: > 0 })
                {
                    try { EmitCompactedOutput(command, compactRouteKey, 125, timedOut: false, compactFrames); }
                    catch { /* partial flush is best-effort */ }
                    compactFrames = null;
                }
                // Diagnose BEFORE retiring: retirement may itself end the host process.
                var obs = _lastHostObservation;
                obs?.Refresh();
                bool aliveNow = obs is { Pid: > 0 } && !obs.Exited && IsProcessAlive(obs.Pid);
                // A dying process closes its socket before it is gone, so one look right after the reset said "still
                // running" of a host that was killed. A host that only dropped us is still there after the wait.
                for (int waited = 0; aliveNow && waited < HostExitGraceMs; waited += 25)
                {
                    await Task.Delay(25, CancellationToken.None).ConfigureAwait(false);
                    obs!.Refresh();
                    aliveNow = !obs.Exited && IsProcessAlive(obs.Pid);
                }
                // Output already streamed (unsafe to retry) or retries exhausted:
                // retire so the next invocation self-heals, then surface the
                // failure (Program.cs maps it to a one-line diagnostic + exit 125).
                await RetireIfUnresponsiveAsync().ConfigureAwait(false);
                if (startedReceived)
                {
                    // R05: the host acknowledged execution-start, so the command
                    // may already have run (silently) before the reset. Surface a
                    // clear error (Program.cs maps it to exit 125) rather than
                    // re-running it and doubling its side effect — naming whether
                    // the host process died (and its exit code) or merely dropped us.
                    throw new IOException(DescribeStartedReset(obs, aliveNow), ex);
                }
                throw;
            }
        }
    }

    /// <summary>How long a host whose connection was reset gets to finish exiting before it is reported as still running.</summary>
    private const int HostExitGraceMs = 500;

    // Compact-output intake caps (M6): FilterEngine reduces on EMIT, not intake, so without a
    // ceiling a high-volume command grows compactFrames until the launcher OOMs. Crossing either
    // cap degrades the run to streaming (digest forfeited, memory bounded).
    private const int CompactIntakeMaxFrames = 200_000;
    private const long CompactIntakeMaxBytes = 32L * 1024 * 1024; // 32 MB

    /// <summary>Stream one response frame to the launcher's stdout/stderr (the non-compact path,
    /// and the fallback when compact buffering hits its intake cap).</summary>
    private void StreamFrame(string line, StreamTag tag)
    {
        if (tag == StreamTag.Stderr)
        {
            // Exact bytes: the host sends every line with its LF and an unterminated record
            // (`printf x >&2`) without one. Adding a "missing" LF here gave every record a newline.
            // The launcher only reuses a host of its own build, so both sides move together.
            if (ErrorCallback is { } ecb) ecb(line);
            else Console.Error.Write(line);
            return;
        }
        if (OutputCallback is { } cb) cb(line);
        else Console.Write(line);
    }

    /// <summary>
    /// One connect → write-request → read-response exchange against the current
    /// host. Owns its own per-attempt timeout <see cref="CancellationTokenSource"/>
    /// (so it is safe to call again on retry). Converts a connect / idle timeout
    /// into a clean <see cref="TimeoutException"/> (after a best-effort host
    /// retire); lets a transport RESET (<see cref="IsTransportReset"/>) propagate
    /// so the caller's retry loop can recover. <paramref name="onFirstFrame"/> is
    /// invoked the first time any output frame is delivered.
    /// </summary>
    private async Task<int> ExchangeOnceAsync(
        Mode mode, string command, string? compactRouteKey, TimeSpan idleTimeout, bool unbounded,
        List<OutputFrame>? compactFrames, Action onFirstFrame, Action onStarted, CancellationToken ct)
    {
        long compactBytes = 0;
        // INACTIVITY (idle) timeout, not a total wall-clock cap: the deadline is
        // re-armed every time the host produces an output frame, so a command
        // that keeps streaming output (a long build, `tail -f`, `gh run watch`)
        // runs as long as it stays active. Only genuine silence — no output for
        // the idle window — trips the timeout. An idle value of zero/negative
        // (PSBASH_TIMEOUT=0|none|infinite, or --timeout none) disables it
        // entirely, leaving the caller's CancellationToken as the only stop.
        using var timeoutCts = new CancellationTokenSource();
        // Tripped by the host-liveness watchdog (below) when the host PROCESS
        // dies mid-exchange. On Windows a killed AF_UNIX peer does not reliably
        // surface a socket reset on the client's pending read — without this the
        // launcher would hang to the idle timeout (exit 124), or FOREVER when the
        // idle timeout is unbounded (the default for -c). Watching the PID detects
        // host death directly and converts it into the recoverable reset path,
        // while leaving a genuinely slow-but-alive host untouched (no false retry).
        using var hostDeadCts = new CancellationTokenSource();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            ct, timeoutCts.Token, hostDeadCts.Token);

        void ArmIdle()
        {
            if (unbounded) return;
            try { timeoutCts.CancelAfter(idleTimeout); }
            catch (ObjectDisposedException) { /* call finished; nothing to re-arm */ }
        }

        // Bound the CONNECT attempt even when the post-connect idle is unbounded
        // (the default). A host that never accepts a connection is wedged and must
        // be retired so the next invocation spawns fresh, rather than re-hanging on
        // the corpse — the orphaned-host poison guard below. The post-connect idle
        // (what `--timeout` governs) is a separate concern handled by ArmIdle once
        // we are connected. Use the caller's idle timeout for the connect window
        // when they set one, else the startup window.
        var connectBound = unbounded ? _startupTimeout : idleTimeout;
        try { timeoutCts.CancelAfter(connectBound); }
        catch (ObjectDisposedException) { }

        await using var transport = NewTransport();
        Stream stream;
        try
        {
            stream = await transport.ConnectAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The host is not accepting connections within the connect window. For a
            // shared (Daemon) host this usually means a wedged process still
            // holding the endpoint; retire it so the NEXT invocation spawns a
            // fresh host instead of re-hanging on the same corpse — the
            // orphaned-host failure mode where a stale host poisons every
            // subsequent call until it is manually killed.
            await RetireIfUnresponsiveAsync().ConfigureAwait(false);
            throw new TimeoutException(
                $"ps-bash: no response from host within {connectBound.TotalSeconds:0.##}s. " +
                "Raise the idle timeout with --timeout <seconds> / PSBASH_TIMEOUT, or --timeout none to disable.");
        }

        // Connected: the connect window no longer applies. Disarm it so a long,
        // quiet command isn't killed when the idle timeout is unbounded; ArmIdle()
        // re-arms below for the bounded case.
        if (unbounded)
        {
            try { timeoutCts.CancelAfter(Timeout.InfiniteTimeSpan); }
            catch (ObjectDisposedException) { }
        }

        // Start the host-liveness watchdog now that we are connected. The PID
        // comes from the owned handle (PerInvocation) or the sidecar (Daemon);
        // if neither is available we simply skip the watchdog and fall back to
        // the timeout backstops. Stopped in the finally below.
        // (B) Daemon: prefer the PID cached when the host was confirmed reachable
        // (optimistic reuse or fresh spawn), so the common path never re-reads and
        // re-parses the sidecar per command. See ResolveWatchdogPid for the stale-
        // PID race this guards against — a concurrent launcher replacing the daemon
        // between the pre-connect cache and this now-successful connect.
        int hostPid = ResolveWatchdogPid(
            _lifetime,
            _ownedHost?.Id ?? 0,
            _cachedHostPid,
            () => IsProcessAlive(_cachedHostPid),
            () => HostMetadata.TryRead(_scheme, _endpoint),
            _hostBinaryPath,
            HostOwnership.ProbeProcess);
        using var watchdogStop = new CancellationTokenSource();
        var observation = new HostObservation { Pid = hostPid };
        Interlocked.Exchange(ref _lastHostObservation, observation)?.Dispose();
        Task? watchdog = hostPid > 0
            ? StartHostLivenessWatchdog(hostPid, _hostBinaryPath, hostDeadCts, watchdogStop.Token, observation)
            : null;

        using var stdinPumpStop = new CancellationTokenSource();
        try
        {
            await using (stream)
            {
                await HostProtocol.WriteRequestAsync(stream, mode, linked.Token).ConfigureAwait(false);
                ArmIdle(); // reset: now waiting for the first response frame

                // Forward the launcher's stdin once the host ASKS for it (the command's first read, after it started): what
                // is read here is gone for whoever shares this stdin (`while read f; do ps-bash -c ...; done < list`), and
                // a reset before the start is retried against a fresh host, where it could not be replayed.
                bool sawStarted = false;
                var forwardedStdin = mode is Mode.Command { StdinFollows: true } ? LauncherStdin : null;
                void StartStdinPump()
                {
                    if (Interlocked.Exchange(ref forwardedStdin, null) is not { } input) return;
                    _ = Task.Run(() => PumpLauncherStdinAsync(input, stream, stdinPumpStop.Token));
                }

                // REFACTOR-4: route each response frame by its stream tag. STDOUT
                // frames go to OutputCallback (or Console.Out when no callback is
                // set); STDERR frames always go to Console.Error — they are never
                // folded into OutputCallback so QueryAsync's collected result and
                // the launcher's stdout stay free of diagnostic text.
                var exitCode = await HostProtocol.ReadResponseAsync(
                    stream,
                    (line, tag) =>
                    {
                        onFirstFrame(); // mark output observed (gates the retry decision)
                        ArmIdle(); // each frame is activity — push the idle deadline out
                        if (!unbounded) Interlocked.Increment(ref _idleRearmsOnFrame);
                        if (compactFrames is not null)
                        {
                            // Compact mode trades streaming for a bounded summary: every
                            // frame (BOTH stdout and stderr) is buffered in memory until the
                            // command finishes, then reduced by FilterEngine and written to
                            // its own stream.
                            compactBytes += line.Length;
                            compactFrames.Add(new OutputFrame(tag, line));
                            // Intake cap (M6): FilterEngine reduces on EMIT, not intake, so a
                            // high-volume command would grow this buffer until the launcher OOMs.
                            // When the buffer crosses the cap, flush it and DEGRADE TO STREAMING
                            // for the rest of the command — the per-command digest is forfeited
                            // for this run, but memory stays bounded.
                            if (compactFrames.Count > CompactIntakeMaxFrames
                                || compactBytes > CompactIntakeMaxBytes)
                            {
                                Console.Error.Write(
                                    "ps-bash: --compact-output exceeded its buffer cap; streaming the rest\n");
                                foreach (var f in compactFrames) StreamFrame(f.Text, f.Stream);
                                // Empty the SHARED list (the outer retry scope holds the same
                                // reference) so a later transport-reset partial-flush does not
                                // re-emit these already-streamed frames.
                                compactFrames.Clear();
                                compactFrames = null;
                            }
                            return;
                        }

                        StreamFrame(line, tag);
                    },
                    () => { sawStarted = true; onStarted(); },
                    linked.Token,
                    StartStdinPump).ConfigureAwait(false);
                try { stdinPumpStop.Cancel(); } catch (ObjectDisposedException) { }

                bool refusedBusy = exitCode == HostProtocol.ExecBusyExitCode && !sawStarted && compactFrames?.Count == 0;
                if (compactFrames is not null && !refusedBusy)
                {
                    EmitCompactedOutput(command, compactRouteKey, exitCode, timedOut: false, compactFrames);
                }

                return exitCode;
            }
        }
        catch (OperationCanceledException) when (hostDeadCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The host PROCESS died mid-exchange (watchdog). Surface it as a
            // transport reset so SendRequestAsync's retry loop recovers it (pre-
            // output) or fails cleanly (post-output) — never a silent hang. This
            // is the case a killed Windows AF_UNIX peer does NOT report as a
            // socket reset on the pending read.
            throw new HostProcessExitedException("ps-bash-host process exited mid-command.");
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The host accepted the connection but produced no output for a full
            // idle window, AND the watchdog confirms the host is still alive
            // (else the hostDeadCts branch above would have fired) — so this is a
            // genuinely slow/quiet command, not a dead host. Convert the raw
            // cancellation into a clean, actionable TimeoutException (the
            // launcher's Main maps this to exit 124 instead of a stack trace),
            // and retire the host only if a re-probe confirms it is wedged.
            await RetireIfUnresponsiveAsync().ConfigureAwait(false);
            if (compactFrames is not null)
                EmitCompactedOutput(command, compactRouteKey, 124, timedOut: true, compactFrames);
            throw new TimeoutException(
                $"ps-bash: no output from host for {idleTimeout.TotalSeconds:0.##}s (idle timeout). " +
                "Raise it with --timeout <seconds> / PSBASH_TIMEOUT, or --timeout none to disable.");
        }
        finally
        {
            // Stop the watchdog. Fire-and-forget cancellation: the task observes
            // watchdogStop and exits; we never block command teardown on it.
            try { watchdogStop.Cancel(); } catch { }
            try { stdinPumpStop.Cancel(); } catch { }
        }
    }

    /// <summary>
    /// Copy the launcher's stdin to the host as <c>STDIN:</c> frames (raw bytes, as read: a chunk goes out as
    /// soon as it arrives, so an interactive producer is not held back for a full buffer), then the
    /// end-of-input marker. Best effort: a failed write means the host is gone, which the response reader
    /// reports; a read blocked on the console cannot be cancelled and is simply abandoned at process exit.
    /// </summary>
    private static async Task PumpLauncherStdinAsync(Stream input, Stream transport, CancellationToken ct)
    {
        var buffer = new byte[HostProtocol.MaxStdinChunkBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try { n = await input.ReadAsync(buffer, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
                {
                    break; // unreadable stdin (closed handle, broken pipe) is end of input
                }
                if (n <= 0) break;
                await HostProtocol.WriteStdinFrameAsync(transport, buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            if (!ct.IsCancellationRequested)
                await HostProtocol.WriteStdinEofAsync(transport, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Host gone / command finished: nothing more to forward.
        }
    }

    /// <summary>
    /// Resolve the PID the host-liveness watchdog should watch for THIS exchange.
    /// Fixes the stale-PID watchdog race: <c>_cachedHostPid</c> is resolved BEFORE
    /// <c>ConnectAsync</c>; if a concurrent launcher replaces the daemon (kills the
    /// cached PID, spawns a new host) between that resolution and the connect
    /// completing, the connection lands on the NEW host while the watchdog would
    /// have opened the OLD (now-dead) PID — <c>GetProcessById</c> throws almost
    /// immediately, the watchdog trips <c>hostDeadCts</c>, and the in-flight read on
    /// the perfectly-healthy new host is aborted as a false
    /// <see cref="HostProcessExitedException"/>.
    ///
    /// <para><see cref="Lifetime.PerInvocation"/> never races: the PID is the
    /// process WE spawned and own, so it always corresponds to the connection.</para>
    ///
    /// <para><see cref="Lifetime.Daemon"/>: the common case reuses
    /// <paramref name="cachedHostPid"/> (avoids a per-command sidecar re-read,
    /// (B) above) as long as it is STILL ALIVE at this point — <paramref name="cachedPidIsAlive"/>
    /// is a cheap in-memory <c>Process.GetProcessById</c> probe, no file I/O. A
    /// cached PID that has already exited is exactly the race signal: something
    /// replaced the daemon since it was cached, so the cache can no longer be
    /// trusted. In that case <paramref name="readFreshMetadata"/> re-reads the
    /// sidecar — taken AFTER the successful connect, so it reflects whichever host
    /// is actually serving this connection — and the resolved PID is gated on
    /// <see cref="HostOwnership.ExecutableMatches"/> against
    /// <paramref name="hostBinaryPath"/> so a recycled/foreign PID (or a
    /// mid-write/garbled sidecar) is never handed to the watchdog. Returns 0 (skip
    /// the watchdog, fall back to the idle-timeout backstop) whenever no PID can be
    /// trusted — a live command is never sacrificed to an unresolved watchdog PID.</para>
    /// </summary>
    internal static int ResolveWatchdogPid(
        Lifetime lifetime,
        int ownedHostId,
        int cachedHostPid,
        Func<bool> cachedPidIsAlive,
        Func<HostMetadata?> readFreshMetadata,
        string? hostBinaryPath,
        Func<int, (bool Alive, string? ExecutablePath)> probeProcess)
    {
        if (lifetime == Lifetime.PerInvocation)
            return ownedHostId;

        if (cachedHostPid > 0 && cachedPidIsAlive())
            return cachedHostPid;

        // Cached PID is gone (or was never cached) — re-resolve from a fresh
        // sidecar read taken post-connect, then gate on the executable actually
        // matching the host binary before trusting it.
        var fresh = readFreshMetadata();
        if (fresh is null || fresh.Pid <= 0) return 0;

        var (alive, exe) = probeProcess(fresh.Pid);
        if (!alive) return 0;
        if (!string.IsNullOrEmpty(hostBinaryPath) && !HostOwnership.ExecutableMatches(exe, hostBinaryPath))
            return 0; // PID recycled to (or sidecar mid-write named) an unrelated process

        return fresh.Pid;
    }

    /// <summary>
    /// The PID-reuse gate applied right where the watchdog opens its process
    /// handle (see <see cref="StartHostLivenessWatchdog"/>): a resolved PID —
    /// however it was resolved — can still be recycled by the OS in the window
    /// between resolution and this handle-open. When <paramref name="hostBinaryPath"/>
    /// is unset there is nothing to gate against (treat as a match). Otherwise
    /// delegate to <see cref="HostOwnership.ExecutableMatches"/>, which already
    /// treats an unreadable running-executable path (permission denied / 32-64
    /// bridge) as a match so a platform quirk never disables the watchdog.
    /// Extracted as a pure seam so the branch is unit-testable without a real
    /// process handle.
    /// </summary>
    internal static bool ShouldWatchProcess(string? runningExecutablePath, string? hostBinaryPath)
    {
        if (string.IsNullOrEmpty(hostBinaryPath)) return true;
        return HostOwnership.ExecutableMatches(runningExecutablePath, hostBinaryPath);
    }

    /// <summary>
    /// Trips <paramref name="hostDeadCts"/> when the host process
    /// <paramref name="pid"/> exits, so a dead host aborts the pending read
    /// instead of hanging it (the Windows AF_UNIX killed-peer gap). EVENT-DRIVEN
    /// (D): opens the process handle once and awaits <see cref="Process.WaitForExitAsync"/>
    /// rather than polling <c>GetProcessById</c> every 150 ms. That removes the
    /// poll loop's per-iteration handle-open + <c>Task.Delay</c> allocation churn
    /// (GC + syscall pressure when many launchers run concurrently) AND detects
    /// host death immediately instead of up to 150 ms late. Bounded by
    /// <paramref name="stop"/>, which the exchange cancels on completion.
    /// Best-effort: any failure leaves the timeout backstops intact.
    ///
    /// <para>PID-reuse gate: <see cref="ResolveWatchdogPid"/> already gates its
    /// OWN fresh-sidecar-read path against <see cref="HostOwnership.ExecutableMatches"/>,
    /// but the cached-PID fast path (and the plain <see cref="Lifetime.PerInvocation"/>
    /// PID) reach here unverified, and — regardless of path — a resolved PID can
    /// still be recycled by the OS in the window between <see cref="ResolveWatchdogPid"/>
    /// returning and THIS handle-open. Re-verify the executable right here, at the
    /// point the handle is actually opened, before trusting
    /// <see cref="Process.WaitForExitAsync"/> on it — watching a foreign process
    /// would silently disable dead-host detection for the whole exchange instead
    /// of erroring loudly.</para>
    /// </summary>
    private static Task StartHostLivenessWatchdog(
        int pid, string? hostBinaryPath, CancellationTokenSource hostDeadCts, CancellationToken stop,
        HostObservation? observation = null)
        => Task.Run(async () =>
        {
            Process? proc = null;
            bool attached = false;
            try
            {
                proc = Process.GetProcessById(pid);
                if (proc.HasExited) { observation?.RecordExit(proc); try { hostDeadCts.Cancel(); } catch { } return; }

                string? exe = null;
                try { exe = proc.MainModule?.FileName; }
                catch { /* permission denied / 32-64 bridge; leave exe null (treated as match) */ }
                if (!ShouldWatchProcess(exe, hostBinaryPath))
                {
                    // Foreign process at this PID — skip the watchdog for
                    // this exchange rather than watch the wrong process; the
                    // idle-timeout backstop still applies.
                    return;
                }

                // Our host: the observation owns the handle from here (disposed with it), so the
                // diagnosis can read the exit code even if the reset outruns this watchdog.
                if (observation is not null) { observation.Attach(proc); attached = true; }
                await proc.WaitForExitAsync(stop).ConfigureAwait(false);
                // Returned without cancellation ⇒ the host PROCESS exited. The handle is still
                // open, so its exit code is readable (Windows; a non-child on Unix has none).
                observation?.RecordExit(proc);
                try { hostDeadCts.Cancel(); } catch { }
            }
            catch (OperationCanceledException) { /* exchange finished — normal stop */ }
            // No such process / already exited / no handle ⇒ host is gone.
            catch (ArgumentException) { observation?.RecordExit(null); try { hostDeadCts.Cancel(); } catch { } }
            catch (InvalidOperationException) { observation?.RecordExit(null); try { hostDeadCts.Cancel(); } catch { } }
            catch { /* never let the watchdog throw into the void */ }
            finally { if (!attached) proc?.Dispose(); }
        }, CancellationToken.None);

    /// <summary>
    /// What the launcher saw of the host serving one exchange: its PID and, if the liveness
    /// watchdog saw it die, its exit code. Lets a mid-command reset say WHICH failure happened —
    /// the host process exited (crashed / was killed, with its code) vs. a live host dropped the
    /// connection — instead of one undifferentiated "connection reset".
    /// </summary>
    internal sealed class HostObservation : IDisposable
    {
        private Process? _handle;

        public int Pid { get; init; }
        public bool Exited { get; private set; }
        public int? ExitCode { get; private set; }

        /// <summary>Keep the watchdog's process handle: an exit code is readable only through a
        /// handle opened while the process was alive, and the transport reset can reach the launcher
        /// before the watchdog notices the exit.</summary>
        public void Attach(Process proc) => Interlocked.Exchange(ref _handle, proc)?.Dispose();

        public void RecordExit(Process? proc)
        {
            Exited = true;
            try { if (proc is not null) ExitCode = proc.ExitCode; }
            catch { /* not our child (Unix) / no access: exit code unknown */ }
        }

        /// <summary>Re-check the held handle (the diagnosis may run before the watchdog wakes).</summary>
        public void Refresh()
        {
            var h = Volatile.Read(ref _handle);
            if (Exited && ExitCode is not null || h is null) return;
            try { if (h.HasExited) RecordExit(h); } catch { }
        }

        public void Dispose() => Interlocked.Exchange(ref _handle, null)?.Dispose();
    }

    /// <summary>
    /// The one-line diagnostic for a reset after the host acknowledged execution start. Pure so
    /// each branch is unit-testable. <paramref name="aliveNow"/> is a fresh probe for the case the
    /// watchdog did not see an exit (the exchange may end before the watchdog wakes).
    /// </summary>
    internal static string DescribeStartedReset(HostObservation? obs, bool aliveNow)
    {
        string what = obs is not { Pid: > 0 } ? "host connection reset (host pid unknown)"
            : obs.Exited || !aliveNow
                ? obs.ExitCode is { } code
                    ? $"host process (pid {obs.Pid}) exited with code {code}"
                    : $"host process (pid {obs.Pid}) exited"
            : $"host (pid {obs.Pid}) is still running but dropped the connection";
        return what + " after the command started executing; not retrying because the command " +
               "may already have run (host log: ~/.psbash/host.log).";
    }

    /// <summary>The host observed by the most recent exchange (see <see cref="HostObservation"/>).</summary>
    private HostObservation? _lastHostObservation;

    /// <summary>
    /// True while process <paramref name="pid"/> is running. A gone PID (or a
    /// recycled one we can no longer open) reads as not-alive; when we cannot
    /// tell, we err toward alive so the watchdog never forces a false retry on a
    /// healthy host.
    /// </summary>
    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }        // no such process
        catch (InvalidOperationException) { return false; } // exited / no handle
        catch { return true; }                               // unsure ⇒ don't force a retry
    }

    /// <summary>
    /// Recovery for a per-call timeout. A short health re-probe distinguishes a
    /// genuinely wedged host (retire it so the next invocation self-heals) from
    /// one that is merely slow or busy serving another connection (leave it
    /// untouched). PerInvocation hosts are private and torn down by
    /// <see cref="DisposeAsync"/>, so only the shared Daemon host needs endpoint
    /// retirement here. Best-effort throughout: any failure is swallowed so it
    /// never masks the <see cref="TimeoutException"/> the caller is about to throw.
    /// </summary>
    private async Task RetireIfUnresponsiveAsync()
    {
        try
        {
            // A fresh, short probe on a NEW connection. A host that is single-
            // flighted and wedged on our timed-out call cannot answer this either
            // (→ Unhealthy → retire); a concurrent host that is merely busy still
            // answers (→ Healthy/Starting → leave alone), and so does a host of another
            // build that has taken the endpoint since (→ Obsolete → leave alone).
            var state = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), CancellationToken.None)
                .ConfigureAwait(false);
            if (state != HostHealthState.Unhealthy)
                return;

            // PerInvocation's owned host is killed by DisposeAsync; nothing to
            // retire at the endpoint level.
            if (_lifetime == Lifetime.PerInvocation)
                return;

            // Shared Daemon host looks wedged. Retire it ONLY under the spawn lock
            // (#9): the endpoint-scoped lock serializes this against every other
            // launcher's spawn/replace and retirement, so one launcher's per-call
            // timeout can no longer kill a daemon that other launchers are mid-
            // command on. If another launcher already holds the lock it owns host
            // lifecycle right now — leave it be rather than racing its decision.
            using var spawnLock = HostSpawnLock.TryAcquire(_scheme, _endpoint, out _);
            if (spawnLock is null)
                return; // contended (another launcher owns lifecycle) or no lock file — either way, don't kill unguarded

            // Re-probe under the lock before killing. The host may have recovered,
            // or a lock-holder we queued behind may have already replaced it — in
            // either case a fresh probe now answers and we must not kill it.
            var confirm = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), CancellationToken.None)
                .ConfigureAwait(false);
            if (confirm != HostHealthState.Unhealthy)
                return;

            // Still wedged. Kill the recorded owner if (and only if) we can prove
            // ownership, then unlink the endpoint + sidecar so the next launcher
            // spawns a fresh host. Reuses the same ownership-gated cleanup
            // primitives EnsureHostReachableAsync relies on.
            var metadata = HostMetadata.TryRead(_scheme, _endpoint);
            if (metadata is not null)
            {
                var decision = HostOwnership.Classify(metadata, Environment.UserName, out _);
                if (decision == HostOwnership.CleanupDecision.SafeProcessShutdown)
                    TryKillRecordedHost(metadata);
            }
            IpcTransportFactory.RetireEndpoint(_scheme, _endpoint);
            HostMetadata.Remove(_scheme, _endpoint);
        }
        catch
        {
            // Best-effort recovery — never mask the TimeoutException.
        }
    }

    /// <summary>
    /// Recovery for a pre-output transport RESET: bring up a host we can retry
    /// against. For a shared <see cref="Lifetime.Daemon"/>, reuse a host that
    /// still answers the health handshake, else retire the corpse and spawn a
    /// fresh one (single-flighted) — exactly the <see cref="EnsureHostReachableAsync"/>
    /// path. For a private <see cref="Lifetime.PerInvocation"/> host, the reset
    /// means OUR host died mid-command: kill the stale handle, clean the
    /// process-local endpoint, and spawn a fresh private host on it. Throws
    /// <see cref="HostUnavailableException"/> if no host can be brought up.
    /// </summary>
    private async Task RetireAndRespawnAsync(CancellationToken ct)
    {
        if (_lifetime == Lifetime.PerInvocation)
        {
            var old = _ownedHost;
            _ownedHost = null;
            try { _ownedTree?.Kill(); _ownedTree?.Dispose(); } catch { /* best effort */ }
            _ownedTree = null;
            if (old is not null)
            {
                try { if (!old.HasExited) old.Kill(entireProcessTree: true); }
                catch { /* already gone / race — best effort */ }
                try { old.Dispose(); } catch { }
            }
            _cachedHostPid = 0; // old host gone; SpawnAndWaitAsync re-caches
            IpcTransportFactory.RetireEndpoint(_scheme, _endpoint);
            await SpawnAndWaitAsync(ct).ConfigureAwait(false);
        }
        else
        {
            _cachedHostPid = 0; // current host is being retired; re-resolve on reconnect
            await EnsureHostReachableAsync(ct).ConfigureAwait(false);
        }
    }

    private long _idleRearmsOnFrame;

    /// <summary>How many response frames re-armed the idle deadline (tests: the mechanism behind "output keeps a call alive").</summary>
    internal long IdleRearmsOnFrame => Interlocked.Read(ref _idleRearmsOnFrame);

    private IIpcTransport NewTransport() => _scheme == "unix"
        ? new UnixSocketTransport(_endpoint)
        : throw new InvalidOperationException($"Unknown transport scheme '{_scheme}'.");

    private static TimeSpan GetStartupTimeout()
        => ParseStartupTimeout(
            Environment.GetEnvironmentVariable("PSBASH_STARTUP_TIMEOUT"),
            Environment.GetEnvironmentVariable("PSBASH_TIMEOUT"));

    /// <summary>Default host-startup deadline when no env var overrides it.</summary>
    internal static readonly TimeSpan DefaultStartupTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Pure parser for the host-startup deadline (spawn → accepting connections).
    /// <c>PSBASH_STARTUP_TIMEOUT</c> (positive integer seconds) wins; otherwise a
    /// positive <c>PSBASH_TIMEOUT</c> is honored for backward compatibility; otherwise
    /// <see cref="DefaultStartupTimeout"/>. The default is generous because runspace
    /// init + module import can exceed 20s on a slow machine (OneDrive-synced
    /// <c>PSModulePath</c>, heavy profile modules — GitHub issue #6). A host that DIES
    /// during startup still fails fast: the wait loop checks <c>HasExited</c>.
    /// </summary>
    internal static TimeSpan ParseStartupTimeout(string? startupEnv, string? timeoutEnv)
    {
        if (int.TryParse(startupEnv, out var s) && s > 0)
            return TimeSpan.FromSeconds(s);
        if (int.TryParse(timeoutEnv, out var t) && t > 0)
            return TimeSpan.FromSeconds(t);
        return DefaultStartupTimeout;
    }

    /// <summary>
    /// The per-call <b>inactivity</b> timeout (see <see cref="SendRequestAsync"/>),
    /// read from <c>PSBASH_TIMEOUT</c> (which the <c>--timeout</c> CLI flag sets, so
    /// the two share one parser). See <see cref="ParseCallTimeout"/> for the rules;
    /// the default (unset) is unbounded.
    /// </summary>
    private static TimeSpan GetCallTimeout()
        => ParseCallTimeout(Environment.GetEnvironmentVariable("PSBASH_TIMEOUT"));

    /// <summary>
    /// Pure parser for the per-call inactivity timeout (see
    /// <see cref="GetCallTimeout"/> / <see cref="SendRequestAsync"/>). A bare
    /// positive integer is seconds; <c>0</c>, <c>none</c>, <c>off</c>,
    /// <c>infinite</c>, <c>never</c> (and any non-positive integer) mean
    /// <b>unbounded</b> (<see cref="TimeSpan.Zero"/>). Unset/blank/unparseable
    /// also mean unbounded — the default matches core bash, which applies no
    /// idle timeout to <c>-c</c>/non-interactive runs (the only modes that reach
    /// <see cref="IpcWorker"/>; the interactive REPL is PTY-bound and bypasses it).
    /// Bound a run with <c>--timeout N</c> / <c>PSBASH_TIMEOUT=N</c>.
    /// </summary>
    internal static TimeSpan ParseCallTimeout(string? raw)
    {
        var envValue = raw?.Trim();
        if (string.IsNullOrEmpty(envValue))
            return TimeSpan.Zero; // default: unbounded, matching core bash
        switch (envValue.ToLowerInvariant())
        {
            case "0":
            case "none":
            case "off":
            case "infinite":
            case "never":
                return TimeSpan.Zero; // unbounded
        }
        if (int.TryParse(envValue, out var seconds))
            return seconds > 0 ? TimeSpan.FromSeconds(seconds) : TimeSpan.Zero;
        return TimeSpan.Zero; // unparseable falls back to the (unbounded) default
    }

    private static string CommandLabel(Mode mode)
    {
        var original = Environment.GetEnvironmentVariable("PSBASH_COMPACT_COMMAND");
        if (!string.IsNullOrWhiteSpace(original)) return original;

        return mode switch
        {
            Mode.Command c => c.Body,
            Mode.Stdin s => s.Body,
            Mode.Script s => $"{s.Path} {string.Join(' ', s.Argv)}",
            _ => mode.GetType().Name,
        };
    }

    private void EmitCompactedOutput(string command, string? routeKey, int exitCode, bool timedOut, IReadOnlyList<OutputFrame> frames)
    {
        var compacted = FilterEngine.Apply(command, exitCode, timedOut, frames, FilterLibrary.ResolveActive(), routeKey: routeKey);
        foreach (var frame in compacted.Frames) StreamFrame(frame.Text, frame.Stream);
        if (compacted.FailureCut && TryWriteFailureTee(command, frames) is { } teePath)
            StreamFrame(FilterEngine.FullCopyNote(compacted.Frames, teePath), StreamTag.Stdout);
    }

    internal static string? TryWriteFailureTee(string command, IReadOnlyList<OutputFrame> frames)
    {
        try
        {
            var dir = Path.Combine(PsBashRuntimeDirectory.EnsureDirectory(), "tee");
            Directory.CreateDirectory(dir);
            var leaf = FilterEngine.SplitCommand(command).Command;
            var safe = string.Concat((string.IsNullOrWhiteSpace(leaf) ? "command" : leaf)
                .Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
            var path = Path.Combine(dir, $"{DateTime.UtcNow:yyyyMMdd_HHmmss_fffffff}_{safe}.log");
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, RawBytes.Encoding);
            foreach (var frame in frames) writer.Write(frame.Text);
            return path;
        }
        catch
        {
            return null;
        }
    }

    public static string GetHostBinaryName()
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "ps-bash-host.exe"
            : "ps-bash-host";

    // Spawn the host so it can never hold a handle to the launcher's own stdio.
    //
    // Windows: WindowsHostSpawn restricts inheritance to the NUL device via
    // PROC_THREAD_ATTRIBUTE_HANDLE_LIST. Process.Start cannot do this — it always
    // passes bInheritHandles=TRUE, leaking every inheritable handle the launcher
    // holds (including stray copies of a .NET parent's stdout).
    //
    // POSIX: stdin is a fresh pipe closed at once (EOF — the host must never block
    // on the launcher's stdin), stdout/stderr are launcher-owned pipes drained to
    // null, and PSBASH_HOST_DETACH makes the host dup2 /dev/null over its stdio and
    // close any other inherited pipe fds at startup (InheritedFdDetach).
    //
    // UseShellExecute=false: ShellExecuteEx needs Shell COM / STA and fails with
    // Win32 error 126 under vstest's MTA threads.
    private Process StartHostProcess(IReadOnlyList<string> args)
    {
        if (OperatingSystem.IsWindows())
            return WindowsHostSpawn.Start(_hostBinaryPath, args);

        var psi = new ProcessStartInfo
        {
            FileName = _hostBinaryPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        psi.Environment["PSBASH_HOST_DETACH"] = "1";

        var proc = Process.Start(psi)
            ?? throw new HostUnavailableException(
                $"Process.Start returned null for '{_hostBinaryPath}'.");
        try { proc.StandardInput.Close(); }
        catch { /* harmless — already closed if host exited fast */ }
        DrainToNull(proc.StandardOutput);
        DrainToNull(proc.StandardError);
        return proc;
    }

    // Read a child stream to completion and discard it, on a background task that
    // never blocks process exit, so the host neither blocks on a full pipe nor
    // shares the launcher's real parent stdout/stderr.
    private static void DrainToNull(StreamReader reader)
    {
        _ = Task.Run(async () =>
        {
            try { await reader.BaseStream.CopyToAsync(Stream.Null).ConfigureAwait(false); }
            catch { /* pipe closed on launcher exit / host death — expected */ }
        });
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        Interlocked.Exchange(ref _lastHostObservation, null)?.Dispose();
        using var overflowTicket = Interlocked.Exchange(ref _overflowTicket, null); // released after the host below is gone

        // REFACTOR-7: PerInvocation owns its private host — kill the tree so the
        // host never outlives this launcher, then unlink the process-local
        // socket artifact. Daemon retains nothing here: the shared host stays up
        // for the next launcher and its endpoint is the canonical per-session one.
        if (_lifetime == Lifetime.PerInvocation && _ownedHost is { } host)
        {
            try { _ownedTree?.Kill(); _ownedTree?.Dispose(); } catch { /* best effort */ }
            _ownedTree = null;
            try { if (!host.HasExited) host.Kill(entireProcessTree: true); }
            catch { /* already exited / race — best effort */ }
            try { host.Dispose(); }
            catch { /* best effort */ }
            _ownedHost = null;

            // The host's metadata sidecar and (on POSIX) the socket file are
            // process-local artifacts of a host we just killed — remove them so
            // the per-user runtime dir does not accumulate dead per-invocation
            // sockets (see PsBashRuntimeDirectory).
            try { IpcTransportFactory.RetireEndpoint(_scheme, _endpoint); } catch { }
            try { HostMetadata.Remove(_scheme, _endpoint); } catch { }
        }

        try { _requestGate.Dispose(); } catch { /* best effort */ }
        return ValueTask.CompletedTask;
    }

    private enum HostHealthState
    {
        Unhealthy,
        Starting,
        Healthy,
        /// <summary>Host answered but with an incompatible protocol/build payload.</summary>
        Obsolete,
    }
}
