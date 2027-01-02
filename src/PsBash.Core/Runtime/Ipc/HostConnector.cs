using System.Diagnostics;
using System.Net.Sockets;
using PsBash.Core.Runtime.Processes;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// Finding, starting and replacing the host at ONE endpoint (docs/specs/host-lifecycle-contract.md): reuse a host of our
/// build that answers, leave another build's busy host alone, retire an idle one, and start a host where none is left.
/// Which endpoint that is, is <see cref="ExecutorSlots"/>'s choice. The states and the rules between them as a model:
/// models/races/host-reuse.kdl; the claim on an older host: models/races/host-retire-obsolete.kdl.
/// </summary>
internal sealed class HostConnector
{
    private readonly string _hostBinaryPath;
    private readonly TimeSpan _startupPollInterval;
    // The process whose session keys this daemon's endpoint (null for an explicit endpoint,
    // PSBASH_SESSION, nested, or per-user daemons). Passed to a daemon this launcher spawns so it
    // exits once the session is gone instead of idling out (GH #7).
    private readonly ProcessIdentity? _sessionAnchor;
    // PerInvocation only: the private host process this worker owns and kills on
    // dispose. Null for Daemon lifetime (the shared host outlives this worker).
    private Process? _ownedHost;
    // PerInvocation on Windows: the Job Object around _ownedHost, so a hard-killed owner takes the host AND
    // everything the host started (a background job's children) with it.
    private WindowsProcessTree? _ownedTree;
    // Daemon only: the host PID resolved when the daemon was confirmed reachable
    // (optimistic local reuse, or a fresh spawn). Lets HostExchange arm its
    // liveness watchdog WITHOUT re-reading + re-parsing the sidecar per command
    // (B). 0 = not yet resolved; reset to 0 on retire/respawn and on a move to another
    // slot, so it re-resolves.
    private int _cachedHostPid;

    /// <summary>
    /// Test seam: count of actual host <see cref="Process.Start(ProcessStartInfo)"/> calls, keyed by
    /// <c>scheme:endpoint</c>. The concurrent-cold-start test asserts single-flight
    /// spawned exactly one host for its (unique) endpoint. Keyed by endpoint so it
    /// is immune to spawns on any other endpoint running concurrently — never read
    /// in production.
    /// </summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> SpawnCounts = new();

    public HostConnector(
        string scheme, string endpoint, string hostBinaryPath, TimeSpan startupTimeout, TimeSpan startupPollInterval,
        Lifetime lifetime, ProcessIdentity? sessionAnchor)
    {
        Scheme = scheme;
        Endpoint = endpoint;
        _hostBinaryPath = hostBinaryPath;
        StartupTimeout = startupTimeout;
        _startupPollInterval = startupPollInterval;
        Lifetime = lifetime;
        _sessionAnchor = sessionAnchor;
    }

    public string Scheme { get; private set; }

    public string Endpoint { get; private set; }

    /// <summary>How long a live host may give a claim no answer before its CPU time decides (TryClaimUnlessStuckAsync); tests shorten it.</summary>
    internal TimeSpan SilenceWindow { get; init; } = HostRetire.AnswerTimeout;

    /// <summary>The executor slot <see cref="Endpoint"/> belongs to; 0 is the endpoint the launcher resolved.</summary>
    public int Slot { get; private set; }

    /// <summary>Turns from Daemon to PerInvocation when every slot is taken (<see cref="MoveToPrivateHostAsync"/>).</summary>
    public Lifetime Lifetime { get; private set; }

    public string HostBinaryPath => _hostBinaryPath;

    public TimeSpan StartupTimeout { get; }

    /// <summary>OS pid of the private host we own; 0 otherwise.</summary>
    public int OwnedHostPid => _ownedHost?.Id ?? 0;

    /// <summary>The shared host's pid as last resolved; 0 when not known.</summary>
    public int CachedHostPid => _cachedHostPid;

