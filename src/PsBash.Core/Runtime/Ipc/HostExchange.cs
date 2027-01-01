using PsBash.Core.Runtime.Compaction;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// One request on the host and its answer: connect, write the request, read the response frames, with the idle timeout,
/// the <see cref="HostLivenessWatchdog"/> and the <see cref="LauncherStdinPump"/> around it. Whether to try again after a
/// failure is <see cref="IpcWorker"/>'s decision.
/// </summary>
internal sealed class HostExchange : IDisposable
{
    private readonly HostConnector _host;
    private readonly Action<string, StreamTag> _streamFrame;
    private IpcWorker.HostObservation? _lastObservation;
    private long _idleRearmsOnFrame;

    /// <param name="host">Where the request goes; asked again on each run, since it can move to another slot.</param>
    /// <param name="streamFrame">Takes each output frame that is not held back for compact output.</param>
    public HostExchange(HostConnector host, Action<string, StreamTag> streamFrame)
    {
        _host = host;
        _streamFrame = streamFrame;
    }

    /// <summary>The host observed by the most recent exchange.</summary>
    public IpcWorker.HostObservation? LastObservation => _lastObservation;

    /// <summary>How many response frames re-armed the idle deadline (tests: the mechanism behind "output keeps a call alive").</summary>
    public long IdleRearmsOnFrame => Interlocked.Read(ref _idleRearmsOnFrame);

    public void Dispose() => Interlocked.Exchange(ref _lastObservation, null)?.Dispose();

    /// <summary>
    /// The host PROCESS the liveness watchdog was observing exited mid-exchange.
    /// Subclasses <see cref="System.IO.IOException"/> so the existing transport-reset
    /// recovery (retire/respawn) still recognizes it, but is a DISTINCT type so
    /// <see cref="IpcWorker"/> can refuse to retry it: the watched PID is not
    /// guaranteed to be the process serving this connection, so re-running would risk
    /// double-executing a no-output side-effecting command.
    /// </summary>
    internal sealed class HostProcessExitedException : System.IO.IOException
    {
        public HostProcessExitedException(string message) : base(message) { }
    }

    /// <summary>
    /// One connect → write-request → read-response exchange against the current
    /// host. Owns its own per-attempt timeout <see cref="CancellationTokenSource"/>
    /// (so it is safe to call again on retry). Converts a connect / idle timeout
    /// into a clean <see cref="TimeoutException"/> (after a best-effort host
    /// retire); lets a transport RESET (<see cref="IpcWorker.IsTransportReset"/>) propagate
    /// so the caller's retry loop can recover. <paramref name="onFirstFrame"/> is
    /// invoked the first time any output frame is delivered.
    /// </summary>
    public async Task<int> RunAsync(
        Mode mode, Stream? launcherStdin, TimeSpan idleTimeout, CompactedOutputWriter? compact,
        Action onFirstFrame, Action onStarted, CancellationToken ct)
    {
        bool unbounded = idleTimeout <= TimeSpan.Zero;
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
        var connectBound = unbounded ? _host.StartupTimeout : idleTimeout;
        try { timeoutCts.CancelAfter(connectBound); }
        catch (ObjectDisposedException) { }

        await using var transport = _host.NewTransport();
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
            await _host.RetireIfUnresponsiveAsync().ConfigureAwait(false);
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
        int hostPid = HostLivenessWatchdog.ResolveWatchdogPid(
            _host.Lifetime,
            _host.OwnedHostPid,
            _host.CachedHostPid,
            () => HostLivenessWatchdog.IsProcessAlive(_host.CachedHostPid),
            () => HostMetadata.TryRead(_host.Scheme, _host.Endpoint),
            _host.HostBinaryPath,
            HostOwnership.ProbeProcess);
        using var watchdogStop = new CancellationTokenSource();
        var observation = new IpcWorker.HostObservation { Pid = hostPid };
        Interlocked.Exchange(ref _lastObservation, observation)?.Dispose();
        Task? watchdog = hostPid > 0
            ? HostLivenessWatchdog.Start(hostPid, _host.HostBinaryPath, hostDeadCts, watchdogStop.Token, observation)
            : null;

        using var stdinPump = new LauncherStdinPump(
            mode is Mode.Command { StdinFollows: true } ? launcherStdin : null, stream);
        try
        {
            await using (stream)
            {
                await HostProtocol.WriteRequestAsync(stream, mode, linked.Token).ConfigureAwait(false);
                ArmIdle(); // reset: now waiting for the first response frame

                bool sawStarted = false;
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
                        if (compact is not null) compact.Write(line, tag);
                        else _streamFrame(line, tag);
                    },
                    () => { sawStarted = true; onStarted(); },
                    linked.Token,
                    stdinPump.Start).ConfigureAwait(false);
                stdinPump.Stop();

                bool refusedBusy = exitCode == HostProtocol.ExecBusyExitCode && !sawStarted && compact is { Held: 0 };
                if (!refusedBusy) compact?.Finish(exitCode, timedOut: false);

                return exitCode;
            }
        }
        catch (OperationCanceledException) when (hostDeadCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The host PROCESS died mid-exchange (watchdog). Surface it as a
            // transport reset so IpcWorker.SendRequestAsync's retry loop recovers it (pre-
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
            await _host.RetireIfUnresponsiveAsync().ConfigureAwait(false);
            compact?.Finish(124, timedOut: true);
            throw new TimeoutException(
                $"ps-bash: no output from host for {idleTimeout.TotalSeconds:0.##}s (idle timeout). " +
                "Raise it with --timeout <seconds> / PSBASH_TIMEOUT, or --timeout none to disable.");
        }
        finally
        {
            // Stop the watchdog. Fire-and-forget cancellation: the task observes
            // watchdogStop and exits; we never block command teardown on it.
            try { watchdogStop.Cancel(); } catch { }
            stdinPump.Stop();
        }
    }
}
