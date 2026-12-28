using PsBash.Core.Runtime.Ipc;
using PsBash.Host.Runtime;
using System.Collections.Concurrent;

namespace PsBash.Host.Server;

/// <summary>
/// Handles a single accepted connection: reads one request, checks out an isolated
/// <see cref="SdkWorker"/> from the <see cref="WorkerPool"/>, executes the command,
/// streams the response, and releases the worker (whose runspace is discarded so
/// the next command runs in a clean session).
/// </summary>
internal sealed class Connection
{
    // Belt-and-suspenders reset of globals that a transpiled command may set
    // ('set -e' → __BashErrexit; positional params via BuildPositionalPreamble).
    // With per-connection pooled isolation each worker is already a fresh runspace,
    // so this is redundant for the daemon path — but it is cheap and keeps any
    // single-worker / warm-spare edge correct.
    private const string PerInvocationReset =
        "$global:__BashErrexit = $false; " +
        // The errexit-exempt-context counter (PsBuild.ErrexitSuppressVar): exists from the start so
        // a condition's `++` works under `set -u` even before the script's `set -e` runs.
        "$global:__BashErrexitSuppress = 0; " +
        "$ErrorActionPreference = 'Continue'; " +
        "$global:LASTEXITCODE = 0; " +
        "$global:BashPositional = $null; " +
        "$global:BashPositional0 = $null; " +
        "$global:BASH_SOURCE = @(); " +
        // `unset SHELL` hides the startup SHELL for the rest of that shell only.
        "$global:__BashShellUnset = $false; " +
        // Descriptors opened by `exec N<file` belong to one invocation.
        "try { Clear-BashFd } catch { } ";

    private readonly Stream _stream;
    private readonly WorkerPool<SdkWorker> _pool;
    private readonly HostServer? _server;

    internal Connection(Stream stream, WorkerPool<SdkWorker> pool, HostServer? server = null)
    {
        _stream = stream;
        _pool = pool;
        _server = server;
    }

    // Bound on how long a connection may sit half-open before its request arrives.
    // Without it an idle client that connects and sends nothing holds a connection
    // task (and, once the cap below is reached, an accept slot) forever. Generous
    // relative to a launcher that dials and immediately writes its request.
    private const int DefaultRequestReadTimeoutMs = 30_000;

