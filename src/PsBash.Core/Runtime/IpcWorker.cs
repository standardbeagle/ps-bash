using System.Diagnostics;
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
    private readonly HostConnector _host;
    private readonly ExecutorSlots _slots;
    private readonly HostExchange _exchange;
    // Serializes ExecuteAsync / QueryAsync on this worker. One request in flight at
    // a time is already the de facto model (a launcher issues one command; the pool
    // gives each -c connection its own worker), and it makes QueryAsync's temporary
    // OutputCallback swap safe: without it a concurrent request could observe or
    // clobber the swapped-in collector and misroute output frames.
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private int _disposed;

    /// <inheritdoc cref="HostConnector.SpawnCounts"/>
    internal static System.Collections.Concurrent.ConcurrentDictionary<string, int> SpawnCounts => HostConnector.SpawnCounts;

    public Action<string>? OutputCallback { get; set; }

    /// <summary>Receives STDERR frames (exact bytes, LF included) instead of the launcher's console. Null = console.</summary>
    public Action<string>? ErrorCallback { get; set; }

    /// <summary>OS pid of the private host this worker owns (<see cref="Lifetime.PerInvocation"/>); 0 otherwise.</summary>
    public int OwnedHostPid => _host.OwnedHostPid;

    /// <inheritdoc cref="HostConnector.SuspendOwnedHost"/>
    public bool SuspendOwnedHost(bool suspend) => _host.SuspendOwnedHost(suspend);

    /// <summary>The endpoint of the host this worker runs its command on (the executor slot it settled on).</summary>
    public string Endpoint => _host.Endpoint;

    public bool HasExited => _disposed != 0;

    private IpcWorker(HostConnector host)
    {
        _host = host;
        _slots = new ExecutorSlots(host);
        _exchange = new HostExchange(host, StreamFrame);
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
        => new(new HostConnector(scheme, endpoint, hostBinaryPath, TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(50), lifetime, sessionAnchor: null));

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
        var worker = new IpcWorker(
            new HostConnector(scheme, endpoint, hostBinaryPath, timeout, poll, lifetime, sessionAnchor));
        worker._slots.InsideEnclosingHost = enclosingHostEndpoint is not null;
        if (lifetime == Lifetime.PerInvocation)
            await worker._host.SpawnPrivateHostAsync(ct).ConfigureAwait(false);
        else if (enclosingHostEndpoint is { } inside)
            await worker._slots.StartPastEnclosingHostAsync(inside, ct).ConfigureAwait(false);
        else
            await worker._slots.EnsureHostReachableAsync(ct).ConfigureAwait(false);
        return worker;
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

    private async Task<int> SendRequestAsync(Mode mode, CancellationToken ct)
    {
        var idleTimeout = GetCallTimeout();
        var compact = EnvFlags.IsTruthy("PSBASH_COMPACT_OUTPUT")
            ? new CompactedOutputWriter(
                CommandLabel(mode), Environment.GetEnvironmentVariable("PSBASH_COMPACT_ROUTE"), StreamFrame)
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
        // HostExchange.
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
                int exit = await _exchange.RunAsync(
                    mode, LauncherStdin, idleTimeout, compact,
                    () => framesDelivered = true, () => startedReceived = true, ct).ConfigureAwait(false);
                // The host's execution lease was taken: it refused BEFORE running anything or reading any
                // stdin, so the command is re-sent to another executor slot without using a retry.
                if (exit == HostProtocol.ExecBusyExitCode && !startedReceived && !framesDelivered
                    && _host.Lifetime == Lifetime.Daemon)
                {
                    busySince ??= System.Diagnostics.Stopwatch.StartNew();
                    await _slots.YieldToAnotherSlotAsync(busySince, ct).ConfigureAwait(false);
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
                bool watchdogDeath = ex is HostExchange.HostProcessExitedException;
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
                // collected so far, then surface the failure.
                compact?.FlushPartial();
                // Diagnose BEFORE retiring: retirement may itself end the host process.
                var obs = _exchange.LastObservation;
                obs?.Refresh();
                bool aliveNow = obs is { Pid: > 0 } && !obs.Exited && HostLivenessWatchdog.IsProcessAlive(obs.Pid);
                // A dying process closes its socket before it is gone, so one look right after the reset said "still
                // running" of a host that was killed. A host that only dropped us is still there after the wait.
                for (int waited = 0; aliveNow && waited < HostExitGraceMs; waited += 25)
                {
                    await Task.Delay(25, CancellationToken.None).ConfigureAwait(false);
                    obs!.Refresh();
                    aliveNow = !obs.Exited && HostLivenessWatchdog.IsProcessAlive(obs.Pid);
                }
                // Output already streamed (unsafe to retry) or retries exhausted:
                // retire so the next invocation self-heals, then surface the
                // failure (Program.cs maps it to a one-line diagnostic + exit 125).
                await _host.RetireIfUnresponsiveAsync().ConfigureAwait(false);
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


    /// <summary>
    /// Recovery for a pre-output transport RESET: bring up a host we can retry
    /// against. For a shared <see cref="Lifetime.Daemon"/>, reuse a host that
    /// still answers the health handshake, else retire the corpse and spawn a
    /// fresh one (single-flighted) — exactly the <see cref="ExecutorSlots.EnsureHostReachableAsync"/>
    /// path. A private <see cref="Lifetime.PerInvocation"/> host is replaced by a new one. Throws
    /// <see cref="HostUnavailableException"/> if no host can be brought up.
    /// </summary>
    private async Task RetireAndRespawnAsync(CancellationToken ct)
    {
        if (_host.Lifetime == Lifetime.PerInvocation)
        {
            await _host.RespawnPrivateHostAsync(ct).ConfigureAwait(false);
            return;
        }
        _host.ForgetHostPid();
        await _slots.EnsureHostReachableAsync(ct).ConfigureAwait(false);
    }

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

    public static string GetHostBinaryName()
        => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "ps-bash-host.exe"
            : "ps-bash-host";

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _exchange.Dispose();
        _host.EndPrivateHost();
        _slots.Dispose(); // the overflow ticket, released after the host is gone
        try { _requestGate.Dispose(); } catch { /* best effort */ }
        return ValueTask.CompletedTask;
    }

    // What the parts decide, under the worker's name: the tests exercise them through it.

    internal static bool ShouldReuseLocally(
        HostMetadata? meta, string hostBinaryPath, string expectedBuildIdentity, Func<int, bool> isAlive)
        => HostConnector.ShouldReuseLocally(meta, hostBinaryPath, expectedBuildIdentity, isAlive);

    internal static int FirstSlotPastEnclosingHost(string enclosingHostEndpoint)
        => ExecutorSlots.FirstSlotPastEnclosingHost(enclosingHostEndpoint);

    internal static int ResolveWatchdogPid(
        Lifetime lifetime, int ownedHostId, int cachedHostPid, Func<bool> cachedPidIsAlive,
        Func<HostMetadata?> readFreshMetadata, string? hostBinaryPath,
        Func<int, (bool Alive, string? ExecutablePath)> probeProcess)
        => HostLivenessWatchdog.ResolveWatchdogPid(
            lifetime, ownedHostId, cachedHostPid, cachedPidIsAlive, readFreshMetadata, hostBinaryPath, probeProcess);

    internal static bool ShouldWatchProcess(string? runningExecutablePath, string? hostBinaryPath)
        => HostLivenessWatchdog.ShouldWatchProcess(runningExecutablePath, hostBinaryPath);

    internal static string? TryWriteFailureTee(string command, IReadOnlyList<OutputFrame> frames)
        => CompactedOutputWriter.TryWriteFailureTee(command, frames);

    internal long IdleRearmsOnFrame => _exchange.IdleRearmsOnFrame;

    internal bool AssumeSlotHostsReachableForTest { set => _slots.AssumeSlotHostsReachableForTest = value; }

    internal string? PrivateHostEndpointForTest { set => _host.PrivateHostEndpointForTest = value; }

    internal bool InsideEnclosingHostForTest { set => _slots.InsideEnclosingHost = value; }

    internal int SlotForTest => _host.Slot;
}