    /// <summary>Test seam: a scripted host already listening stands in for the private host, so nothing is spawned.</summary>
    internal string? PrivateHostEndpointForTest { get; set; }

    public IIpcTransport NewTransport() => Scheme == "unix"
        ? new UnixSocketTransport(Endpoint)
        : throw new InvalidOperationException($"Unknown transport scheme '{Scheme}'.");

    /// <summary>From here on this is about executor slot <paramref name="slot"/>, whether or not a host is there.</summary>
    public void MoveToSlot(int slot, (string Scheme, string Endpoint) at)
    {
        Slot = slot;
        (Scheme, Endpoint) = at;
        // REGRESSION: the pid of the slot we leave stayed, and the watchdog watched that host while another ran our command.
        ForgetHostPid();
    }

    /// <summary>Every slot is busy (or held by our own ancestor chain): run on a private per-invocation host instead.</summary>
    public async Task MoveToPrivateHostAsync(CancellationToken ct)
    {
        Lifetime = Lifetime.PerInvocation;
        if (PrivateHostEndpointForTest is { } scripted)
        {
            (Scheme, Endpoint) = ("unix", scripted);
            return;
        }
        (Scheme, Endpoint) = IpcTransportFactory.ResolvePerInvocationEndpoint();
        await SpawnPrivateHostAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// REFACTOR-7 PerInvocation path. The endpoint is process-local and was
    /// just minted by <see cref="IpcTransportFactory.ResolvePerInvocationEndpoint"/>,
    /// so no listener can already be answering it — there is nothing to discover,
    /// no ownership to classify, and no obsolete host to retire. Verify the
    /// binary, spawn it bound to the private endpoint, and wait for it to accept.
    /// The worker keeps the <see cref="Process"/> handle and kills the tree on
    /// <see cref="EndPrivateHost"/> so the host never outlives this launcher.
    /// </summary>
    public async Task SpawnPrivateHostAsync(CancellationToken ct)
    {
        if (!File.Exists(_hostBinaryPath))
            throw new HostUnavailableException(
                $"ps-bash-host binary not found at '{_hostBinaryPath}'. Cannot start host.");

        await SpawnAndWaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reaches or starts a host of our build at the current endpoint; false when another build's host keeps it (SpawnOrReplaceHostAsync).</summary>
    public async Task<bool> TryReachHostAsync(CancellationToken ct)
    {
        // 0) OPTIMISTIC LOCAL REUSE (A). If the sidecar names a LIVE process
        // running OUR build, skip the health round-trip entirely — the command's
        // own connect, backed by the full reset→retire→respawn recovery in
        // IpcWorker.SendRequestAsync, IS the liveness test. Two wins under overload:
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
        var localMeta = HostMetadata.TryRead(Scheme, Endpoint);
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
        // "Starting" names no build, and a rebuild of our version answers our payload: its sidecar tells them apart.
        if (initial == HostHealthState.Starting && await WaitForHealthyAsync(ct).ConfigureAwait(false)
            && CurrentHostMatchesLauncher())
            return true;

        // 2) No reusable host answered. Single-flight the spawn: when N launchers
        // race from cold, exactly ONE runs the classify→graceful→retire→spawn path
        // while the rest wait for its host. Without this, every launcher spawns a
        // host and — because UnixSocketTransport unlinks-before-bind and the
        // Windows pipe allows 16 instances — N-1 become orphan runspaces (the
        // concurrent-cold-start thundering herd). The lock is endpoint-scoped, so
        // an isolated test endpoint never serializes against the real daemon.
        var deadline = new HostStartupDeadline(StartupTimeout);
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            using (var spawnLock = HostSpawnLock.TryAcquire(Scheme, Endpoint, out bool lockUnavailable))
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

            // The lock holder's host is the one starting: wait on while it is (PendingHostSpawn names it until it
            // listens, its sidecar from then on).
            if (!deadline.Continue(() => HostStartupDeadline.CpuOf(PendingHostSpawn.TryRead(Endpoint))
                ?? HostStartupDeadline.CpuOfPid(HostMetadata.TryRead(Scheme, Endpoint)?.Pid ?? 0)))
                throw new HostUnavailableException(
                    $"ps-bash-host did not become reachable within {deadline.Describe()} " +
                    "(a concurrent launcher held the spawn lock but no healthy host appeared).");

            try { await Task.Delay(_startupPollInterval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
        }
    }

    /// <summary>
    /// Local-only (no socket) decision for the optimistic-reuse fast path (A): may
    /// the launcher send its command straight to the daemon the sidecar describes,
    /// skipping the health round-trip? True only when the sidecar exists, names OUR
    /// build (so an obsolete daemon is NOT silently reused), and its PID is alive
    /// (so a stale sidecar is NOT trusted). Every false answer falls through to the
    /// full probe/spawn/replace path, which keeps all the ownership-safety gates.
    /// </summary>
    private bool ShouldReuseLocally(HostMetadata? meta, string hostBinaryPath)
        => ShouldReuseLocally(meta, hostBinaryPath, HostProtocol.BuildIdentityFor(hostBinaryPath), HostLivenessWatchdog.IsProcessAlive);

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

    /// <summary>
    /// True when a host currently answering the canonical endpoint is the same
    /// build/binary this launcher would spawn (or there is no sidecar to compare,
    /// which <see cref="HostOwnership.MetadataMatchesLauncher"/> treats as a
    /// match). Used both for initial reuse and for the wait-for-winner path.
    /// </summary>
    private bool CurrentHostMatchesLauncher()
        => HostOwnership.MetadataMatchesLauncher(
               HostMetadata.TryRead(Scheme, Endpoint),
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
    /// False when an obsolete host runs someone's command, or may by now because it did not confirm its shutdown: it is
    /// left alone, and the caller goes elsewhere.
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
        var metadata = HostMetadata.TryRead(Scheme, Endpoint);
        var decision = HostOwnership.Classify(metadata, Environment.UserName, out var unsafeReason);
        if (decision == HostOwnership.CleanupDecision.UnsafeToTouch)
            throw new HostUnavailableException(
                $"Cannot replace ps-bash-host at {Scheme}:{Endpoint} — {unsafeReason}.");
        // Only at an explicit endpoint: a host that did not say which rights it has (UnixSocketTransport) but lives on.
        if (OperatingSystem.IsWindows() && decision == HostOwnership.CleanupDecision.SafeProcessShutdown
            && !ProcessRights.MayReplace(ProcessRights.Administrator, ProcessRights.OfProcess(metadata!.Pid)))
        {
            if (StaleArtifactReaper.IsHostAlive(metadata.Pid))
                throw new HostUnavailableException(
                    $"Cannot replace ps-bash-host at {Scheme}:{Endpoint} — it is not known to run with the same rights as this ps-bash.");
            // The host ended, perhaps before a restart of the computer, and its pid may be another program's now: only
            // the socket and the sidecar are left to clean up.
            decision = HostOwnership.CleanupDecision.SafeArtifactCleanup;
        }

        // Also a live host of ours by its sidecar that gave no health answer in time: a long command can keep the machine
        // too busy for that, so it is asked until it answers or counts as stuck. (Such a host of our own build is not
        // looked at here: ShouldReuseLocally.)
        bool silent = state == HostHealthState.Unhealthy;
        if (state == HostHealthState.Obsolete || decision == HostOwnership.CleanupDecision.SafeProcessShutdown)
        {
            // Retire it only while it runs no one's command (HostRetire). The claim is one plain line, which hosts of
            // every protocol with executor slots read alike. A later launcher retires a busy one once it is idle.
            // REGRESSION: after every install, the first launcher to reach each older-build slot host shut it down and
            // killed it mid-command, ending another agent's long command with exit 125.
            // REGRESSION: a host of another RELEASE (its payload names another build or protocol) was still ended so.
            var (claim, refused) = silent
                ? await TryClaimUnlessStuckAsync(metadata!.Pid, ct).ConfigureAwait(false)
                : await HostRetire.TryClaimIdleAsync(NewTransport, ct).ConfigureAwait(false);
            var outcome = claim is null
                ? refused
                : await claim.RetireAsync(HostProtocol.DefaultShutdownDeadlineMs, ct).ConfigureAwait(false);
            switch (outcome)
            {
                case HostRetire.Outcome.Busy:
                case HostRetire.Outcome.ShutdownUnconfirmed:   // alive, and free for anyone's command again
                    return false;
                case HostRetire.Outcome.Retired:
                    await WaitForListenerGoneAsync(GetShutdownDeadline(), ct).ConfigureAwait(false);
                    break;
                case HostRetire.Outcome.Unreachable when state == HostHealthState.Obsolete:
                    // It answers a health request but not the claim: give it a chance to drain and exit cleanly before
                    // we touch the endpoint. The wait is bounded, so an unresponsive host cannot block startup forever.
                    await TryRequestGracefulShutdownAsync(GetShutdownDeadline(), ct).ConfigureAwait(false);
                    break;
                // It was only slow after all, and may run someone's command.
                case HostRetire.Outcome.Unreachable when silent
                    && await CheckHealthAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false) != HostHealthState.Unhealthy:
                    return false;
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
                $"ps-bash-host at {Scheme}:{Endpoint} is alive but did not shut down gracefully " +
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
        IpcTransportFactory.RetireEndpoint(Scheme, Endpoint);
        HostMetadata.Remove(Scheme, Endpoint);

        // No healthy host running — spawn one. Verify the binary first so the
        // exception names the actual problem.
        if (!File.Exists(_hostBinaryPath))
            throw new HostUnavailableException(
                $"ps-bash-host binary not found at '{_hostBinaryPath}'. Cannot start host.");

        await SpawnAndWaitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>CPU time in one window below which a silent host does nothing: the timers of a hung .NET process use less.</summary>
    private static readonly TimeSpan WorkingHostCpu = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// When a host counts as stuck (docs/specs/host-lifecycle-contract.md). Asks a host that answered no health look for
    /// its execution lease, under the spawn lock and before anything of it is ended or unlinked. A claim, or
    /// <see cref="HostRetire.Outcome.Busy"/>: it lives. <see cref="HostRetire.Outcome.Unreachable"/>: it is stuck, as it
    /// said neither for a whole <see cref="SilenceWindow"/> and its process <paramref name="hostPid"/> used no CPU time
    /// worth the name meanwhile; one that does is asked again, for at most <see cref="HostStartupDeadline.MaxExtensions"/>
    /// more windows. With no live process (pid 0: none is known) there is nothing to wait for, and one claim settles it.
    /// REGRESSION: two missed health looks of 750 ms were enough, and on an overloaded machine a launcher ended the host
    /// with somebody else's command on it (exit 125).
    /// </summary>
    private async Task<(HostRetire.Claim? Claim, HostRetire.Outcome Refused)> TryClaimUnlessStuckAsync(int hostPid, CancellationToken ct)
    {
        TimeSpan? Cpu() => HostStartupDeadline.CpuOfPid(hostPid);
        var deadline = new HostStartupDeadline(SilenceWindow, cpuAtStart: Cpu() ?? TimeSpan.Zero, minCpuAdvance: WorkingHostCpu);
        while (true)
        {
            using (var window = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                // Also bounds the sending of the claim, which a host that reads nothing can block.
                window.CancelAfter(SilenceWindow);
                try
                {
                    var answer = await HostRetire.TryClaimIdleAsync(NewTransport, window.Token).ConfigureAwait(false);
                    if (answer.Claim is not null || answer.Refused == HostRetire.Outcome.Busy) return answer;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* silent for the whole window */ }
            }
            if (!HostLivenessWatchdog.IsProcessAlive(hostPid)) return (null, HostRetire.Outcome.Unreachable);
            await Task.Delay(_startupPollInterval, ct).ConfigureAwait(false);
            if (!deadline.Continue(Cpu)) return (null, HostRetire.Outcome.Unreachable);
        }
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
            // outer loop times out via StartupTimeout regardless. Returns true iff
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
    /// bind later and orphan the replacement this launcher is about to start. One that did come up, and is silent
    /// now, is no pending spawn: false, and the caller asks for its lease before it ends anything.
    /// </summary>
    private async Task<bool> WaitForPendingSpawnAsync(CancellationToken ct)
    {
        if (Lifetime == Lifetime.PerInvocation || Scheme != "unix") return false;
        var pending = PendingHostSpawn.TryRead(Endpoint);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            switch (PendingHostSpawn.Judge(pending, DateTime.UtcNow, StartupTimeout, static id => id.IsRunning(),
                id => PendingHostSpawn.HasComeUp(Scheme, Endpoint, id)))
            {
                case PendingHostSpawn.Verdict.None:
                    if (pending is { } settled) PendingHostSpawn.Clear(Endpoint, settled);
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
        var deadline = new HostStartupDeadline(StartupTimeout);
        while (deadline.Continue(() => HostStartupDeadline.CpuOfPid(HostMetadata.TryRead(Scheme, Endpoint)?.Pid ?? 0)))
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

    private async Task SpawnAndWaitAsync(CancellationToken ct)
    {
        var args = new List<string> { $"--ipc-endpoint={Scheme}:{Endpoint}" };
        // REFACTOR-7: a PerInvocation host is private to this launcher — pass
        // our PID so the host's ParentDeathWatcher self-terminates if the
        // launcher is force-killed before EndPrivateHost can run. The Daemon path
        // intentionally does NOT pass a launcher PID: a shared daemon must
        // outlive any single launcher.
        if (Lifetime == Lifetime.PerInvocation)
            args.Add($"--launcher-pid={Environment.ProcessId}");
        // The daemon outlives this launcher but not its session: it watches the anchor that
        // keyed its endpoint and exits soon after that process is gone. Without this, an
        // anchor that is a per-call shell (an unrecognized agent above it) left one idle
        // daemon per call for the full idle timeout.
        else if (_sessionAnchor is { } anchor)
            args.Add($"{ProcessIdentity.SessionAnchorArg}={anchor.ToArgumentValue()}");
        // A nested daemon (see IpcWorker.StartAsync) idles out sooner than a top-level one: it only exists to serve repeated
        // nested calls, and nothing reaps it when its parent host goes away. The window is THIS host's argument, never
        // the launcher's own environment set around the spawn: that is the whole process's, so a host or child another
        // thread started meanwhile inherited it, and the restore raced (HostIdleWindow).
        if (Slot > 0)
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
            recordPending = Lifetime != Lifetime.PerInvocation && Scheme == "unix";
            if (recordPending) PendingHostSpawn.Record(Endpoint, proc);

            // Test seam: record that this launcher actually spawned a host on this
            // endpoint. Single-flight (TryReachHostAsync) must keep this at
            // exactly one per shared endpoint under a concurrent cold-start race.
            SpawnCounts.AddOrUpdate($"{Scheme}:{Endpoint}", 1, static (_, n) => n + 1);

            // One clock (HostStartupDeadline): past it, a host still burning CPU is starting, not stuck.
            var deadline = new HostStartupDeadline(StartupTimeout);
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
                if (health == HostHealthState.Obsolete && Lifetime == Lifetime.PerInvocation)
                    throw new HostUnavailableException(
                        $"ps-bash-host at '{_hostBinaryPath}' is not this launcher's build " +
                        $"(it does not answer '{HostProtocol.HealthPayload}'); reinstall ps-bash and ps-bash-host together.");
                if (health == HostHealthState.Healthy)
                {
                    spawnSucceeded = true;
                    // PerInvocation owns the host process for the lifetime of
                    // the worker — keep the handle so EndPrivateHost can kill the
                    // tree. Daemon leaves the host running for the next launcher
                    // and must NOT retain (or later kill) the handle.
                    if (Lifetime == Lifetime.PerInvocation)
                    {
                        _ownedHost = proc;
                        if (OperatingSystem.IsWindows())
                            _ownedTree = WindowsProcessTree.TryContain(proc);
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
            if (recordPending) PendingHostSpawn.Clear(Endpoint);
            if (!spawnSucceeded && proc is not null)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); }
                catch { /* best effort */ }
                proc.Dispose();
            }
            else if (Lifetime != Lifetime.PerInvocation)
            {
                // Daemon: we do not retain the handle; dispose it now. The host
                // process keeps running — disposing a Process handle does not
                // terminate the process.
                proc?.Dispose();
            }
            // PerInvocation + spawnSucceeded: _ownedHost now holds the live
            // handle; EndPrivateHost disposes it. Do NOT dispose here.
        }
    }

    /// <summary>
    /// Recovery for a per-call timeout. A short health re-probe only raises the
    /// suspicion that the host is stuck; <see cref="TryClaimUnlessStuckAsync"/>
    /// decides. A stuck host is ended so the next invocation self-heals; one that is
    /// merely slow, or busy with someone's command, is left
    /// untouched. PerInvocation hosts are private and torn down by
    /// <see cref="EndPrivateHost"/>, so only the shared Daemon host needs endpoint
    /// retirement here. Best-effort throughout: any failure is swallowed so it
    /// never masks the <see cref="TimeoutException"/> the caller is about to throw.
    /// </summary>
    public async Task RetireIfUnresponsiveAsync()
    {
        try
        {
            // A fresh, short probe on a NEW connection. A host that is single-
            // flighted and wedged on our timed-out call cannot answer this either
            // (→ Unhealthy → look closer); a concurrent host that is merely busy still
            // answers (→ Healthy/Starting → leave alone), and so does a host of another
            // build that has taken the endpoint since (→ Obsolete → leave alone).
            var state = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), CancellationToken.None)
                .ConfigureAwait(false);
            if (state != HostHealthState.Unhealthy)
                return;

            // PerInvocation's owned host is killed by EndPrivateHost; nothing to
            // retire at the endpoint level.
            if (Lifetime == Lifetime.PerInvocation)
                return;

            // Shared Daemon host looks wedged. Retire it ONLY under the spawn lock
            // (#9): the endpoint-scoped lock serializes this against every other
            // launcher's spawn/replace and retirement, so one launcher's per-call
            // timeout can no longer kill a daemon that other launchers are mid-
            // command on. If another launcher already holds the lock it owns host
            // lifecycle right now — leave it be rather than racing its decision.
            using var spawnLock = HostSpawnLock.TryAcquire(Scheme, Endpoint, out _);
            if (spawnLock is null)
                return; // contended (another launcher owns lifecycle) or no lock file — either way, don't kill unguarded

            // Re-probe under the lock before killing. The host may have recovered,
            // or a lock-holder we queued behind may have already replaced it — in
            // either case a fresh probe now answers and we must not kill it.
            var confirm = await CheckHealthAsync(TimeSpan.FromMilliseconds(750), CancellationToken.None)
                .ConfigureAwait(false);
            if (confirm != HostHealthState.Unhealthy)
                return;

            // Still no answer. Ask for its lease before anything is ended or unlinked: a claim or a refusal proves
            // that it lives, and then the host, its socket and its sidecar stay.
            var metadata = HostMetadata.TryRead(Scheme, Endpoint);
            bool weOwnIt = metadata is not null && HostOwnership.Classify(metadata, Environment.UserName, out _)
                == HostOwnership.CleanupDecision.SafeProcessShutdown;
            var (claim, refused) = await TryClaimUnlessStuckAsync(weOwnIt ? metadata!.Pid : 0, CancellationToken.None)
                .ConfigureAwait(false);
            if (claim is not null)
            {
                await claim.DisposeAsync().ConfigureAwait(false);
                return;
            }
            if (refused == HostRetire.Outcome.Busy)
                return;

            // Stuck. Kill the recorded owner if (and only if) we can prove
            // ownership, then unlink the endpoint + sidecar so the next launcher
            // spawns a fresh host. Reuses the same ownership-gated cleanup
            // primitives SpawnOrReplaceHostAsync relies on.
            if (weOwnIt)
                TryKillRecordedHost(metadata!);
            IpcTransportFactory.RetireEndpoint(Scheme, Endpoint);
            HostMetadata.Remove(Scheme, Endpoint);
        }
        catch
        {
            // Best-effort recovery — never mask the TimeoutException.
        }
    }

    /// <summary>The shared host is being retired, or we go to another one: resolve the pid anew on the next connection.</summary>
    public void ForgetHostPid() => _cachedHostPid = 0;

    /// <summary>
    /// Recovery for a pre-output transport RESET on a private host: OUR host died mid-command, so kill the stale
    /// handle, clean the process-local endpoint, and spawn a fresh private host on it. Throws
    /// <see cref="HostUnavailableException"/> if no host can be brought up.
    /// </summary>
    public async Task RespawnPrivateHostAsync(CancellationToken ct)
    {
        KillOwnedHost();
        _cachedHostPid = 0; // old host gone; SpawnAndWaitAsync re-caches
        IpcTransportFactory.RetireEndpoint(Scheme, Endpoint);
        await SpawnAndWaitAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// REFACTOR-7: PerInvocation owns its private host — kill the tree so the host never outlives this launcher, then
    /// unlink the process-local socket artifact. Does nothing for a Daemon: the shared host stays up for the next
    /// launcher and its endpoint is the canonical per-session one.
    /// </summary>
    public void EndPrivateHost()
    {
        if (Lifetime != Lifetime.PerInvocation || _ownedHost is null) return;
        KillOwnedHost();

        // The host's metadata sidecar and (on POSIX) the socket file are
        // process-local artifacts of a host we just killed — remove them so
        // the per-user runtime dir does not accumulate dead per-invocation
        // sockets (see PsBashRuntimeDirectory).
        try { IpcTransportFactory.RetireEndpoint(Scheme, Endpoint); } catch { }
        try { HostMetadata.Remove(Scheme, Endpoint); } catch { }
    }

    private void KillOwnedHost()
    {
        var host = _ownedHost;
        _ownedHost = null;
        try { _ownedTree?.Kill(); _ownedTree?.Dispose(); } catch { /* best effort */ }
        _ownedTree = null;
        if (host is null) return;
        try { if (!host.HasExited) host.Kill(entireProcessTree: true); }
        catch { /* already exited / race — best effort */ }
        try { host.Dispose(); } catch { /* best effort */ }
    }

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
            return _ownedTree?.SetSuspended(suspend) ?? JobProcess.SuspendProcess(pid, suspend);
        // Stop the host first, so it starts nothing more while its tree is walked; resume the tree before the host.
        bool any = false;
        if (suspend) any |= JobProcess.SuspendProcess(pid, true);
        foreach (var child in PsBash.Core.Platform.ProcessInfo.Descendants(pid))
            any |= JobProcess.SuspendProcess(child, suspend);
        if (!suspend) any |= JobProcess.SuspendProcess(pid, false);
        return any;
    }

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

    private enum HostHealthState
    {
        Unhealthy,
        Starting,
        Healthy,
        /// <summary>Host answered but with an incompatible protocol/build payload.</summary>
        Obsolete,
    }
}