    internal async Task HandleAsync(CancellationToken ct)
    {
        Mode mode;
        try
        {
            using var requestRead = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestRead.CancelAfter(RequestReadTimeoutMs());
            mode = await HostProtocol.ReadRequestAsync(_stream, requestRead.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The read deadline elapsed with no complete request: the client is idle, gone, or
            // (under heavy load) slow. Answer anyway — a waiting launcher otherwise saw only
            // "stream closed before EXIT" — and log it; caller cancellation still propagates.
            WorkerPool<SdkWorker>.DiagLog("Connection: request read timed out; closing idle connection");
            HostLog.Write($"request not received within {RequestReadTimeoutMs()} ms; connection closed");
            await HostServer.TryAnswerFailureAsync(_stream,
                $"ps-bash-host: request not received within {RequestReadTimeoutMs()} ms", exitCode: 2);
            return;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException)
        {
            WorkerPool<SdkWorker>.DiagLog($"Connection: malformed request: {ex.Message}");
            HostLog.Write($"malformed request: {ex.GetType().Name}: {ex.Message}");
            await HostServer.TryAnswerFailureAsync(_stream, $"ps-bash-host: malformed request: {ex.Message}", exitCode: 2);
            return;
        }

        string? command = mode switch
        {
            Mode.Health => null,
            Mode.Command c => c.Body,
            Mode.Stdin s => s.Body,
            Mode.Script sc => sc.Body,
            Mode.Interactive => null,
            _ => null
        };

        // PTY-4: pull the session-mode discriminant off whichever variant we're
        // handling. Only Command/Stdin/Script carry a SessionMode; Health and
        // Interactive (the legacy "begin REPL" handshake) always run framed.
        var sessionMode = mode switch
        {
            Mode.Command c => c.Session,
            Mode.Stdin s => s.Session,
            Mode.Script sc => sc.Session,
            _ => SessionMode.Framed,
        };

        // R06: the launcher's environment block. Non-null for every Command/Stdin/
        // Script frame from a R06+ launcher; null for legacy launchers and the
        // in-process interactive path. The worker resets its process environment
        // to exactly this block before running, so env/cwd-like state cannot leak
        // between invocations on the shared daemon.
        var environment = mode switch
        {
            Mode.Command c => c.Environment,
            Mode.Stdin s => s.Environment,
            Mode.Script sc => sc.Environment,
            _ => null,
        };

        if (mode is Mode.Shutdown sd)
        {
            await HostProtocol.WriteResponseLineAsync(_stream, HostProtocol.ShutdownAcceptedPayload, ct);
            await HostProtocol.WriteExitAsync(_stream, 0, ct);
            // Fire-and-forget the server-side drain so the response is delivered
            // even if the host's accept loop tears down immediately. The
            // server's RequestShutdownAsync excludes this connection because
            // ConnectionEnded fires when HandleAsync returns.
            if (_server is not null)
                _ = Task.Run(() => _server.RequestShutdownAsync(sd.DeadlineMs));
            return;
        }

        if (mode is Mode.Signal signal)
        {
            // A signal for the shell this host runs (`kill -USR1 $$` from a nested shell). Answered at once, never
            // behind the lease: the command holding the lease is the target (background-jobs.md §13).
            var outcome = PsBash.Core.ShellSignals.Deliver(signal.Number);
            HostLog.Write($"signal {signal.Number} delivered: {outcome}");
            await HostProtocol.WriteResponseLineAsync(_stream, ShellSignalSender.FormatOutcome(outcome), ct);
            await HostProtocol.WriteExitAsync(_stream, 0, ct);
            return;
        }

        if (mode is Mode.Health)
        {
            StartupTrace.MarkFirstCommand(_pool.IsReady ? "health ready" : "health starting");
            // Health must not consume a pool slot — it only inspects warm state.
            // A host the computer's script policy keeps from running commands is healthy too: it answers each with the reason.
            if (_pool.IsReady || PsBash.Cmdlets.ScriptPolicy.Refusal() is not null)
            {
                await HostProtocol.WriteResponseLineAsync(_stream, HostProtocol.HealthPayload, ct);
                await HostProtocol.WriteExitAsync(_stream, 0, ct);
            }
            else if (_pool.FirstWarmError is not null && !_pool.IsWarming)
            {
                await HostProtocol.WriteResponseLineAsync(_stream, "ps-bash-host worker failed", ct);
                await HostProtocol.WriteExitAsync(_stream, 1, ct);
            }
            else
            {
                await HostProtocol.WriteResponseLineAsync(_stream, HostProtocol.HealthStartingPayload, ct);
                await HostProtocol.WriteExitAsync(_stream, HostProtocol.HealthStartingExitCode, ct);
            }
            return;
        }

        if (command == null)
        {
            await HostProtocol.WriteExitAsync(_stream, 0, ct);
            return;
        }

        // One command at a time per host (env and cwd are process-global). A launcher that supplied an
        // environment block can run on another executor slot, so it is told "busy" BEFORE anything runs or
        // any of its stdin is read; requests that cannot move (queries, interactive) wait their turn.
        bool leased = false;
        if (_server is not null)
        {
            if (sessionMode == SessionMode.Framed && environment is not null)
            {
                if (!_server.TryEnterExecution())
                {
                    await HostProtocol.WriteExitAsync(_stream, HostProtocol.ExecBusyExitCode, ct);
                    return;
                }
            }
            else
            {
                await _server.EnterExecutionAsync(ct);
            }
            leased = true;
        }

        try
        {
            await RunLeasedAsync(mode, command, sessionMode, environment, ct);
        }
        finally
        {
            if (leased) _server!.ExitExecution();
        }
    }

    private async Task RunLeasedAsync(
        Mode mode, string command, SessionMode sessionMode,
        IReadOnlyList<KeyValuePair<string, string>>? environment, CancellationToken ct)
    {
        // Reset per-invocation state so globals set by one -c or script run
        // (e.g. set -e → $global:__BashErrexit, positional params) do not
        // leak into the next invocation on the shared SdkWorker runspace.
        command = PerInvocationReset + command;

        // Client-disconnect watchdog. Back-pressure must BLOCK on a live-but-slow
        // reader (a downstream `less` paused on a page), so write latency can no
        // longer be the liveness signal. This pending 1-byte read is: it only ever
        // completes on EOF/reset, never on a slow consumer. On disconnect it trips
        // execCts, which unblocks both the command and any blocked output write.
        // A silent command (`sleep 30`) never writes a frame, so the output path
        // alone could not notice a dead launcher — this watchdog covers both.
        //
        // Installed only for a live duplex transport in framed mode. A SEEKABLE stream
        // is an in-memory buffer (test doubles), where a read returning 0 means "end of
        // buffer", not "peer gone" — watching one would abandon every command.
        // Interactive sessions are excluded because their stream carries additional
        // protocol traffic that this detector must not consume.
        using var clientGone = new CancellationTokenSource();
        using var watchStop = new CancellationTokenSource();
        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(ct, clientGone.Token);
        // The launcher forwarding its own stdin (STDIN-FEED header): the same pending read that would be the
        // disconnect detector instead PUMPS the stdin frames, and still reports a closed stream as "client
        // gone". The end-of-input marker is NOT a disconnect — the launcher keeps reading the response.
        // It asks the launcher for that stdin at the command's first read, through the output queue: one writer per stream.
        IpcOutputQueue? askThrough = null;
        LauncherStdinFeed? stdinFeed = mode is Mode.Command { StdinFollows: true } && !_stream.CanSeek
            ? new LauncherStdinFeed(execCts.Token) { AskLauncher = () => askThrough?.WriteStdinWanted() }
            : null;
        if (stdinFeed is not null)
            _ = PumpLauncherStdinAsync(stdinFeed, _stream, clientGone, watchStop.Token);
        else if (sessionMode == SessionMode.Framed && !_stream.CanSeek)
            _ = WatchForClientDisconnectAsync(_stream, clientGone, watchStop.Token);

        // `await using` binds disposal to the whole remaining scope, so ANY exit
        // after construction — including a throw from _pool.AcquireAsync below
        // (cancellation / pool disposed / worker-spawn failure) — disposes the
        // queue and unpins its drain task. Disposing an unwritten/never-faulted
        // queue is safe: DisposeAsync → CompleteAsync → CompleteAdding on an empty
        // queue lets the drain foreach exit immediately (no hang). In interactive
        // mode frameWriter is null and `await using` on null is a no-op. The queue
        // is built on execCts so a client disconnect still unblocks a full-queue
        // write (back-pressure) — without aborting on mere slowness.
        await using IpcOutputQueue? frameWriter = sessionMode == SessionMode.Interactive
            ? null
            : new IpcOutputQueue(_stream, execCts.Token);
        askThrough = frameWriter;

        // PTY-4: in interactive mode the host runspace's Console.Out is the PTY
        // slave (PtySpawner wired stdio inheritance). Bypass the IPC writer so
        // command output bytes flow straight from Out-Default / Write-Host /
        // BashText emitters to the terminal — preserving raw TUI byte fidelity
        // (escape sequences, cursor moves) and removing the IPC line-framing
        // throughput bottleneck. The IPC channel then carries only protocol
        // events: the EXIT sentinel and the trailing PROMPT-READY lifecycle
        // signal.
        //
        // Output sink contract per mode (see SdkWorker.RunCommand for the
        // forwarder wiring):
        //   Framed       → output != null → IPC WriteOutput, no console writes
        //   Interactive  → output == null → SdkWorker falls back to Console.Write
        //                                    (and ExitTrackingHostUI's forwarder
        //                                    is also wired to Console.Write so
        //                                    Out-Default formatter rows land in
        //                                    the same byte stream)
        Action<string>? outputSink = sessionMode == SessionMode.Interactive
            ? null
            : line => frameWriter!.Write(line, StreamTag.Stdout);

        // REFACTOR-4: in framed mode the stderr sink is a STDERR-tagged IPC
        // frame writer; in interactive mode (PTY) stderr — like stdout — goes
        // straight to the host's Console (the PTY slave), so pass null and let
        // SdkWorker fall back to Console.Error.
        Action<string>? errorSink = sessionMode == SessionMode.Interactive
            ? null
            : line => frameWriter!.Write(line, StreamTag.Stderr);

        // Check out an isolated worker for this one command; discard it on the way
        // out so the next -c never sees this command's session state. Distinct
        // connections get distinct (isolated) workers; execution itself is still
        // serialized by the host's execution lease (HostServer._execLease).
        WorkerPool<SdkWorker>.DiagLog("Connection: acquiring worker");
        SdkWorker? worker = null;
        bool workerFaulted = false;
        int exitCode;

        StartupTrace.MarkFirstCommand("first-command-request");
        try
        {
            worker = _server is null
                ? await _pool.AcquireAsync(execCts.Token).ConfigureAwait(false)
                : await _server.AcquireWorkerAsync(execCts.Token).ConfigureAwait(false);
            WorkerPool<SdkWorker>.DiagLog("Connection: acquired; executing command");
            StartupTrace.MarkFirstCommand("first-command-worker");

            // R05: acknowledge execution-start on the framed channel BEFORE the
            // command runs and before any output frame. The launcher retries a
            // pre-output transport reset ONLY when it never saw this frame, so a
            // reset after a silent command completed (`echo x >> f`, `rm`,
            // `mkdir`) can no longer re-run it. Emitted directly on the stream
            // (not via the output queue) so it cannot interleave with output; the
            // queue is empty here because execution has not started. Interactive
            // sessions are excluded — their launcher uses the PTY, not this
            // framed-retry reader.
            if (sessionMode == SessionMode.Framed)
                await HostProtocol.WriteStartedAsync(_stream, execCts.Token).ConfigureAwait(false);

            // A command whose jobs run in a host process of their own will need a private host soon: start one now,
            // while this command runs, instead of when the `&` statement is reached. A job that runs in this process
            // needs none (a spare started for it was never used and was torn down 60 s later).
            // In-process jobs: open their runspaces now too (once per host; docs/specs/background-jobs.md section 12.5).
            if (UsesBackgroundJobs(command))
            {
                var bgMode = Environment.GetEnvironmentVariable("PSBASH_BG_MODE");
                if (ProcessJobCount(command, bgMode) is var processJobs and > 0) JobHostSpares.Prewarm(processJobs);
                if (UsesInProcessJobs(command, bgMode))
                {
                    // The jobs' bodies compiled before the command starts, not between its launches (section 12.5).
                    SdkRunspace.PrepareJobBodies(command, includeIsolated: bgMode == "inproc");
                    SdkRunspace.WarmJobRunspaces();
                }
            }

            // A nested shell (`bash -c`, a `#!` script) runs in a job runspace of this host (NestedShell): open them now too.
            else if (command.Contains("Invoke-BashBash", StringComparison.Ordinal))
                SdkRunspace.WarmJobRunspaces();

            exitCode = await worker.ExecuteWithOutputAsync(
                command, outputSink, errorSink, execCts.Token, environment, stdinFeed?.CreateCursor());
            WorkerPool<SdkWorker>.DiagLog($"Connection: executed, exit={exitCode}");
            StartupTrace.FirstCommandDone();
        }
        catch (OperationCanceledException) when (clientGone.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // The launcher is gone: there is no one to receive a response, and the
            // command has been stopped. Abandon quietly — the point of the cancel is
            // to release the execution lease promptly for everyone else.
            // The finally below cancels the watchdog and releases the worker.
            WorkerPool<SdkWorker>.DiagLog("Connection: client disconnected; command abandoned");
            return;
        }
        catch (Exception ex) when (ex is not IpcOutputException
                                   && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            workerFaulted = true;
            // Worker construction (including assembly/module load) and failures
            // before command execution used to escape to HostServer, which could
            // only log and close the stream. Give the launcher a complete,
            // actionable protocol response instead. Transport failures and caller
            // cancellation still escape unchanged: attempting another write to a
            // disconnected/cancelled client would only obscure the original event.
            if (frameWriter is not null)
                await frameWriter.CompleteAsync().ConfigureAwait(false);

            var detail = string.IsNullOrWhiteSpace(ex.Message)
                ? ex.GetType().Name
                : ex.Message;
            bool refused = ex is PsBash.Cmdlets.ScriptPolicyException;
            // STDERR frames are exact bytes (the launcher writes them raw), so a line carries its LF.
            await HostProtocol.WriteResponseLineAsync(
                _stream,
                $"{(refused ? "ps-bash" : "ps-bash-host worker failure")}: {detail}\n",
                StreamTag.Stderr,
                ct).ConfigureAwait(false);
            await HostProtocol.WriteExitAsync(_stream, refused ? PsBash.Cmdlets.ScriptPolicy.RefusedExitCode : 1, ct).ConfigureAwait(false);
            WorkerPool<SdkWorker>.DiagLog($"Connection: worker failure: {detail}");
            return;
        }
        finally
        {
            watchStop.Cancel();
            stdinFeed?.Dispose();
            HostFolders.Restore(); // before the release, which opens the next spare
            if (worker is not null)
            {
                if (_server is null) _pool.Release(worker);
                else _server.ReleaseWorker(worker, discard: workerFaulted);
                WorkerPool<SdkWorker>.DiagLog("Connection: released worker");
            }
            if (frameWriter is not null)
            {
                // CompleteAsync drains the queue and rethrows a writer failure so the
                // caller sees it — the `await using` DisposeAsync at scope end would
                // swallow that failure ("best-effort" teardown), so CompleteAsync stays
                // here on the normal exit path. DisposeAsync re-runs CompleteAdding
                // (idempotent) on the already-drained queue and disposes it.
                //
                // Exception: when the CLIENT is gone, a failed drain is the expected
                // outcome, not news. Swallow it so an abandoned connection unwinds
                // quietly instead of logging a transport error for something we
                // deliberately cancelled.
                if (clientGone.IsCancellationRequested)
                {
                    try { await frameWriter.CompleteAsync().ConfigureAwait(false); }
                    catch { /* client already gone */ }
                }
                else
                {
                    await frameWriter.CompleteAsync().ConfigureAwait(false);
                }
            }
        }
        // Belt-and-suspenders for the abandoned case: if the worker returned normally
        // after its pipeline was stopped (rather than surfacing the cancellation), there
        // is still nobody to write to. Skip the exit frame instead of throwing an
        // IOException that would surface as a spurious "connection error" in the log.
        if (clientGone.IsCancellationRequested)
        {
            WorkerPool<SdkWorker>.DiagLog("Connection: client disconnected; skipping exit frame");
            return;
        }

        // Outside every catch above: a failure from here on (or from the finally's output drain)
        // escapes HandleAsync — HostServer answers it (HostServer.TryAnswerFailureAsync).
        FaultForTest?.Invoke("before-exit");
        await HostProtocol.WriteExitAsync(_stream, exitCode, ct);
        WorkerPool<SdkWorker>.DiagLog("Connection: wrote exit");

        if (sessionMode == SessionMode.Interactive)
        {
            // Lifecycle cue: the host is idle and the launcher may re-take
            // terminal control (restore line-editor cursor, repaint prompt).
            // Skipped in framed mode for back-compat — pre-PTY-4 launchers
            // would treat the unexpected line as a malformed response frame.
            await HostProtocol.WritePromptReadyAsync(_stream, ct);
        }
    }

    /// <summary>
    /// Trips <paramref name="clientGone"/> when the launcher closes or resets its end
    /// of the connection while a command is running.
    ///
    /// A single pending 1-byte read is the transport-agnostic detector: in framed mode
    /// the whole request (including any stdin/script body) is consumed by
    /// <c>ReadRequestAsync</c> before this point and the client sends nothing further,
    /// so this read only ever completes with EOF (clean close) or throws (reset). It
    /// deliberately does NOT fire on a read returning data — that would mean an
    /// unexpected protocol byte, which is not evidence of a disconnect.
    ///
    /// Never throws: the watchdog is advisory, and on some transports a pending read
    /// is not truly cancellable, so it may instead be completed later by the stream's
    /// disposal. Every outcome is swallowed.
    /// </summary>
    private static async Task WatchForClientDisconnectAsync(
        Stream stream, CancellationTokenSource clientGone, CancellationToken stop)
    {
        try
        {
            var buffer = new byte[1];
            if (await stream.ReadAsync(buffer.AsMemory(0, 1), stop).ConfigureAwait(false) == 0)
                Trip(clientGone);
        }
        catch (OperationCanceledException) { /* command finished first */ }
        catch (ObjectDisposedException) { /* connection already torn down */ }
        catch (IOException) { Trip(clientGone); /* reset by peer */ }
        catch (Exception) { /* advisory only — never fail the connection */ }

        static void Trip(CancellationTokenSource cts)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Stdin-forwarding counterpart of <see cref="WatchForClientDisconnectAsync"/>: reads the launcher's
    /// <c>STDIN:</c> frames into <paramref name="feed"/> and trips <paramref name="clientGone"/> only when
    /// the stream closes (or resets) before the command finished.
    /// </summary>
    private static async Task PumpLauncherStdinAsync(
        LauncherStdinFeed feed, Stream stream, CancellationTokenSource clientGone, CancellationToken stop)
    {
        try
        {
            if (await feed.PumpAsync(stream, stop).ConfigureAwait(false))
                TripClientGone(clientGone);
            else
            {
                // End of input was delivered. Keep the disconnect detector armed: a closed stream is
                // still the only liveness signal a silent command has.
                await WatchForClientDisconnectAsync(stream, clientGone, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { /* command finished first */ }
        catch (ObjectDisposedException) { /* connection already torn down */ }
        catch (IOException) { TripClientGone(clientGone); /* reset by peer */ }
        catch (Exception) { /* advisory only — never fail the connection */ }
    }

    private static void TripClientGone(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>One frame for the launcher: output, or (<paramref name="Line"/> null) the request for its stdin.</summary>
    private readonly record struct IpcOutputFrame(StreamTag Tag, string? Line);

    /// <summary>
    /// Marks failures of this connection's framed response transport. Worker
    /// code may legitimately throw <see cref="IOException"/> (including
    /// assembly/module loading failures), so IOException itself is not a safe
    /// proxy for a disconnected client.
    /// </summary>
    private sealed class IpcOutputException : IOException
    {
        public IpcOutputException(string message, Exception? inner = null)
            : base(message, inner) { }
    }

    private sealed class IpcOutputQueue : IAsyncDisposable
    {
        private const int DefaultCapacity = 4096;

        private readonly BlockingCollection<IpcOutputFrame> _queue;
        private readonly CancellationToken _ct;
        private readonly Task _drainTask;
        private Exception? _failure;

        public IpcOutputQueue(Stream stream, CancellationToken ct)
        {
            _ct = ct;
            _queue = new BlockingCollection<IpcOutputFrame>(QueueCapacity());
            _drainTask = Task.Run(async () =>
            {
                try
                {
                    foreach (var frame in _queue.GetConsumingEnumerable(ct))
                    {
                        if (frame.Line is null)
                            await HostProtocol.WriteStdinWantedAsync(stream, ct).ConfigureAwait(false);
                        else
                            await HostProtocol.WriteResponseLineAsync(stream, frame.Line, frame.Tag, ct)
                                .ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Connection is shutting down.
                }
                catch (Exception ex)
                {
                    _failure = ex;
                    try { _queue.CompleteAdding(); } catch { }
                }
            }, CancellationToken.None);
        }

        /// <summary>
        /// Ask for the launcher's stdin. A writer that is closed or has failed is no error of the reader: the command has
        /// ended or the launcher is gone (a program's stdin pump can start that late), and its feed then says end of input.
        /// </summary>
        public void WriteStdinWanted()
        {
            try { Add(new IpcOutputFrame(StreamTag.Stdout, null)); }
            catch (IpcOutputException) { }
        }

        public void Write(string line, StreamTag tag) => Add(new IpcOutputFrame(tag, line));

        private void Add(IpcOutputFrame frame)
        {
            if (_failure is not null)
                throw new IpcOutputException("IPC output writer failed.", _failure);

            try
            {
                // Back-pressure, not a liveness verdict. A full queue means the
                // consumer is slow (a `less` paused on a page), not dead, so block
                // until a slot frees. Death is signalled by the client-disconnect
                // watchdog cancelling _ct (execCts), which unblocks this Add with an
                // OperationCanceledException; a failed drain also completes the queue
                // and makes Add throw InvalidOperationException.
                _queue.Add(frame, _ct);
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                // Preserve caller cancellation all the way through HandleAsync;
                // it is lifecycle control, not a disconnected output transport.
                throw;
            }
            catch (InvalidOperationException ex)
            {
                throw new IpcOutputException("IPC output writer is closed.", ex);
            }
        }

        public async Task CompleteAsync()
        {
            try { _queue.CompleteAdding(); } catch { }
            await _drainTask.ConfigureAwait(false);
            if (_failure is not null)
                throw new IpcOutputException("IPC output writer failed.", _failure);
        }

        public async ValueTask DisposeAsync()
        {
            try { await CompleteAsync().ConfigureAwait(false); }
            catch { /* connection teardown best-effort */ }
            _queue.Dispose();
        }

        private static int QueueCapacity()
        {
            var raw = Environment.GetEnvironmentVariable("PSBASH_IPC_OUTPUT_QUEUE_CAPACITY");
            return int.TryParse(raw, out var value) && value > 0
                ? Math.Max(value, 16)
                : DefaultCapacity;
        }
    }

    /// <summary>
    /// Test seam: called with a stage name ("before-exit" — the command ran and its output drained,
    /// its EXIT frame not yet written; nothing in Connection catches a failure there) so a test can
    /// inject an escaping failure into a real connection and prove the client still gets an answer.
    /// Null in production.
    /// </summary>
    internal static Action<string>? FaultForTest { get; set; }

    private static int RequestReadTimeoutMs()
    {
        var raw = Environment.GetEnvironmentVariable("PSBASH_REQUEST_READ_TIMEOUT_MS");
        return int.TryParse(raw, out var value) && value > 0 ? value : DefaultRequestReadTimeoutMs;
    }

    private static bool UsesBackgroundJobs(string? command)
        => command is not null && command.Contains("Invoke-BashBackground", StringComparison.Ordinal);

    /// <summary>
    /// Whether the command can start a job in this process, so its job runspaces are worth opening: a call of
    /// <c>Invoke-BashBackground</c> without <c>-Isolated</c>. An <c>-Isolated</c> job (its body assigns) runs in a host
    /// process of its own, and opening four runspaces it never uses slowed the commands beside it on a loaded host.
    /// <paramref name="bgMode"/> is <c>PSBASH_BG_MODE</c>: <c>process</c> runs every job in a host process, <c>inproc</c> none.
    /// </summary>
    internal static bool UsesInProcessJobs(string command, string? bgMode)
    {
        const string Call = "Invoke-BashBackground", Isolated = " -Isolated";
        if (bgMode == "process") return false;
        if (bgMode == "inproc") return command.Contains(Call, StringComparison.Ordinal);
        for (int i = 0; (i = command.IndexOf(Call, i, StringComparison.Ordinal)) >= 0; i += Call.Length)
        {
            if (string.CompareOrdinal(command, i + Call.Length, Isolated, 0, Isolated.Length) != 0) return true;
        }
        return false;
    }

    /// <summary>
    /// Call sites of <c>Invoke-BashBackground</c> whose job runs in a host process of its own (<c>-Isolated</c>, or every
    /// one under <c>PSBASH_BG_MODE=process</c>, none under <c>inproc</c>): how many spare hosts the command can use at once.
    /// </summary>
    internal static int ProcessJobCount(string command, string? bgMode)
    {
        const string Call = "Invoke-BashBackground", Isolated = " -Isolated";
        if (bgMode == "inproc") return 0;
        int n = 0;
        for (int i = 0; (i = command.IndexOf(Call, i, StringComparison.Ordinal)) >= 0; i += Call.Length)
        {
            if (bgMode == "process" || string.CompareOrdinal(command, i + Call.Length, Isolated, 0, Isolated.Length) == 0) n++;
        }
        return n;
    }
}