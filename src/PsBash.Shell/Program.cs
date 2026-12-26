using System.Text;
using System.Reflection;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Compaction;
using PsBash.Core.Transpiler;
using PsBash.Shell;
using PsBash.Shell.Pty;

const long MaxCommandInputChars = 16 * 1024 * 1024;

// Host-spawn trampoline (Windows): start the host and exit, so a tree-kill of the launcher that asked for it
// cannot reach the shared host (WindowsHostSpawn.DetachTrampoline). Before anything else: no job, no console setup.
if (OperatingSystem.IsWindows())
{
    if (args.Length > 0 && args[0] == PsBash.Core.Runtime.Ipc.WindowsHostSpawn.TrampolineFlag)
        return PsBash.Core.Runtime.Ipc.WindowsHostSpawn.RunTrampoline(args.AsSpan(1));
    PsBash.Core.Runtime.Ipc.WindowsHostSpawn.DetachTrampoline = Environment.ProcessPath;
}

// A setting that names a relative file or folder means the one it names here, for the host and nested shells too.
SettingsPaths.MakeAbsolute();

// Reliability watchdog: on Windows, attach the current process to a Job Object
// with KILL_ON_JOB_CLOSE so the SDK host (and any other descendants) die
// atomically with ps-bash itself. This is a no-op on Linux/macOS where the
// shell's process group + SIGHUP already handles this.
JobObjectWatchdog.AttachCurrentProcess();

// Emit non-ASCII output as UTF-8 regardless of the inherited console code page
// (Dart z0GXccJmhX2H) — must run before any Console.Write. Harmless to the PTY
// path, which pumps raw bytes via Console.OpenStandardOutput() (unaffected by
// Console.OutputEncoding).
ConsoleEncoding.EnsureUtf8Output();

// Pin the process-scope execution policy before any host is spawned. The host
// is a separate process, so the value must be in the environment at Process.Start
// time for it to inherit; setting it inside the host (Program.cs, host side) is
// too late because SMA snapshots the policy when the host process starts. The
// per-invocation AND daemon hosts both inherit this launcher environment.
// Without it, the host's concurrently-warmed runspaces race SMA's process-global
// policy init, and a loser resolves to Restricted — so a dot-sourced .ps1 (the
// script-file mode) silently fails to load and the host reports exit 0 for a
// script that calls `exit 42`. See docs/bugs/script-exit-code-lost-execution-policy-race.md.
Environment.SetEnvironmentVariable("PSExecutionPolicyPreference", "Bypass");

var debug = Environment.GetEnvironmentVariable("PSBASH_DEBUG") == "1";

// Diagnostic: when PSBASH_TRACE=<path> is set, append a line per invocation
// recording argv (and stdin redirect state) so we can see exactly how a parent
// process — e.g. the Claude Code Bash tool — is invoking us. No behavior change.
var tracePath = Environment.GetEnvironmentVariable("PSBASH_TRACE");
if (!string.IsNullOrEmpty(tracePath))
{
    try
    {
        var quoted = string.Join(' ', args.Select(a =>
            a.Contains(' ') || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));
        var line = $"{DateTime.Now:O} pid={Environment.ProcessId} stdinRedir={Console.IsInputRedirected} argc={args.Length} argv=[{quoted}]";
        File.AppendAllText(tracePath, line + Environment.NewLine);
    }
    catch (Exception ex) { Console.Error.WriteLine($"[ps-bash] trace write failed: {ex.Message}"); }
}

if (HostCommands.IsHostCommand(args))
{
    if (HasNoTempFolder()) return 1;
    // No usable socket directory (unwritable, insecure, too long): the reason in one line, not a stack trace.
    try { return await HostCommands.RunAsync(args); }
    catch (HostUnavailableException ex)
    {
        Console.Error.WriteLine($"ps-bash: {ex.Message}");
        return 125;
    }
    catch (IOException ex)
    {
        Console.Error.WriteLine($"ps-bash: {ex.Message}");
        return 1;
    }
}

if (SessionCommands.IsSessionCommand(args))
{
    if (HasNoTempFolder()) return 1;
    return await HostFailureGuard.RunAsync(() => SessionCommands.RunAsync(args));
}

// An argument with an invalid byte keeps it (`bash -c 'printf %s "$1"' _ $'\xff'`): .NET decoded it to U+FFFD (LaunchBytes).
var shellArgs = ShellArgs.Parse(PsBash.Core.Platform.LaunchBytes.Arguments(args));
if (shellArgs.Error is not null)
{
    Console.Error.WriteLine($"ps-bash: {shellArgs.Error}");
    return 2;
}
// An exported SHELLOPTS (`export SHELLOPTS; set -x; bash -c ...`) turns its options on in this shell, as in bash.
shellArgs = shellArgs.WithInheritedShellOpts(Environment.GetEnvironmentVariable("SHELLOPTS"));

