using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;
using PsBash.Host.Runtime;
using PsBash.Host.Server;
using PsBash.Host.Shell;

namespace PsBash.Host;

internal sealed class Program
{
    static async Task<int> Main(string[] args)
    {
        // A relative setting is relative to the folder the host was started in; the log's own path is one of them.
        SettingsPaths.MakeAbsolute();
        // Before anything that can fail: every exit (and unhandled crash) is logged with its reason.
        HostLog.InstallProcessHandlers();
        StartupTrace.Mark("main");
        // Before ANY Regex is constructed (the default is read once): user patterns from grep/sed/awk/
        // [[ =~ ]] run on .NET's backtracking engine, where `(a+)+$` against "aaaa…!" never finishes —
        // and a managed regex loop cannot be stopped, so the command held the host's process-wide exec
        // gate forever and every later command on the host hung behind it. With a default timeout a
        // pathological match fails that command (RegexMatchTimeoutException) instead.
        HostRegexTimeout.Install();
        // Before any script can assign `tmp=…` (on Windows that is TMP): the host's own scratch files stay put.
        try { PsBash.Core.HostTempPath.Capture(); }
        catch (PsBash.Core.NoTempFolderException ex)
        {
            // Nothing works without it (the socket's folder, the extracted module). Say so and end; a launcher says the same.
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        // $PWD for the interactive shell and a stateful session (which skip the launcher's per-call cwd preamble):
        // the script-visible shell form, C:/x (docs/specs/paths.md), not whatever the parent left in PWD.
        Environment.SetEnvironmentVariable("PWD", PsBash.Core.BashPath.ToShell(Environment.CurrentDirectory));
        // The shell starts: everything in the environment was inherited, so it is exported (ShellExports). A framed
        // launcher request resets this again with the launcher's own environment (SdkWorker.RunCommand).
        PsBash.Core.ShellExports.Reset();
        // `kill -SIG P` where P is another ps-bash shell's $$ (a host) reaches the command that host runs as a message,
        // never as an OS kill of the host (docs/specs/background-jobs.md §13). On Unix a real SIGUSR1/SIGUSR2 sent to
        // this host (`/bin/kill -USR1 $$`) is the same signal for the shell it runs; by default it ended the host.
        ShellSignalSender.Register();
        using var posixSignals = ShellSignalSender.CatchPosixSignals(PsBash.Core.ShellSignals.Deliver);
        var exitCode = await MainCoreAsync(args);
        HostLog.SetExitReason("main returned (server stopped)");
        UsableHome.Remove();
        // End the process explicitly. Returning from Main is not enough: the
        // process lives until its last FOREGROUND thread ends, and PowerShell
        // creates foreground PipelineThreads for runspaces that user commands
        // leave open — a background job (`&`) opens the psm1's runspace pool and
        // nothing closes it. The host has already drained, disposed its pool and
        // removed its sidecar by now, so those stray threads hold nothing worth
        // keeping; without this, an idled-out daemon lingered forever.
        Environment.Exit(exitCode);
        return exitCode;
    }

    /// <summary>True when Ctrl+C typed in the terminal has a process group to go to: this session has the terminal.</summary>
    private static bool HasControllingTerminal()
    {
        if (OperatingSystem.IsWindows()) return true; // the console the process is attached to
        try { using var tty = File.OpenHandle(PsBash.Core.DevicePath.Tty); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // ENXIO: none
    }

    private static async Task<int> MainCoreAsync(string[] args)
    {
        // Seed the process-scope execution policy before ANY runspace opens (the
        // warm pool opens several concurrently). Idempotent with SdkRunspace.Create.
        // The launcher also exports this so a spawned host inherits it at process
        // start; see docs/bugs/script-exit-code-lost-execution-policy-race.md.
        SdkRunspace.PinProcessExecutionPolicy();

        // Raise the thread-pool floor. The pool may have runspaces warming while
        // accepted connections and IPC output writer tasks are active; a too-small
        // starting pool can make the runtime slow-grow under bursty launchers. A
        // modest floor avoids the stall without committing the threads unless
        // they are used. (Worker pool create is on dedicated LongRunning threads,
        // so this is defense-in-depth.)
        {
            ThreadPool.GetMinThreads(out var minW, out var minIo);
            ThreadPool.SetMinThreads(Math.Max(minW, 16), Math.Max(minIo, 16));
        }

        // Detach inherited launcher stdio when spawned as a daemon. See
        // InheritedFdDetach for the rationale and the RC-5 macOS fix.
        InheritedFdDetach.DetachInheritedStdioIfRequested();
        // Byte-faithful console: escaped-byte markers (RawBytes) are written back as the single original
        // byte by Console.Write, and PowerShell decodes a native command's stdout with this encoding.
        RawConsole.Install();
        // Started on a pseudo-terminal of its own (PtySpawner): Ctrl+C typed there must have somewhere to go.
        if (args.Contains("--interactive") || args.Contains("--pty-probe"))
            PsBash.Core.Platform.TerminalIoctl.TakeControllingTerminal();
        // PTY-2 probe mode: spawned by PtySpawnTests to verify the host's
        // System.Console is wired to a real terminal when invoked through
        // PtySpawner. Writes a single marker line to stdout and exits 0.
        // No runspace, no IPC — just enough to assert IsInputRedirected /
        // IsOutputRedirected and observe the PSBASH_PTY_ATTACHED hand-off
        // env var. Intentionally runs BEFORE --interactive handling so a
        // misconfigured CI environment cannot accidentally enter the REPL.
        if (args.Contains("--pty-probe") || Environment.GetEnvironmentVariable("PSBASH_PTY_PROBE") == "1")
        {
            var ptyEnv = Environment.GetEnvironmentVariable("PSBASH_PTY_ATTACHED") ?? "<unset>";
            // Report the real state. (This used to assume "terminal" under ConPTY, which hid a spawner bug:
            // the child inherited the parent's redirected std handles and the REPL read EOF at once.)
            var inRedir = Console.IsInputRedirected;
            var outRedir = Console.IsOutputRedirected;
            Console.Out.WriteLine(
                $"PSBASH-PTY-PROBE: IsInputRedirected={inRedir} IsOutputRedirected={outRedir} PSBASH_PTY_ATTACHED={ptyEnv} ControllingTerminal={HasControllingTerminal()}");
            Console.Out.Flush();
            return 0;
        }

        // Said before a prompt is drawn or a command is read. The server answers each command with it (Connection).
        if ((args.Contains(TerminalCommand.Argument) || args.Contains("--interactive"))
            && PsBash.Cmdlets.ScriptPolicy.Refusal() is { } refusal)
        {
            Console.Error.WriteLine("ps-bash: " + refusal);
            return PsBash.Cmdlets.ScriptPolicy.RefusedExitCode;
        }

        // `ps-bash -c CMD` on a terminal whose CMD is a full-screen viewer (gtui, Show-Styled, …): the launcher spawns us
        // on its own stdio, as for the REPL, to run that one command and exit with its status (TerminalCommand).
        if (args.Contains(TerminalCommand.Argument))
            return await TerminalCommand.RunAsync(GetArgInt(args, "--launcher-pid"));

        // Interactive mode: host owns the tty; run the REPL directly. The
        // launcher (ps-bash with no -c) spawns us in this mode and waits.
        if (args.Contains("--interactive"))
        {
            var noProfile = args.Contains("--no-profile");
            int? iLauncherPid = GetArgInt(args, "--launcher-pid");

            var priorInteractive = Environment.GetEnvironmentVariable("PSBASH_INTERACTIVE");
            Environment.SetEnvironmentVariable("PSBASH_INTERACTIVE", "1");
            using var iCts = new CancellationTokenSource();
            // Raw cts.Cancel() would throw ObjectDisposedException if this
            // handler fires after iCts is disposed below (a late Ctrl-C
            // racing teardown); TryCancel swallows that race. The handler
            // must also be unsubscribed in the finally — Console.CancelKeyPress
            // is a static event, so a bare `+=` here would keep this closure
            // (and its disposed iCts) alive and reachable for the rest of the
            // process if anything else re-enters this code path.
            ConsoleCancelEventHandler iCancelHandler = (_, e) => { e.Cancel = true; iCts.TryCancel(); };
            Console.CancelKeyPress += iCancelHandler;
            // Ctrl+\ (SIGQUIT): an interactive bash ignores it (its foreground job still gets it). By default it ended
            // this host. On Windows it is CTRL_BREAK, which CancelKeyPress above already keeps from ending the host.
            using var iQuit = OperatingSystem.IsWindows()
                ? null
                : System.Runtime.InteropServices.PosixSignalRegistration.Create(
                    System.Runtime.InteropServices.PosixSignal.SIGQUIT, static ctx => ctx.Cancel = true);
            await using var iDeathWatcher = ParentDeathWatcher.TryCreate(iLauncherPid, iCts);

            // Startup type-ahead: build the SDK runspace (the slow part) on a background thread so the
            // REPL can draw its prompt and accept keystrokes while it warms up. RunAsync awaits this
            // task before executing each command; we own its disposal here.
            var interactiveWorkerTask = Task.Run(() => (IWorker)SdkWorker.Create());
            try
            {
                return await InteractiveShell.RunAsync(interactiveWorkerTask, noProfile, GetArg(args, "--rcfile"));
            }
            finally
            {
                Console.CancelKeyPress -= iCancelHandler;
                try
                {
                    var w = await interactiveWorkerTask;
                    if (w is IAsyncDisposable d) await d.DisposeAsync();
                }
                catch { /* runspace never came up, or already torn down */ }
                Environment.SetEnvironmentVariable("PSBASH_INTERACTIVE", priorInteractive);
            }
        }

        using var cts = new CancellationTokenSource();
        // Same TryCancel + unsubscribe discipline as the interactive branch
        // above (see the comment there): raw Cancel() can race disposal, and
        // the static event must not outlive this scope's cts.
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            HostLog.SetExitReason($"console {e.SpecialKey}");
            cts.TryCancel();
        };
        Console.CancelKeyPress += cancelHandler;
        try
        {
            return await RunNonInteractiveAsync(args, cts);
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static async Task<int> RunNonInteractiveAsync(string[] args, CancellationTokenSource cts)
    {
        UsableHome.Ensure(); // before the first runspace opens
        // Warm a pool of isolated runspaces in the background — runspace creation
        // is the slow part (~2-8 s) and the pool keeps spares hot so steady-state
        // command latency is near zero. The transport starts listening while the
        // first runspace warms so clients can connect immediately and queue work;
        // each connection checks out its own isolated worker (clean session per
        // command, concurrent across launchers). Sized from the environment
        // (PSBASH_POOL_WARM / PSBASH_POOL_MAX).
        // The shared daemon: a cancelled command that cannot be stopped poisons the host (it would
        // hold the execution lease forever) — exit so launchers respawn, instead of hanging every session.
        StuckCommandWatchdog.Enabled = true;

        // A durable named session (`ps-bash session start`) is stateful: one pinned runspace for the
        // session's life. Consume the switch so the commands this host runs (and any ps-bash they start)
        // do not inherit it. No spare runspaces are warmed — the pinned worker is the only one it uses.
        var stateful = Environment.GetEnvironmentVariable(IpcTransportFactory.StatefulEnvVar) == "1";
        Environment.SetEnvironmentVariable(IpcTransportFactory.StatefulEnvVar, null);
        SdkWorker.StatefulSession = stateful;
        if (!stateful) HostFolders.Keep(); // every runspace opens with these, not with a caller's
        // A spill slot (endpoint -x{k}) serves bursts of parallel or nested commands and runs one at a time: one warm
        // runspace, not two (its launcher passes --idle-secs=60, HostIdleWindow.NestedHostArgument).
        bool slotHost = IsSlotHost(args);
        StartupTrace.Mark("pool-create");
        // Beside the first runspace's template: the script engine's one-time start (EnginePrimer).
        EnginePrimer.Start();
        await using var pool = WorkerPool.FromEnvironment(warmOverride: stateful ? 0 : null,
            defaultWarm: slotHost ? WorkerPool.SlotHostWarm : 2);
        if (StartupTrace.Enabled) _ = pool.WhenFirstWarm.ContinueWith(static _ => StartupTrace.Mark("pool-ready"), TaskScheduler.Default);

        // Janitor: reap endpoint sockets / sidecars / spawn locks left behind by
        // hosts and launchers that were killed before they could clean up. Only
        // artifacts whose owning process is provably gone are removed, so this
        // can never disturb a live daemon. One cheap flat-dir scan per launch,
        // off the hot path; best-effort (never throws).
        try { StaleArtifactReaper.Reap(); } catch { /* never block startup on cleanup */ }
        try
        {
            StaleArtifactReaper.ReapOldEmptyDirectories(
                Path.Combine(PsBash.Core.HostTempPath.Get(), "ps-bash", "proc-sub"), TimeSpan.FromDays(10));
        }
        catch { /* never block startup on cleanup */ }

        var (transport, scheme, endpoint) = CreateTransport(args);
        HostLog.SetEndpoint(scheme, endpoint);
        // A bash pattern the time-boxed regex engine gave up on (it counted as no match) is worth a line.
        PsBash.Core.Parser.BashPattern.Diagnostic = HostLog.Write;
        HostLog.Write($"start launcher-pid={GetNonInteractiveLauncherPid(args)?.ToString() ?? "-"} exe={Environment.ProcessPath}");

        // Whatever cancels the host (idle timeout, session gone, launcher gone, Ctrl-C), the process then ends.
        ShutdownBackstop.Arm(cts.Token, ShutdownBackstop.Deadline);

        var idleTimeout = IdleShutdown.TimeoutFor(args);
        using var idle = new IdleShutdown(cts, idleTimeout);

        int? launcherPid = GetNonInteractiveLauncherPid(args);
        await using var deathWatcher = ParentDeathWatcher.TryCreate(launcherPid, cts);
        // A daemon keyed by a session anchor exits soon after that session is gone (GH #7).
        await using var anchorWatcher = SessionAnchorWatcher.TryCreate(GetSessionAnchor(args), idle, cts);

        await using var server = new HostServer(transport, pool, idle, stateful);
        server.WarmSessionWorker();

        var serverTask = server.RunAsync(cts.Token);
        // Observe serverTask alongside WhenListening: if ListenAsync faults (a
        // stale-socket bind TOCTOU or endpoint-replace race), _ready is never
        // completed and a bare `await WhenListening` would hang forever as a
        // zombie. WaitUntilListeningAsync rethrows the bind fault instead.
        bool listening;
        try { listening = await server.WaitUntilListeningAsync(serverTask); }
        catch (EndpointInUseException)
        {
            // Lost a start race: another live host serves this endpoint, and the launcher reaches that one. Exiting
            // is the outcome, not a crash (an unhandled bind fault was a FATAL host-log entry and a .NET crash event).
            HostLog.Write("exit: endpoint already served by another host");
            return 0;
        }
        StartupTrace.Mark("listening");
        if (!listening)
        {
            // Defensive: RunAsync returned before binding without faulting —
            // nothing was served, so exit cleanly. A real bind fault or a
            // pre-bind cancellation would have thrown out of the call above
            // instead of returning false.
            return 0;
        }
        // Sidecar must be written AFTER bind succeeds — otherwise a launcher
        // racing with us would read metadata for a process that hasn't yet
        // claimed the endpoint. Per docs/specs/host-lifecycle-contract.md.
        // Defense in depth: HostMetadata.Write is already best-effort, but the
        // host has bound and is about to serve — nothing about advisory
        // ownership metadata is worth crashing a live host over. But without the file no launcher, `host list` or
        // `kill` can name this process, so the log says why it is missing.
        string? metadataError;
        try { HostMetadataFor(scheme, endpoint, stateful, GetSessionAnchor(args)).Write(scheme, endpoint, out metadataError); }
        catch (Exception ex) { metadataError = $"{ex.GetType().Name}: {ex.Message}"; }
        if (metadataError is not null) HostLog.Write($"host metadata not written, serving without it: {metadataError}");
        // This host is up. Its launcher may have been killed and cannot say so (PendingHostSpawn).
        PendingHostSpawn.Clear(endpoint, ProcessIdentity.Of(Environment.ProcessId));
        try { await serverTask; }
        finally { HostMetadata.Remove(scheme, endpoint); }

        return 0;
    }

    /// <summary>
    /// This host's sidecar. It records the session the host lives for, so a launcher nested in one of its commands
    /// anchors a host it spawns on that session rather than on this host (IpcTransportFactory.EnclosingHostAnchor).
    /// </summary>
    internal static HostMetadata HostMetadataFor(string scheme, string endpoint, bool stateful, ProcessIdentity? sessionAnchor)
        => new HostMetadata(
            Pid: Environment.ProcessId,
            ExecutablePath: Environment.ProcessPath ?? "<unknown>",
            ProtocolVersion: HostProtocol.ProtocolVersion,
            // Record the version-plus-binary-stamp identity so a launcher whose
            // host binary was rebuilt (same <Version>, new code) detects this
            // daemon as obsolete and replaces it instead of reusing stale code.
            BuildIdentity: HostProtocol.BuildIdentityFor(Environment.ProcessPath),
            TransportScheme: scheme,
            Endpoint: endpoint,
            StartedAt: DateTimeOffset.UtcNow,
            Owner: Environment.UserName,
            Stateful: stateful,
            SessionAnchor: sessionAnchor?.ToArgumentValue());

    private static (IIpcTransport Transport, string Scheme, string Endpoint) CreateTransport(string[] args)
    {
        // Scheme-specific overrides (used by tests) take precedence and bypass
        // the factory entirely so they cannot be shadowed by env vars.
        var socketPath = GetArg(args, "--socket");
        if (socketPath != null) return (new UnixSocketTransport(socketPath), "unix", socketPath);

        // --ipc-endpoint <scheme:endpoint> is the public/agent-facing override:
        // tests, WSL bash drivers, or anyone who needs an isolated host can
        // pass it on both the host and the launcher (via PSBASH_IPC_ENDPOINT)
        // to bind the same address. Falls through to the canonical endpoint
        // when absent.
        var ipcEndpoint = GetArg(args, "--ipc-endpoint");
        var (scheme, endpoint) = IpcTransportFactory.ResolveEndpoint(ipcEndpoint);
        return (IpcTransportFactory.CreateDefault(ipcEndpoint), scheme, endpoint);
    }

    internal static bool IsSlotHost(string[] args)
    {
        var endpoint = GetArg(args, "--socket") ?? GetArg(args, "--ipc-endpoint");
        try { endpoint ??= IpcTransportFactory.ResolveEndpoint(null).Endpoint; }
        catch (Exception) { return false; }
        return IpcTransportFactory.IsSlotEndpoint(endpoint);
    }

    // Accepts both `--name value` (two-token) and `--name=value` (single-token,
    // equals form). The actual launcher (src/PsBash.Shell/Program.cs) emits the
    // equals form for --launcher-pid, so the two-token-only variant silently
    // disarmed the parent-death watcher in production. See task Zjvk1UwhQiHG.
    private static string? GetArg(string[] args, string name)
    {
        var prefix = name + "=";
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i] == name && i + 1 < args.Length) return args[i + 1];
            if (args[i].StartsWith(prefix, StringComparison.Ordinal))
                return args[i].Substring(prefix.Length);
        }
        return null;
    }

    private static int? GetArgInt(string[] args, string name)
    {
        var val = GetArg(args, name);
        return int.TryParse(val, out var n) ? n : null;
    }

    internal static ProcessIdentity? GetSessionAnchor(string[] args)
        => ProcessIdentity.TryParse(GetArg(args, ProcessIdentity.SessionAnchorArg), out var anchor) ? anchor : null;

    internal static int? GetNonInteractiveLauncherPid(string[] args)
    {
        var launcherPid = GetArgInt(args, "--launcher-pid");
        if (launcherPid is not null) return launcherPid;

        var envValue = Environment.GetEnvironmentVariable("PSBASH_HOST_PARENT_PID");
        return int.TryParse(envValue, out var envPid) ? envPid : null;
    }
}