// `bash -n` (noexec): parse the -c string / script / stdin and run nothing. A syntax error is status 2, otherwise 0.
// Parse only: a construct ps-bash cannot emit is not a syntax error. An interactive shell ignores -n, as in bash.
if (shellArgs.NoExec && !shellArgs.Interactive)
{
    string? text = shellArgs.Command;
    if (text is null && shellArgs.ScriptPath is not null)
    {
        if (ScriptFile.CheckOpenable(shellArgs.ScriptPath) is { } noexecOpen)
        {
            Console.Error.WriteLine(noexecOpen.Message);
            return noexecOpen.Status;
        }
        try
        {
            text = await File.ReadAllTextAsync(shellArgs.ScriptPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var failure = ScriptFile.ReadFailure(shellArgs.ScriptPath, ex);
            Console.Error.WriteLine(failure.Message);
            return failure.Status;
        }
    }
    if (text is null && Console.IsInputRedirected) text = await Console.In.ReadToEndAsync();
    if (text is null) return 0;
    try
    {
        BashParser.Parse(text);
        return 0;
    }
    catch (ParseException ex)
    {
        Console.Error.WriteLine($"ps-bash: parse error: {ex.Message}");
        return 2;
    }
}

// Informational flags short-circuit before any host/IPC work. Without this,
// `ps-bash --version` parsed to an empty ShellArgs and fell through to the
// interactive/stdin branch, which blocks forever when no tty is attached
// (a tooling probe of `--version` would hang the caller).
if (shellArgs.ShowVersion)
{
    Console.WriteLine($"ps-bash, version {ResolveLauncherVersion()}");
    Console.WriteLine("Bash-to-PowerShell transpiler");
    return 0;
}
if (shellArgs.ShowHelp)
{
    Console.WriteLine("Usage: ps-bash [options] [script-file [args...]]");
    Console.WriteLine();
    Console.WriteLine("Options:");
    Console.WriteLine("  -c COMMAND        Run COMMAND (a bash string) and exit.");
    Console.WriteLine("  -i                Force interactive mode.");
    Console.WriteLine("  -l, --login       Run as a login shell (load profile).");
    Console.WriteLine("  -s                Read commands from standard input.");
    Console.WriteLine("  --noprofile,");
    Console.WriteLine("  --norc            Do not load any profile/rc file.");
    Console.WriteLine("  --unix-paths,");
    Console.WriteLine("  --windows-paths   Force unix- or windows-style path translation.");
    Console.WriteLine("  --timeout VALUE   Per-command idle timeout in seconds (default: none —");
    Console.WriteLine("                    unbounded, matching core bash). Resets on each line of");
    Console.WriteLine("                    output, so a command that keeps producing output is");
    Console.WriteLine("                    never killed for being slow. Use 'none' (or 0) to keep");
    Console.WriteLine("                    it disabled; set a positive number to bound idle runs.");
    Console.WriteLine("  --compact-output  Enable opt-in compact output mode for agent contexts.");
    Console.WriteLine("                    Equivalent env: PSBASH_COMPACT_OUTPUT=1.");
    Console.WriteLine("  --no-compact-output");
    Console.WriteLine("                    Disable compact output even when the env var is set.");
    Console.WriteLine("  --verbose         Report compact-filter override fallbacks.");
    Console.WriteLine("  --version, -V     Print the ps-bash version and exit.");
    Console.WriteLine("  --help            Print this help and exit.");
    return 0;
}

if (HasNoTempFolder()) return 1;

// Path mode: explicit --unix-paths / --windows-paths flag wins; otherwise
// fall back to PSBASH_UNIX_PATHS env var; otherwise default to Windows-native
// paths (no MSYS translation). Propagate the resolved choice as an env var
// so PsEmitter (in PsBash.Core, no direct Shell dependency) can read it.
bool unixPaths = shellArgs.UnixPaths
    ?? Environment.GetEnvironmentVariable("PSBASH_UNIX_PATHS") is "1" or "true";
Environment.SetEnvironmentVariable("PSBASH_UNIX_PATHS", unixPaths ? "1" : "0");

// --timeout <value> sets the per-command idle timeout for this invocation by
// forwarding to PSBASH_TIMEOUT (the single knob IpcWorker reads): seconds, or
// none/0/off/infinite to disable. An explicit flag wins over an inherited env
// var so a caller can override the ambient default per-command.
if (shellArgs.Timeout is { Length: > 0 } timeoutValue)
    Environment.SetEnvironmentVariable("PSBASH_TIMEOUT", timeoutValue);

// Compact output is opt-in. The CLI flag wins over the environment; otherwise
// PSBASH_COMPACT_OUTPUT can enable the same mode for callers that cannot add a
// launcher flag. The resolved value is normalized into the environment so the
// host/output layers can read one stable switch in later pipeline stages.
bool compactOutput = shellArgs.CompactOutput ?? EnvFlags.IsTruthy("PSBASH_COMPACT_OUTPUT");
Environment.SetEnvironmentVariable("PSBASH_COMPACT_OUTPUT", compactOutput ? "1" : "0");

// All non-interactive execution (-c, stdin pipe, script file) goes through
// ps-bash-host over IPC. Default lifetime is Lifetime.Daemon: a single shared
// per-session host is spawned once (single-flighted via HostSpawnLock) and reused by
// every subsequent launcher in the same session, so a -c invocation pays the ~3 s
// runspace cold-start only on the first call — critical when an embedding parent
// (e.g. the Claude Code Bash tool) issues many commands. Per-session (not per-user)
// so independent shells/agents get their own daemon and don't contend on one host
// (see IpcTransportFactory.ResolveEndpoint). The daemon host gives each connection its OWN
// isolated runspace from a warm pool (see WorkerPool), so reuse is fast WITHOUT
// leaking session state between commands, and concurrent launchers run in parallel.
//
// Escape hatch: set PSBASH_PER_INVOCATION=1 to force the old private-host-per-call
// model (Lifetime.PerInvocation) — a fresh host process per invocation, killed on
// dispose. Used by callers that need a hard process boundary per command.
//
// Interactive mode does not use this factory: it spawns ps-bash-host --interactive
// directly so the host inherits the real tty. If the host binary is missing or
// fails to start, the invocation exits non-zero with the underlying error.
var hostLifetime = EnvFlags.IsTruthy("PSBASH_PER_INVOCATION")
    ? Lifetime.PerInvocation
    : Lifetime.Daemon;
Func<Task<IWorker>> workerFactory = async () =>
{
    var hostBinary = ResolveHostBinary()
        ?? throw new HostUnavailableException(
            "ps-bash-host binary not found. Set PSBASH_HOST=<path> or install alongside ps-bash.");

    if (hostLifetime == Lifetime.Daemon) StartupWarnings.ShowOnce(Console.Error);
    return await IpcWorker.StartAsync(hostBinary, lifetime: hostLifetime).ConfigureAwait(false);
};

// M3: file-arg mode — ps-bash script.sh [arg1 arg2 ...]
// Check before stdin detection: a script path argument takes priority over
// stdin redirection so `ps-bash script.sh < /dev/null` does not enter stdin mode.
if (shellArgs.ScriptPath is not null)
{
    if (ScriptFile.CheckOpenable(shellArgs.ScriptPath) is { } scriptOpen)
    {
        Console.Error.WriteLine(scriptOpen.Message);
        return scriptOpen.Status;
    }

    if (shellArgs.ScriptPath.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
    {
        if (compactOutput)
            Environment.SetEnvironmentVariable("PSBASH_COMPACT_COMMAND", $"{shellArgs.ScriptPath} {string.Join(' ', shellArgs.ScriptArgs)}");
        var ps1Preamble = BuildPositionalPreamble(shellArgs.ScriptPath, shellArgs.ScriptArgs);
        var escapedPath = PsBash.Core.Parser.PsBuild.EscapeForSingleQuote(ScriptFile.Ps1DotSourcePath(shellArgs.ScriptPath));
        return await HostFailureGuard.RunAsync(async () =>
        {
            await using IWorker ps1Worker = await workerFactory();
            return await ps1Worker.ExecuteAsync(
                BuildInvocationCwdPreamble() + ps1Preamble + ". '" + escapedPath + "'",
                environment: CaptureLauncherEnvironment());
        });
    }

    // .sh execution: read, transpile, build positional preamble, execute.
    string scriptContent;
    try
    {
        scriptContent = await ReadFileTextBoundedAsync(
            shellArgs.ScriptPath,
            MaxCommandInputChars,
            "script exceeds the maximum supported command input size.").ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        var failure = ScriptFile.ReadFailure(shellArgs.ScriptPath, ex);
        Console.Error.WriteLine(failure.Message);
        return failure.Status;
    }

    if (ScriptFile.LooksBinary(scriptContent))
    {
        Console.Error.WriteLine($"ps-bash: {shellArgs.ScriptPath}: cannot execute binary file");
        return 126;
    }

    // `bash -x -v s.sh` / `bash -e s.sh`: the command-line options apply to the script.
    scriptContent = ShellArgs.WithPrelude(shellArgs.Prelude, scriptContent);

    // Reach the host while the script transpiles (see the -c path below).
    var scriptWorkerTask = Task.Run(workerFactory);
    string? pwshScriptCommand;
    bool scriptForwardsStdin = false;
    try
    {
        // Redirected stdin is the script's stdin, as for -c (`echo x | bash s.sh`, `bash s.sh < in`): the script
        // is emitted as one stdin scope when something in it can read stdin (null otherwise: nothing forwarded).
        if (Console.IsInputRedirected && !EnvFlags.IsTruthy("PSBASH_NO_STDIN_FORWARD")
            && BashTranspiler.TranspileWithLauncherStdin(scriptContent) is { } scopedScript)
        {
            pwshScriptCommand = scopedScript;
            scriptForwardsStdin = true;
        }
        // Script files are stable across runs — cache the transpile on disk (keyed by content
        // hash + build + path mode) so re-running the same script skips parse+emit.
        else try { pwshScriptCommand = TranspileCache.GetOrTranspileFile(scriptContent); }
        catch (ParseException prefixEx) when (BashTranspiler.RunnablePrefix(scriptContent, prefixEx) is { } recovered)
        {
            // A syntax error on a later line: run the complete commands above it first, as bash does.
            pwshScriptCommand = TranspileCache.GetOrTranspileFile(recovered);
        }
    }
    catch (ParseException ex)
    {
        Console.Error.WriteLine($"ps-bash: parse error: {ex.Message}");
        return 2;
    }

    if (compactOutput)
        Environment.SetEnvironmentVariable("PSBASH_COMPACT_COMMAND", $"{shellArgs.ScriptPath} {string.Join(' ', shellArgs.ScriptArgs)}");
    var preamble = BuildPositionalPreamble(shellArgs.ScriptPath, shellArgs.ScriptArgs);
    return await HostFailureGuard.RunAsync(async () =>
    {
        await using IWorker scriptWorker = await scriptWorkerTask;
        if (scriptForwardsStdin && scriptWorker is IpcWorker scriptIpc)
            scriptIpc.LauncherStdin = Console.OpenStandardInput();
        // As for -c below: a real SIGUSR1/SIGUSR2 to `ps-bash script.sh` is the script's (trap or 128+N), not the end of
        // the launcher by default action while its script runs on in the host.
        using var scriptSignals = scriptWorker is IpcWorker scriptSignalWorker
            ? PsBash.Core.Runtime.Ipc.ShellSignalSender.CatchPosixSignals(
                sig => PsBash.Core.Runtime.Ipc.ShellSignalSender.SendToEndpoint(scriptSignalWorker.Endpoint, sig))
            : null;
        return await scriptWorker.ExecuteAsync(
            BuildInvocationCwdPreamble() + preamble + pwshScriptCommand,
            environment: CaptureLauncherEnvironment());
    });
}

// Auto-detect piped stdin: if no command given and stdin is redirected, try reading it.
// The script runs as a command string, but it is not `bash -c` (stdinScript): $- has s, not c; an expansion error
// drops the rest of its line as in a script file; a function defined there is BASH_SOURCE `main`.
bool stdinScript = false;
if (shellArgs.ReadFromStdin || (!shellArgs.Interactive && shellArgs.Command is null && Console.IsInputRedirected))
{
    string stdinCommand;
    try
    {
        // A piped script is read as BYTES (escaped-byte decoding, see RawBytes) so a script holding a
        // non-UTF-8 byte in a string passes it through; a BOM is not part of the script.
        TextReader stdinReader = Console.IsInputRedirected
            ? new StreamReader(Console.OpenStandardInput(), PsBash.Core.RawBytes.Encoding, detectEncodingFromByteOrderMarks: false)
            : Console.In;
        stdinCommand = (await ReadTextBoundedAsync(
            stdinReader,
            MaxCommandInputChars,
            "stdin command input exceeds the maximum supported size.").ConfigureAwait(false)).TrimStart('﻿');
    }
    catch (IOException ex)
    {
        Console.Error.WriteLine($"ps-bash: {ex.Message}");
        return 2;
    }

    if (string.IsNullOrEmpty(stdinCommand) && Console.IsInputRedirected)
    {
        // Parent closed the pipe without sending a command. Exit cleanly
        // rather than falling through to the interactive shell (which would
        // hang forever with no tty). Matches bash behavior: `bash < /dev/null`
        // exits 0 immediately.
        return 0;
    }
    if (!string.IsNullOrWhiteSpace(stdinCommand))
    {
        shellArgs = shellArgs with { Command = stdinCommand };
        stdinScript = true;
    }
}

// `echo cmds | bash -i`: an interactive shell reading its commands from the pipe (PipedInteractive). The REPL is
// for a terminal; PSBASH_INTERACTIVE_REPL=1 keeps it for piped input too (test harnesses drive it line by line).
// The replay runs as a command string, but it is not `bash -c`: $- has no c (pipedInteractive).
bool pipedInteractive = false;
if (shellArgs.Interactive && shellArgs.Command is null && shellArgs.ScriptPath is null && Console.IsInputRedirected
    && !EnvFlags.IsTruthy("PSBASH_INTERACTIVE_REPL"))
{
    string piped;
    try
    {
        var reader = new StreamReader(Console.OpenStandardInput(), PsBash.Core.RawBytes.Encoding, detectEncodingFromByteOrderMarks: false);
        piped = (await ReadTextBoundedAsync(reader, MaxCommandInputChars,
            "stdin command input exceeds the maximum supported size.").ConfigureAwait(false)).TrimStart('﻿');
    }
    catch (IOException ex)
    {
        Console.Error.WriteLine($"ps-bash: {ex.Message}");
        return 2;
    }
    var inheritedHistFile = Environment.GetEnvironmentVariable("HISTFILE");
    var defaultHistFile = ShellArgs.DefaultHistFile(true, null,
        HistoryHome());
    shellArgs = shellArgs with
    {
        Command = PipedInteractive.BuildScript(piped, loadHistory: !string.IsNullOrEmpty(inheritedHistFile),
            noSaveFile: string.IsNullOrEmpty(inheritedHistFile) ? defaultHistFile : null, rcFile: shellArgs.RcFile),
    };
    pipedInteractive = true;
}

// `bash -i -c 'cmd'` runs cmd and exits; -i alone (no -c string) opens the prompt.
if (shellArgs.Command is null)
{
    // Started on a pseudo-terminal of its own: take it as controlling terminal, so Ctrl+C reaches the host we start.
    PsBash.Core.Platform.TerminalIoctl.TakeControllingTerminal();
    // Interactive mode: spawn ps-bash-host --interactive so the host inherits
    // the real tty (Console.Clear / WindowWidth / VT all work against the
    // terminal). No fallback: if the host binary is missing, exit non-zero.
    var hostBinary = ResolveHostBinary();
    if (hostBinary is null)
    {
        Console.Error.WriteLine(
            "ps-bash: ps-bash-host binary not found. Set PSBASH_HOST=<path> or install alongside ps-bash.");
        return 127;
    }

    // PTY-2 / PTY-3 path: when PSBASH_PTY=1 (still opt-in), allocate a real
    // pseudo-terminal in the launcher and attach its slave to the host as
    // stdin/stdout/stderr via PtySpawner. The launcher then pumps bytes
    // between its own stdio (in raw mode, per PTY-3) and the PTY master.
    // Gated on the env var so the legacy inherited-stdio path remains the
    // default; pre-Win10-1809 platforms fall back automatically via the
    // PlatformNotSupportedException catch below. Signal forwarding
    // (SIGWINCH, Ctrl-C explicit injection) is intentionally deferred.
    //
    // PTY-12 non-tty fallback: if the launcher's own stdin is redirected
    // (CI log capture, a GUI process piping into ps-bash, `ps-bash < /dev/null`)
    // there are no keystrokes to pump and no terminal signals to forward, so
    // PtyLaunchPolicy declines the PTY path even when PSBASH_PTY=1 is set. The
    // launcher then behaves exactly like the legacy pipe-based interactive
    // harness below.
    var ptyOptIn = Environment.GetEnvironmentVariable("PSBASH_PTY") is "1" or "true";
    if (PtyLaunchPolicy.ShouldUsePty(ptyOptIn, Console.IsInputRedirected))
    {
        try
        {
            return await RunHostUnderPtyAsync(hostBinary, shellArgs);
        }
        catch (PlatformNotSupportedException ex)
        {
            // PTY-3 Windows-legacy fallback: ConPtyAdapter throws
            // PlatformNotSupportedException on pre-Win10-1809 (build < 17763),
            // and PtyAllocator throws it on unrecognized platforms. Fall back
            // to the legacy inherited-stdio path with a warning so the user
            // can still run the shell, just without TUI passthrough.
            Console.Error.WriteLine(
                $"ps-bash: PSBASH_PTY=1 requested but the platform does not support a pseudo-terminal ({ex.Message}). " +
                "Falling back to inherited-stdio mode (TUI apps will be line-buffered).");
        }
    }

    var psi = new System.Diagnostics.ProcessStartInfo(hostBinary)
    {
        UseShellExecute = false,
        // No stdio redirection — host inherits the real tty.
    };
    psi.ArgumentList.Add("--interactive");
    psi.ArgumentList.Add($"--launcher-pid={Environment.ProcessId}");
    foreach (var flag in shellArgs.InteractiveHostFlags()) psi.ArgumentList.Add(flag);

    // Ctrl+C / Ctrl+\ are the host's (it interrupts its command); the waiting launcher must not die of them.
    using var waitSignals = ForegroundWaitSignals.Install();
    using var hostProc = System.Diagnostics.Process.Start(psi);
    if (hostProc is null)
    {
        // Process.Start returns null when no new process was started; the old `!`
        // turned that into an NRE on the next line. Fail with a clear diagnostic.
        await Console.Error.WriteLineAsync($"ps-bash: failed to start host process '{hostBinary}'.");
        return 1;
    }
    await hostProc.WaitForExitAsync();
    return hostProc.ExitCode;
}

// For the -c (non-interactive) path, start a parent-death watcher so we never
// become an orphan if the launching process (testhost, Claude Code, CI runner)
// crashes or is force-killed. The Job Object above handles "kill our children
// when we die"; this handles "kill us when our parent dies."
var parentPid = JobObjectWatchdog.GetCurrentParentProcessId();
JobObjectWatchdog.StartParentDeathWatcher(parentPid);

// Parity with interactive shell: expand aliases before transpile. In -c mode
// Aliases is empty (profile loading only happens in the interactive REPL), so
// this is a no-op early-return today — but it means every -c invocation
// follows the same ExpandAliases → Transpile → worker.ExecuteAsync sequence
// as the interactive loop, so future alias wiring stays unified.
var bashCommand = shellArgs.Command;
if (shellArgs.Prelude is { Length: > 0 } prelude)
    bashCommand = prelude + "; " + bashCommand;
if (compactOutput)
    Environment.SetEnvironmentVariable("PSBASH_COMPACT_COMMAND", bashCommand);

// A parsed chain may select a compact presentation without replacing the command
// itself. Keep this opaque route separate so headers and failure tees retain the
// exact user input. Raw PowerShell and non-compact runs never receive a route.
Environment.SetEnvironmentVariable("PSBASH_COMPACT_ROUTE", null);
if (compactOutput && !shellArgs.RawPowerShell)
{
    try
    {
        if (BashParser.Parse(bashCommand) is Command.AndOrList chain &&
            CompactCommandChain.TryClassify(chain, out var compactChain))
            Environment.SetEnvironmentVariable("PSBASH_COMPACT_ROUTE", compactChain!.RouteKey);
    }
    catch (ParseException)
    {
        // The normal transpilation path below owns parse diagnostics and fallback.
    }
}

// Command-aware compact filters may provide a reduced argv. Apply it before bash
// transpilation while retaining the user's command as the digest label.
if (compactOutput && !shellArgs.RawPowerShell)
{
    bashCommand = CompactOverridePolicy.Rewrite(
        bashCommand, FilterLibrary.ResolveActive(), out var overrideSkipReason);
    if (overrideSkipReason is not null && shellArgs.Verbose)
        Console.Error.WriteLine($"[ps-bash] compact filter override skipped: {overrideSkipReason}");
}

// `bash -i -c 'cmd'` is an interactive shell: it has a history file (`${HISTFILE:+yes}` is yes); `bash -c` has none.
if (ShellArgs.DefaultHistFile(shellArgs.Interactive && shellArgs.Command is not null,
        Environment.GetEnvironmentVariable("HISTFILE"),
        HistoryHome()) is { } histFile)
    Environment.SetEnvironmentVariable("HISTFILE", histFile);
// An interactive shell also has its default prompts (bash: PS1='\s-\v\$ ', PS2='> ') unless they are inherited.
if (shellArgs.Interactive && shellArgs.Command is not null)
{
    if (Environment.GetEnvironmentVariable("PS1") is null) Environment.SetEnvironmentVariable("PS1", ShellArgs.DefaultPs1);
    if (Environment.GetEnvironmentVariable("PS2") is null) Environment.SetEnvironmentVariable("PS2", "> ");
}

// A full-screen viewer (gtui, Show-Styled, …) on a real terminal runs in a host on this launcher's own stdio, not in
// the daemon whose stdio is pipes (TerminalCommandProtocol; DEMOS.md R12). Not for a session, compact output or --ps.
string? terminalHost = !shellArgs.RawPowerShell && !compactOutput && !pipedInteractive
    && !Console.IsInputRedirected && !Console.IsOutputRedirected
    && !SessionCommands.IsStatefulSessionActive()
    && PsBash.Core.Runtime.TerminalCommandProtocol.MayRunViewer(bashCommand)
    ? ResolveHostBinary()
    : null;
// Reach the host while the command transpiles: endpoint resolution, the warm-host check and a cold spawn do not
// depend on the transpiled text (a nested `bash -c` paid them one after the other). Awaited inside HostFailureGuard
// below, so a host failure still surfaces there; a parse error exits without waiting for it.
Task<IWorker>? earlyWorker = terminalHost is null ? Task.Run(workerFactory) : null;

string? pwshCommand;
bool forwardStdin = false;
if (shellArgs.RawPowerShell)
{
    // PTY-9 follow-on: `--ps` passthrough — forward the command body to the
    // host runspace as-is, bypassing the bash transpiler. This is the
    // in-band entry point for raw PowerShell probe scripts (e.g.
    // `[Console]::ReadKey($true)`) that have no bash equivalent. Parse
    // errors surface from the host runspace, same as any other PowerShell
    // invocation.
    pwshCommand = bashCommand;
}
else
{
    try
    {
        // Redirected stdin is the command's stdin (bash: `printf 'b\na\n' | bash -c sort`). Emit the script as
        // one stdin scope only when something in it can read stdin; otherwise the plain text is used and
        // nothing is forwarded, so a command that ignores stdin neither reads nor blocks on it.
        var scopedCommand = Console.IsInputRedirected && !EnvFlags.IsTruthy("PSBASH_NO_STDIN_FORWARD")
            ? BashTranspiler.TranspileWithLauncherStdin(bashCommand)
            : null;
        forwardStdin = scopedCommand is not null;
        pwshCommand = scopedCommand ?? BashTranspiler.Transpile(bashCommand);
    }
    catch (ParseException ex)
    {
        // The bash parser rejected this input. If it is actually PowerShell
        // (e.g. `if (Test-Path x) { ... }`, `Get-Content`, `[Type]::Method`),
        // run it as PowerShell directly — the host runspace IS PowerShell. This
        // makes ps-bash forgiving of mixed bash/PowerShell input (e.g. an agent
        // whose harness advertises a PowerShell shell). Bash-first is preserved:
        // valid bash always transpiles, so only un-transpilable input reaches
        // here. Opt out with PSBASH_NO_PS_FALLBACK=1 to always surface the bash
        // parse error.
        // Only text a USER typed to this launcher: never text a ps-bash script built at run time (`bash -c "$x"`, `sh -c`,
        // `xargs bash -c`), which is bash data and must never become PowerShell code (StartedFromPsBashShell).
        if (ex.Rule != "shell-option" && !EnvFlags.IsTruthy("PSBASH_NO_PS_FALLBACK") && !StartedFromPsBashShell()
            && LooksLikePowerShell(bashCommand))
        {
            pwshCommand = bashCommand;
            if (debug)
                Console.Error.WriteLine("[ps-bash] note: bash parse failed; input detected as PowerShell, running raw");
        }
        else
        {
            Console.Error.WriteLine($"ps-bash: parse error: {ex.Message}");
            return 2;
        }
    }
}

// bash `-c 'string' name args...` sets $0=name and $1.. from the trailing operands.
// Args.Parse captures them into ScriptArgs; apply them here (they were previously
// captured but never used, so $0/$1/$@/$# were empty in -c mode). No-op when no
// trailing operands are present — the common `ps-bash -c "cmd"` invocation is unchanged.
if (pwshCommand is not null && shellArgs.ScriptArgs.Length > 0)
{
    pwshCommand = BuildPositionalPreamble(
        shellArgs.ScriptArgs[0],
        shellArgs.ScriptArgs.Skip(1).ToArray(),
        isFile: false) + pwshCommand;
}

if (debug)
{
    // Tag EVERY line of multi-line debug output so AssertOracle's
    // StripDebugLines (which filters by leading "[ps-bash] ") removes
    // all of it. A bare WriteLine of a multi-line transpiled
    // PowerShell script (heredoc-shaped @"..."@ bodies, etc.) would
    // leak the body lines onto stderr as untagged content, and the
    // differential test would flag them as a mismatch.
    static string Tag(string label, string value) =>
        value.Contains('\n')
            ? "[ps-bash] " + label + value.Replace("\n", "\n[ps-bash] ")
            : "[ps-bash] " + label + value;
    Console.Error.WriteLine(Tag("input:      ", bashCommand));
    Console.Error.WriteLine(Tag("transpiled: ", pwshCommand ?? string.Empty));
}

// Infrastructure failures (host won't start, host hangs, IPC breaks) must
// surface as a one-line `ps-bash: ...` diagnostic and a defined exit code —
// never an unhandled-exception stack trace. Before this guard, a host timeout
// propagated a raw OperationCanceledException out of Main and the runtime
// dumped a managed stack trace with exit code 82, which is what an embedding
// parent (e.g. the Claude Code Bash tool) saw when the host wedged.
// PSBASH_TIMING=1: print where the launcher's wall time goes (ms since process start) to stderr.
bool timing = Environment.GetEnvironmentVariable("PSBASH_TIMING") == "1";
void Stamp(string phase)
{
    if (timing)
        Console.Error.WriteLine($"[ps-bash-timing] {phase}: {(DateTime.Now - System.Diagnostics.Process.GetCurrentProcess().StartTime).TotalMilliseconds:F0} ms");
}
Stamp("transpiled");
if (terminalHost is not null && pwshCommand is not null
    && BuildInvocationCwdPreamble().Length + pwshCommand.Length <= PsBash.Core.Runtime.TerminalCommandProtocol.MaxCommandLength)
{
    var rcTerminal = await RunOnTerminalHostAsync(terminalHost, BuildInvocationCwdPreamble() + pwshCommand,
        CaptureLauncherEnvironment(dashC: !pipedInteractive && !stdinScript));
    if (debug) Console.Error.WriteLine($"[ps-bash] exit:       {rcTerminal} (terminal host)");
    return rcTerminal;
}
Task<IWorker> commandWorker = earlyWorker ?? Task.Run(workerFactory);

int exitCode = await HostFailureGuard.RunAsync(async () =>
{
    await using IWorker worker = await commandWorker;
    Stamp("host connected");
    if (forwardStdin && worker is IpcWorker ipcWorker)
        ipcWorker.LauncherStdin = Console.OpenStandardInput();
    // Unix: a real SIGUSR1/SIGUSR2 sent to this launcher is a signal for the script it runs: forwarded to its host's
    // command (trap or 128+N) instead of ending the launcher by default (docs/specs/background-jobs.md §13).
    using var posixSignals = worker is IpcWorker signalWorker
        ? PsBash.Core.Runtime.Ipc.ShellSignalSender.CatchPosixSignals(
            sig => PsBash.Core.Runtime.Ipc.ShellSignalSender.SendToEndpoint(signalWorker.Endpoint, sig))
        : null;
    var rc = await worker.ExecuteAsync(
        BuildInvocationCwdPreamble() + pwshCommand,
        environment: CaptureLauncherEnvironment(dashC: shellArgs.Command is not null && !pipedInteractive && !stdinScript,
            readsStdin: stdinScript || pipedInteractive));
    Stamp("executed");
    return rc;
});

if (debug)
{
    Console.Error.WriteLine($"[ps-bash] exit:       {exitCode}");
}

return exitCode;

// Builds a PowerShell preamble that sets $global:BashPositional and
// $global:BashPositional0 so that $1..$9, $@, $#, and $0 resolve
// correctly inside a transpiled .sh script.
static string BuildPositionalPreamble(string script0, string[] scriptArgs, bool isFile = true) =>
    PsBash.Core.Parser.PsBuild.PositionalPreamble(script0, scriptArgs, isFile);

static async Task<string> ReadFileTextBoundedAsync(string path, long maxChars, string tooLargeMessage)
{
    await using var stream = new FileStream(
        path,
        FileMode.Open,
        FileAccess.Read,
        FileShare.ReadWrite,
        bufferSize: 8192,
        FileOptions.SequentialScan);
    // Escaped-byte decoding (RawBytes): a script holding non-UTF-8 bytes in a string passes them through.
    using var reader = new StreamReader(stream, PsBash.Core.RawBytes.Encoding, detectEncodingFromByteOrderMarks: true);
    return await ReadTextBoundedAsync(reader, maxChars, tooLargeMessage).ConfigureAwait(false);
}

static async Task<string> ReadTextBoundedAsync(TextReader reader, long maxChars, string tooLargeMessage)
{
    var sb = new StringBuilder();
    var buffer = new char[4096];
    int read;
    while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
    {
        if (sb.Length + read > maxChars)
            throw new IOException(tooLargeMessage);
        sb.Append(buffer, 0, read);
    }

    return sb.ToString();
}

// Heuristic: does this input look like PowerShell rather than bash? Only consulted
// AFTER the bash transpiler has already failed to parse it, so it need not exclude
// valid bash — it only has to distinguish "PowerShell the user meant" from "a bash
// typo". The signals below are constructs that are unambiguously PowerShell and
// NOT valid bash (so e.g. `[ $a -eq $b ]`, which bash and PowerShell share, is
// deliberately NOT a signal). Pure string/regex so it stays AOT-safe.
static bool LooksLikePowerShell(string input)
{
    // A signal inside quotes or a comment is bash data (`echo "Write-Output" )`), not the shape of the command.
    input = BlankQuotesAndComments(input);
    if (string.IsNullOrWhiteSpace(input)) return false;

    // A Pascal-case hyphenated cmdlet token: Get-Content, Test-Path, New-Item, …
    // Bash command names are lower-case, so a Capitalized-Capitalized token is a
    // strong PowerShell signal.
    if (System.Text.RegularExpressions.Regex.IsMatch(input, @"\b[A-Z][a-z]+-[A-Z][A-Za-z]+\b"))
        return true;

    // A .NET static member access: [System.IO.Path]::GetFullPath(...), [Console]::…
    if (System.Text.RegularExpressions.Regex.IsMatch(input, @"\[[\w.]+\]::"))
        return true;

    // PowerShell control flow with a brace block: `if (...) { }`, `while (...) {`,
    // `foreach (...) {`, `switch (...) {`. Bash uses `if …; then … fi` / `do … done`
    // and would never put a `{` block directly after `(...)`.
    if (System.Text.RegularExpressions.Regex.IsMatch(
            input, @"\b(if|elseif|while|foreach|switch)\b\s*\([^)]*\)\s*\{",
            System.Text.RegularExpressions.RegexOptions.Singleline))
        return true;

    // A param block (script/function signature) at the start.
    if (System.Text.RegularExpressions.Regex.IsMatch(
            input, @"^\s*param\s*\(", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        return true;

    // Pipeline automatic variable property access ($_.Prop) or $PSItem.
    if (System.Text.RegularExpressions.Regex.IsMatch(input, @"\$_\.\w|\$PSItem\b"))
        return true;

    return false;
}

// `input` with the text of every quoted part ('...', "...", $'...') and every `#` comment replaced by spaces: what is
// left is the shape the PowerShell signals may look at. Approximate on purpose (the text did not parse as bash): an
// unclosed quote blanks the rest, which only ever makes the fallback LESS likely.
static string BlankQuotesAndComments(string input)
{
    var chars = input.ToCharArray();
    for (int i = 0; i < chars.Length; i++)
    {
        char c = chars[i];
        if (c == '\\' && i + 1 < chars.Length) { i++; continue; }
        char close = c switch { '\'' => '\'', '"' => '"', _ => '\0' };
        bool comment = c == '#' && (i == 0 || char.IsWhiteSpace(chars[i - 1]) || chars[i - 1] is ';' or '&' or '|' or '(');
        if (close == '\0' && !comment) continue;
        bool ansiC = c == '\'' && i > 0 && chars[i - 1] == '$';
        int j = i + 1;
        for (; j < chars.Length; j++)
        {
            if (comment) { if (chars[j] is '\n' or '\r') break; }
            else if ((close == '"' || ansiC) && chars[j] == '\\' && j + 1 < chars.Length) { chars[j++] = ' '; chars[j] = ' '; continue; }
            else if (chars[j] == close) break;
            if (chars[j] is not ('\n' or '\r')) chars[j] = ' ';
        }
        if (comment) chars[i] = ' ';
        i = j;
    }
    return new string(chars);
}

// True when a ps-bash shell started this launcher, directly or through a plain shell (a nested `bash -c "$x"`, `sh -c`,
// `xargs bash -c`, awk `system()`): its command text was built at run time, so it is bash data and never runs as
// PowerShell. Two signs, either enough: the PSBASH_SHELL_CHILD mark every ps-bash shell puts in its children's
// environment (CaptureLauncherEnvironment, InvokeBashBashCommand), and a ps-bash-host among the near ancestors (still
// there under `env -i` or an `unset`).
static bool StartedFromPsBashShell()
{
    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PsBash.Core.ShellVariables.ShellChildVariable))) return true;
    try { return PsBash.Core.Runtime.Ipc.ProcessAncestry.FindEnclosingHost() is not null; }
    catch (Exception) { return true; } // unknown: refuse the fallback
}

// Captures the launcher's FULL environment block to forward with each request.
// The host is a shared daemon whose environment is process-global, so without
// this a `-c` invocation inherits the env of whichever launcher spawned the
// daemon plus every `$env:`/`export` write from earlier requests. R06.
// PSBASH_DASH_C ("this is a -c command") and PSBASH_STDIN_SHELL ("the commands came from stdin": a piped script,
// `bash -s`, a piped `bash -i`) are the launcher's own marks: never inherited from a parent shell.
static IReadOnlyList<KeyValuePair<string, string>> CaptureLauncherEnvironment(bool dashC = false, bool readsStdin = false)
{
    var entries = new List<KeyValuePair<string, string>>();
    foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
    {
        if (e.Key is string name && name != "PSBASH_DASH_C" && name != "PSBASH_STDIN_SHELL"
            && name != PsBash.Core.ShellVariables.LauncherParentPidVariable && name != PsBash.Core.ShellVariables.ShellChildVariable)
            entries.Add(new KeyValuePair<string, string>(name,
                PsBash.Core.Platform.LaunchBytes.EnvironmentValue(name, e.Value as string ?? string.Empty)));
    }
    // Everything this shell runs descends from a ps-bash shell: a nested launcher must not run its text as PowerShell.
    entries.Add(new KeyValuePair<string, string>(PsBash.Core.ShellVariables.ShellChildVariable, "1"));
    if (dashC) entries.Add(new KeyValuePair<string, string>("PSBASH_DASH_C", "1"));
    if (readsStdin) entries.Add(new KeyValuePair<string, string>("PSBASH_STDIN_SHELL", "1"));
    // $PPID is the process that started this shell, which only the launcher knows (ShellVariables.SeedShellStart).
    if (PsBash.Core.Platform.ProcessInfo.OwnParentPid() is int parent)
        entries.Add(new KeyValuePair<string, string>(PsBash.Core.ShellVariables.LauncherParentPidVariable,
            parent.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    return entries;
}

static string BuildInvocationCwdPreamble()
{
    // A stateful named session keeps its own cwd between calls; resetting it to the launcher's
    // would undo every `cd` the session made.
    if (SessionCommands.IsStatefulSessionActive()) return string.Empty;
    string folder;
    try { folder = Environment.CurrentDirectory; }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        // Removed: it has no name to give the shell, which must not run in another folder instead.
        Console.Error.WriteLine("ps-bash: the current folder is gone: "
            + (ex is FileNotFoundException or DirectoryNotFoundException ? "No such file or directory" : ex.Message));
        Environment.Exit(1);
        throw;
    }
    var cwd = PsBash.Core.Parser.PsBuild.EscapeForSingleQuote(folder);
    // $PWD is the script-visible shell form (C:/x, docs/specs/paths.md); the process cwd stays native.
    var shellCwd = PsBash.Core.Parser.PsBuild.EscapeForSingleQuote(PsBash.Core.BashPath.ToShell(folder));
    return
        "$__psbash_invocation_cwd = '" + cwd + "'; " +
        "[System.Environment]::CurrentDirectory = $__psbash_invocation_cwd; " +
        "$env:PWD = '" + shellCwd + "'; " +
        // Off Windows PowerShell's location cannot enter a folder whose name holds a `\`: the shell stands in it as after `cd`.
        (!OperatingSystem.IsWindows() && cwd.Contains('\\')
            ? "[PsBash.Cmdlets.BashRuntime]::StandIn($ExecutionContext.SessionState, $__psbash_invocation_cwd); "
            : "Set-Location -LiteralPath $__psbash_invocation_cwd -ErrorAction SilentlyContinue; "
              // Gone since: it is the shell's all the same (SessionDirectory.StayIn).
              + "if (-not $?) { [PsBash.Cmdlets.BashRuntime]::StayIn($ExecutionContext.SessionState, $__psbash_invocation_cwd) }; ");
}

// Resolve the launcher version from the PsBash.Core assembly's
// InformationalVersion (stamped from <Version> in PsBash.Core.csproj, which the
// release process keeps in sync with the module manifest). Reading an attribute
// avoids spinning up a runspace just to print a banner. Strips any `+<commit>`
// SourceLink build-metadata suffix.
//
// MUST anchor on a PsBash.Core type (IpcWorker), not BashTranspiler: the release
// process only bumps PsBash.Core.csproj's <Version> and the module manifest, so
// every other project's version drifts. PsBash.Transpiler.csproj sat at 0.9.8
// while Core was 0.9.10 — reading BashTranspiler's assembly reported the stale
// 0.9.8 in the `--version` banner.
static string ResolveLauncherVersion()
{
    var asm = typeof(IpcWorker).Assembly;
    var info = asm
        .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
        ?.InformationalVersion;
    if (!string.IsNullOrEmpty(info))
    {
        var plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }
    return asm.GetName().Version?.ToString(3) ?? "0.0.0";
}

// Run one transpiled command in a host spawned on this launcher's stdio (TerminalCommandProtocol) and return its status.
static async Task<int> RunOnTerminalHostAsync(string hostBinary, string pwshCommand,
    IReadOnlyList<KeyValuePair<string, string>> environment)
{
    var psi = new System.Diagnostics.ProcessStartInfo(hostBinary) { UseShellExecute = false };
    psi.ArgumentList.Add(PsBash.Core.Runtime.TerminalCommandProtocol.Argument);
    psi.ArgumentList.Add($"--launcher-pid={Environment.ProcessId}");
    psi.Environment.Clear();
    foreach (var (name, value) in environment) psi.Environment[name] = value;
    psi.Environment[PsBash.Core.Runtime.TerminalCommandProtocol.CommandVariable] = pwshCommand;
    // Ctrl+C / Ctrl+\ are the host's: it stops the command; the waiting launcher must not die of them.
    using var waitSignals = ForegroundWaitSignals.Install();
    using var host = System.Diagnostics.Process.Start(psi);
    if (host is null)
    {
        await Console.Error.WriteLineAsync($"ps-bash: failed to start host process '{hostBinary}'.");
        return 1;
    }
    await host.WaitForExitAsync();
    return host.ExitCode;
}

// Running anything needs a folder for ps-bash's own files (the host's socket, the module, here-documents). Without one, say
// so at once: the host could not start either, and waiting for it took minutes.
static bool HasNoTempFolder()
{
    if (PsBash.Core.TempFolder.Find() is not null) return false;
    Console.Error.WriteLine(new PsBash.Core.NoTempFolderException("ps-bash").Message);
    return true;
}

static string? HistoryHome()
    => ShellArgs.HistoryHome(Environment.GetEnvironmentVariable("HOME"), OperatingSystem.IsWindows(), SettingsPaths.UserFolder);

static string? ResolveHostBinary()
{
    var overridePath = Environment.GetEnvironmentVariable("PSBASH_HOST");
    if (!string.IsNullOrEmpty(overridePath)) return overridePath;

    var sxs = Path.Combine(AppContext.BaseDirectory, IpcWorker.GetHostBinaryName());
    return File.Exists(sxs) ? sxs : null;
}

// PTY-2: spawn ps-bash-host under a pseudo-terminal allocated by the launcher,
// then pump bytes between the launcher's stdio and the PTY master until the
// host exits. The host receives PSBASH_PTY_ATTACHED=1 in its environment so it
// can branch on "real terminal vs redirected pipe" later (PTY-3).
//
// Window size: best-effort from Console; fall back to 80x24 if the launcher's
// stdio is itself redirected (e.g. running under a parent that doesn't have a
// terminal). PTY-5 wires ongoing resize forwarding (SIGWINCH on POSIX,
// console-resize polling on Windows) plus Ctrl-C / Ctrl-Z signal forwarding
// via SignalForwarder, installed alongside the raw-mode scope below.
static async Task<int> RunHostUnderPtyAsync(string hostBinary, ShellArgs shellArgs)
{
    short cols = 80, rows = 24;
    try
    {
        // Console.WindowWidth/Height throw if there's no console (redirected).
        if (!Console.IsOutputRedirected)
        {
            int w = Console.WindowWidth, h = Console.WindowHeight;
            if (w > 0 && w <= short.MaxValue) cols = (short)w;
            if (h > 0 && h <= short.MaxValue) rows = (short)h;
        }
    }
    catch { /* fall back to defaults */ }

    await using var pty = await PtyAllocator.AllocateAsync(cols, rows);

    var hostArgs = new List<string> { "--interactive", $"--launcher-pid={Environment.ProcessId}" };
    hostArgs.AddRange(shellArgs.InteractiveHostFlags());

    var env = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PSBASH_PTY_ATTACHED"] = "1",
    };

    await using var spawner = PtySpawner.Spawn(hostBinary, hostArgs, pty, env);

    // PTY-3: switch the launcher's own stdin to raw mode before starting
    // the bidirectional pump. Without this, the kernel line-buffers each
    // keystroke until Enter, and TUI apps (vim, less, fzf) never see the
    // keys as they arrive. The scope is disposed in the outer finally so
    // a crashed pump still restores the user's terminal state.
    //
    using var modeScope = TerminalMode.EnterRawIfTty();

    // PTY-5: forward terminal signals from the launcher (the process actually
    // attached to the user's tty) to the host's foreground process group.
    // Without this a window resize never reaches vim/htop, and a SIGINT or
    // SIGTSTP sent to the launcher ends or stops it instead of the running job.
    // Paired with modeScope: installed inside the same raw-mode region and
    // disposed in the outer finally so a crashed pump still restores the
    // user's default signal handlers. modeScope.IsActive doubles as the
    // "launcher stdin is a real tty" probe — a pipe-driven launcher has no
    // terminal signals to forward.
    await using var signalForwarder = SignalForwarder.Install(
        signalHost: spawner.SignalGroup,
        pty: pty,
        isLauncherStdinTty: modeScope.IsActive);

    using var pumpCts = new CancellationTokenSource();
    var stdinTask = Task.Run(async () =>
    {
        try
        {
            await using var launcherStdin = Console.OpenStandardInput();
            await launcherStdin.CopyToAsync(pty.Input, pumpCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* host exited first */ }
        catch (IOException) { /* pipe closed */ }
    });
    var stdoutTask = Task.Run(async () =>
    {
        try
        {
            await using var launcherStdout = Console.OpenStandardOutput();
            await pty.Output.CopyToAsync(launcherStdout, pumpCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* host exited first */ }
        catch (IOException) { /* pipe closed */ }
    });

    int exitCode;
    try
    {
        exitCode = await spawner.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
    }
    finally
    {
        // Our own handle keeps the terminal open, so its output would never end. A program the shell left behind can hold it
        // too, so the wait for the last output has a limit (models/races/launcher-exit.kdl).
        bool outputEnds = !OperatingSystem.IsWindows();
        if (outputEnds)
        {
            var closed = Task.Run(pty.CloseSlave);
            int secs = int.TryParse(Environment.GetEnvironmentVariable("PSBASH_PTY_LAST_OUTPUT_SECS"), out var s) && s > 0 ? s : 2;
            try { await Task.WhenAll(closed, stdoutTask).WaitAsync(TimeSpan.FromSeconds(secs)).ConfigureAwait(false); } catch { /* the limit */ }
        }

        // Stop the pumps after the child exits. We don't await stdinTask
        // because the launcher's stdin may block on a read forever; cancel
        // signals it and CopyToAsync will return on its own.
        pumpCts.Cancel();
        if (!outputEnds)
            try { await stdoutTask.ConfigureAwait(false); } catch { /* swallow */ }
    }

    // PTY-7: crash recovery. If the host exited abnormally — a non-zero exit
    // code, or a signal death surfaced as 128+N (POSIX) — it almost certainly
    // did NOT run its own terminal teardown (a `kill -9` while vim is running
    // leaves the alternate screen buffer active, cursor hidden, scroll region
    // set). The `using modeScope` below will still restore termios / console
    // mode, but that alone does not undo the terminal-side screen corruption.
    // EmergencyRestoreAll restores the tty AND emits the reset escape sequence
    // so the user's parent shell redraws clean. It is idempotent: the
    // subsequent `using` dispose of modeScope finds the scope already
    // restored and is a no-op.
    //
    // Only an ABNORMAL termination skips the host's own teardown and needs the
    // emergency reset. A plain non-zero USER exit (a bash command that returned 1,
    // `exit 2`, 126/127 not-found) exited cleanly — firing RIS (ESC c) there wipes
    // the terminal scrollback for nothing. Restrict the reset to the signal-death
    // range (POSIX 128+N) and Windows crash statuses (large / negative codes).
    if (WasAbnormalTermination(exitCode))
    {
        TerminalMode.EmergencyRestoreAll();
    }

    return exitCode;

    // 128+N is the shell convention for "killed by signal N" (129 SIGHUP … 137
    // SIGKILL …); a Windows structured-exception crash surfaces as a large positive
    // (e.g. 0xC0000005) or a negative code. A normal command exit is 0–127.
    static bool WasAbnormalTermination(int code) => code >= 128 || code < 0;
}
