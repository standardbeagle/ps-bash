using System.Collections.Concurrent;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PsBash.Core;
using PsBash.Core.Parser;
using PsBash.Core.Transpiler;

namespace PsBash.Cmdlets;

/// <summary>
/// A nested shell (<c>bash -c STRING</c>, <c>bash FILE</c>, a <c>#!</c> script whose interpreter is a shell) run INSIDE the
/// host, in a pooled job runspace (<see cref="BashJobRunspaces"/>), instead of a launcher process that needs a host of its
/// own (docs/specs/executor-slots.md section 5). A host runs one command at a time, because bash variables are the
/// process environment; a nested launcher therefore spilled to a slot host, and eight scripts started at once from one
/// script queued for slot hosts that each took seconds to start (8 parallel <c>./stub.sh &amp;</c>: 1.8 s in v0.14.0,
/// 15-22 s from v0.14.2 on Windows).
/// <para>
/// What makes it a separate program, as bash's child is:
/// <list type="bullet">
/// <item>its variables are a store of its own (<see cref="ScalarOverlay.ForShell"/>): the caller's EXPORTED variables plus
/// the ones a shell binds at start (<see cref="ShellVariables.SeedValues"/>, <c>SHLVL</c> one higher, <c>$PPID</c> the
/// caller's <c>$$</c>); nothing it sets reaches the caller;</item>
/// <item>a runspace of its own: no function, alias, array or option of the caller's; its shopt table is per runspace;</item>
/// <item>its descriptor table is its own (<see cref="BashFdTable.AttachNested"/>): the caller's descriptors from 3 up, and an
/// fd 1 / 2 that are the cmdlet's output;</item>
/// <item>its readonly/declare/nameref tables (<see cref="BashShellState.ShellNameTables.Own"/>) and its <c>$$</c>
/// (<see cref="BashRuntime.OwnShellPid"/>) are its own;</item>
/// <item>its stdin is the cmdlet's pipeline input (EOF without one), its stdout and stderr the cmdlet's, in order;</item>
/// <item>its status is the cmdlet's <c>$?</c>; Ctrl-C or the pipeline stopping stops it.</item>
/// </list>
/// </para>
/// <para>
/// The launcher still runs what this does not model (<see cref="TryPlan"/> returns null): an interactive or login shell,
/// the program on stdin, an option other than <c>-e -u -x -v -f</c> / <c>-o NAME</c>, an exported <c>SHELLOPTS</c> with any other option, a
/// script that does not parse, a <c>.ps1</c>, and a script that uses what is still process-wide here
/// (<see cref="ProcessWideWords"/>: traps and signals, the file-creation mask, resource limits) or an <c>exec</c> that
/// may run a command (<see cref="PsEmitter.ExecOnlyRedirects"/>). A launcher process does not get the caller's descriptors from 3 up.
/// <c>PSBASH_NESTED=process</c> sends every nested shell to the launcher.
/// </para>
/// </summary>
public sealed class NestedShell : IDisposable
{
    /// <summary><c>PSBASH_NESTED=process</c>: every nested shell runs in a launcher process, as before.</summary>
    internal const string ModeVariable = "PSBASH_NESTED";

    private static int s_runs;

    /// <summary>How many nested shells ran inside the host (a count to test against, never a clock).</summary>
    internal static int Runs => Volatile.Read(ref s_runs);

    /// <summary>The <c>set -o</c> names a nested shell's command line may turn on here.</summary>
    private static readonly HashSet<string> SetONames = new(StringComparer.Ordinal)
    {
        "errexit", "nounset", "xtrace", "verbose", "noglob", "pipefail", "noclobber", "errtrace",
    };

    /// <summary>
    /// Words in the script text that send it to the launcher: what a nested shell would share with its parent if it ran
    /// here (signal delivery and traps are per process, <c>umask</c>/<c>ulimit</c> are
    /// process state). A word match is deliberately coarse: a false hit only costs the launcher, as before.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex ProcessWideWords = new(
        @"\b(?:trap|kill|umask|ulimit|suspend|disown|logout)\b",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>What to run: the transpiled script and how the shell starts.</summary>
    internal sealed record Plan(string Script, bool DashC, string? Zero, IReadOnlyList<string> Args, bool IsFile, bool ReadsStdin);

    private readonly PSCmdlet _cmdlet;
    private readonly PowerShell _ps;
    private readonly BlockingCollection<(bool Error, object Item)> _out = new(boundedCapacity: 4096);
    private readonly CancellationTokenSource _stop = new();
    private readonly BlockingCollection<object>? _stdin;
    private readonly string? _processCwd; // null: the process stands in a folder that is gone
    private IAsyncResult? _started;
    // Set once BeginInvoke returned (_started is assigned), and once End ran and the runspace was let go (BindShell's release).
    private readonly ManualResetEventSlim _invoked = new();
    private readonly ManualResetEventSlim _ended = new();
    private int _completed;
    private bool _finished;
    private bool _stopped;
    private ErrorRecord? _lastError;
    // The shell's $LASTEXITCODE, taken on its own runspace when the script ends (End) or, if that never ran, just before the
    // runspace goes back to the pool: read after that, it could be another job's, or the runspace already closed.
    private int? _exitStatus;
    // The status of an explicit cmdlet-initiated shell exit (ShellSignalTraps.EndShell: e.g. array subscript error under
    // `bash -c`), which throws PipelineStoppedException after calling SetShouldExit (a nested runspace uses the default host).
    private int? _forcedExit;
    // The status of an error that ended the script (a `throw`: `${x?}`, an errexit end), seen in its error stream (Emit).
    private int? _thrown;
    // Whether the script ran to its last line: if not, and an error ended it, that error's status is the shell's (Status).
    private bool _ranToEnd;
    private readonly bool _dashC;

    private NestedShell(PSCmdlet cmdlet, PowerShell ps, BlockingCollection<object>? stdin, bool dashC)
    {
        _dashC = dashC;
        _cmdlet = cmdlet;
        _ps = ps;
        _stdin = stdin;
        try { _processCwd = Environment.CurrentDirectory; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The plan for <paramref name="argv"/> (the nested bash's argument vector), or null when the launcher must run it.
    /// <paramref name="location"/> is the caller's directory (a relative script path is found from it);
    /// <paramref name="expectingInput"/> is whether a pipe feeds the command.
    /// </summary>
    internal static Plan? TryPlan(IReadOnlyList<string> argv, string location, bool expectingInput)
    {
        if (string.Equals(BashVariableStore.Get(ModeVariable), "process", StringComparison.OrdinalIgnoreCase)) return null;
        var sets = new List<string>();
        // An exported SHELLOPTS turns its options on at start (ShellArgs.WithInheritedShellOpts in the launcher). Here, not in
        // a launcher process: a process has a pipe for each of its streams, and when only an outer command merges them
        // (`bash -c '...; bash -c "echo 2"' 2>&1`), a trace line could come after the output it announces.
        foreach (var name in (ShellExports.Get("SHELLOPTS") ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (name is "braceexpand" or "hashall" or "interactive-comments") continue;   // on in every shell
            if (!SetONames.Contains(name)) return null;
            sets.Add("set -o " + name);
        }
        bool dashC = false;
        int k = 0;
        for (; k < argv.Count; k++)
        {
            var a = argv[k];
            if (a == "--") { k++; break; }
            if (a is "--norc" or "--noprofile") continue;   // only an interactive shell reads a startup file
            if (a.Length < 2 || a[0] is not ('-' or '+') || a[1] == '-') break;
            if (a is "-o" or "+o")
            {
                if (k + 1 >= argv.Count || !SetONames.Contains(argv[k + 1])) return null;
                sets.Add("set " + a + " " + argv[++k]);
                continue;
            }
            var letters = a[1..];
            if (letters.AsSpan().IndexOfAnyExcept("euxvfc") >= 0) return null;
            if (letters.Contains('c'))
            {
                if (a[0] == '+') return null;
                dashC = true;
                letters = letters.Replace("c", "", StringComparison.Ordinal);
            }
            if (letters.Length > 0) sets.Add("set " + a[0] + letters);
        }
        if (k >= argv.Count) return null;   // no -c string and no script: the program is on stdin

        string text;
        string? zero;
        List<string> args;
        bool isFile = !dashC;
        // `bash -c - 'cmd'`: a lone - ends the options, as -- does (without -c it means the program is on stdin).
        if (dashC && argv[k] == "-" && ++k >= argv.Count) return null;
        if (dashC)
        {
            text = argv[k];
            zero = k + 1 < argv.Count ? argv[k + 1] : null;
            args = k + 2 < argv.Count ? argv.Skip(k + 2).ToList() : [];
        }
        else
        {
            var path = argv[k];
            if (path == "-" || path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)) return null;
            if (ReadScript(path, location) is not { } fileText) return null;
            text = fileText;
            zero = path;
            args = argv.Skip(k + 1).ToList();
        }
        if (ProcessWideWords.IsMatch(text)) return null;
        try { if (!PsEmitter.ExecOnlyRedirects(text)) return null; }   // `exec cmd` replaces the process
        catch (Exception) { return null; }   // it does not parse: the launcher reports it
        if (sets.Count > 0) text = string.Join("; ", sets) + "; " + text;

        string? script;
        bool readsStdin = false;
        try
        {
            // As the launcher does: with a pipe feeding it, the script is one stdin scope when something in it reads stdin.
            if (expectingInput && BashTranspiler.TranspileWithLauncherStdin(text) is { } scoped)
            {
                script = scoped;
                readsStdin = true;
            }
            else script = isFile ? TranspileCache.GetOrTranspileFile(text) : BashTranspiler.Transpile(text);
        }
        catch (PsBash.Core.Parser.ParseException) { return null; }   // the launcher reports it (and runs the complete lines above it)
        catch (Exception) { return null; }
        if (script is null) return null;
        return new Plan(script, dashC, zero, args, isFile, readsStdin);
    }

    /// <summary>The script file's text, or null when the launcher should say why it cannot run it.</summary>
    private static string? ReadScript(string path, string location)
    {
        try
        {
            var mapped = BashRuntime.MapPath(path);
            var full = Path.IsPathRooted(mapped) ? mapped : Path.GetFullPath(Path.Combine(location, mapped));
            if (!File.Exists(full)) return null;
            var text = BashFileSystem.ReadAllTextRaw(full).TrimStart('﻿');
            // A binary file is the launcher's "cannot execute binary file".
            if (text.AsSpan(0, Math.Min(text.Length, 4096)).Contains('\0')) return null;
            return text;
        }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Start <paramref name="plan"/> for <paramref name="cmdlet"/>: the shell runs on its runspace's thread; the cmdlet
    /// pumps its output (<see cref="PumpAvailable"/>, <see cref="Complete"/>) and feeds its stdin (<see cref="Feed"/>).
    /// </summary>
    internal static NestedShell Start(PSCmdlet cmdlet, Plan plan, string location, bool feedsStdin)
    {
        string? modulePath = (cmdlet.SessionState.PSVariable.GetValue("global:__psbashBgJobTable") as BashBgJobTable)?.ModulePath;
        // A runspace without the module has no bash commands: the launcher runs the shell (the caller catches this).
        if (!BashJobRunspaces.HasModule(modulePath)) throw new InvalidOperationException("no module for a nested shell's runspace");
        int pid = BashRuntime.NextSubshellPid();
        var store = ScalarOverlay.ForShell(StartVariables(plan, location, BashRuntime.ShellPid()));

        var stdin = feedsStdin ? new BlockingCollection<object>() : null;
        var ps = PowerShell.Create();
        var shell = new NestedShell(cmdlet, ps, stdin, plan.DashC);
        IDisposable? tables = null, ownPid = null;
        StrongBoxEnd? endBox = null;
        try
        {
            BashJobRunspaces.BindShell(ps, modulePath, Home(cmdlet.SessionState), rs =>
            {
                // Off the runspace's thread, once the script's invocation is over and before the runspace can serve anyone
                // else: End (the status, then the cleanup) as an invocation of its own, then what this shell attached goes.
                try
                {
                    shell._invoked.Wait();
                    shell._started?.AsyncWaitHandle.WaitOne();
                    RunEnd(rs);
                }
                catch (Exception) { }
                finally
                {
                    tables?.Dispose();
                    ownPid?.Dispose();
                    s_endSignals.Remove(rs);
                    // Before the caller goes on: a file it reads next must not be held open here.
                    BashFdTable.Release(rs);
                    // End never ran (the runspace broke): it is not reused, its globals were not cleaned.
                    if (endBox is not { Ended: true }) BashJobRunspaces.MarkDirty(rs);
                    shell._ended.Set();
                }
                return true;
            });
            var rs = ps.Runspace;
            store.Attach(rs);
            BashFdTable.AttachNested(rs, shell.WriteOwn);
            tables = BashShellState.ShellNameTables.Own(rs);
            ownPid = BashRuntime.OwnShellPid(rs, pid);
            VarFrameStack.ResetFor(rs);

            var proxy = rs.SessionStateProxy;
            // Transpiled bash: its operands were already globbed (FileSystemHelpers.OperandsShellExpanded).
            proxy.SetVariable("__BashOperandsExpanded", true);
            proxy.SetVariable(RanToEndVariable, false);
            proxy.SetVariable(ShellVariables.ShellStartGlobal, DateTime.UtcNow);
            proxy.SetVariable(BashTranspiler.LauncherStdinVariable,
                stdin is null ? null : new StdinCursor(new QueueSource(stdin, shell._stop.Token)) { IsShellStdin = true });

            var quotedLocation = PsBuild.SingleQuote(location);
            bool stands = SessionDirectory.NeedsStand(location);
            if (stands) SessionDirectory.Stand(rs, location);
            var text = (stands ? "" : SessionDirectory.MoveText(quotedLocation) + "$global:__PsBashCwd = " + quotedLocation + "; ")
                + Preamble(plan) + "\n" + plan.Script + "\n$global:" + RanToEndVariable + " = $true";
            // End is NOT the script's `finally`: inside a `try`, PowerShell turns a statement-terminating error (failglob's no
            // match, a refused assignment) into one that unwinds the whole block, so a script bash goes on with past that line
            // ended there. Nor a second statement: on a ReuseThread runspace a batch never starts its second statement. It is
            // an invocation of its own once this one is over (RunEnd, from BindShell's release), which also covers `exit`.
            ps.AddScript(text);
            // Drained as they fill (nothing retained: a shell with a lot of output must not hold all of it), into ONE queue
            // so stdout and stderr keep the order the shell wrote them in.
            var errors = ps.Streams.Error;
            errors.DataAdded += (_, _) =>
            {
                foreach (var record in errors.ReadAll())
                    // An error that ended the script is its status, not only text (Emit).
                    if (EndsTheScript(record) || !BashFdTable.TryDivertNested(rs, 2, () => StderrRecord.Payload(record.ToString(), record.TargetObject)))
                        shell.Put(true, record);
                    else shell._lastError = record;
            };
            var output = new PSDataCollection<PSObject>();
            output.DataAdded += (_, _) =>
            {
                foreach (var item in output.ReadAll())
                    if (!BashFdTable.TryDivertNested(rs, 1, () => BashRuntime.RecordFilePayload(item))) shell.Put(false, item);
            };
            ps.InvocationStateChanged += (_, e) =>
            {
                if (e.InvocationStateInfo.State is PSInvocationState.Completed or PSInvocationState.Failed or PSInvocationState.Stopped
                    or PSInvocationState.Disconnected)
                {
                    Interlocked.Exchange(ref shell._completed, 1);
                    shell._out.CompleteAdding();
                }
            };
            Interlocked.Increment(ref s_runs);
            endBox = new StrongBoxEnd(
                (status, ranToEnd) => { shell._exitStatus = status; shell._ranToEnd = ranToEnd; },
                status => shell._forcedExit = status);
            s_endSignals.AddOrUpdate(rs, endBox);
            var input = new PSDataCollection<PSObject>();
            input.Complete();
            try { shell._started = ps.BeginInvoke(input, output); }
            finally { shell._invoked.Set(); }
            return shell;
        }
        catch
        {
            tables?.Dispose();
            ownPid?.Dispose();
            if (ps.Runspace is { } bound)
            {
                BashFdTable.Release(bound);
                SessionDirectory.Forget(bound);
            }
            shell.Dispose();
            throw;
        }
    }

    private sealed class StrongBoxEnd(Action<int, bool> record, Action<int> forceExit)
    {
        private int _ended;

        public bool Ended => Volatile.Read(ref _ended) != 0;

        public void ForceExit(int status) => forceExit(status);

        public void End(int status, bool ranToEnd)
        {
            record(status, ranToEnd);
            Volatile.Write(ref _ended, 1);
        }
    }

    /// <summary>Records an explicit shell-ending status from a cmdlet (<see cref="ShellSignalTraps.EndShell"/>),
    /// matching <c>PSHost.SetShouldExit</c> on the outer host (a nested runspace uses the default host).</summary>
    internal static void RecordExit(int status)
    {
        if (Runspace.DefaultRunspace is { } rs && s_endSignals.TryGetValue(rs, out var signal))
            signal.ForceExit(status);
    }

    /// <summary>End on the shell's runspace, in an invocation of its own (the script's is over).</summary>
    private static void RunEnd(Runspace rs)
    {
        using var end = PowerShell.Create();
        end.Runspace = rs;
        end.AddScript("[PsBash.Cmdlets.NestedShell]::End($ExecutionContext.SessionState)");
        end.Invoke();
    }

    private static int ReadStatus(object? lec)
    {
        if (lec is PSObject p) lec = p.BaseObject;
        return lec switch { int i => i, long l => (int)l, _ => 0 };
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Runspace, StrongBoxEnd> s_endSignals = new();

    /// <summary>Set by the script's last line, so End can tell a script that ran out from one an error or exit ended.</summary>
    private const string RanToEndVariable = "__psbash_nested_ran";

    /// <summary>
    /// The script's last statement (its <c>finally</c>), on the shell's runspace: the globals and functions it created
    /// go (<see cref="BashJobRunspaces.EndShell"/>), so the runspace can serve the next job or shell.
    /// </summary>
    public static void End(SessionState session)
    {
        ArgumentNullException.ThrowIfNull(session);
        // First, before the cleanup removes anything: the status the shell ends with.
        int status = ReadStatus(session.PSVariable.GetValue("global:LASTEXITCODE"));
        bool ranToEnd = session.PSVariable.GetValue("global:" + RanToEndVariable) is true;
        session.PSVariable.Set("global:" + BashTranspiler.LauncherStdinVariable, null);
        BashJobRunspaces.EndShell(session);
        if (Runspace.DefaultRunspace is { } rs && s_endSignals.TryGetValue(rs, out var signal))
            signal.End(status, ranToEnd);
    }

    /// <summary>
    /// The variables the shell starts with besides the caller's exported ones: what a shell binds at start, the
    /// directory, and the marks the launcher hands its host (<c>-c</c>; a ps-bash child).
    /// </summary>
    private static IEnumerable<(string Name, string? Value, bool Exported)> StartVariables(Plan plan, string location, int parentShellPid)
    {
        var inherited = new Dictionary<string, string>(ShellExports.NameComparer);
        foreach (var (name, value) in ShellExports.Enumerate()) inherited[name] = value;
        foreach (var (name, value, exported) in ShellVariables.SeedValues(
                     n => inherited.TryGetValue(BashNameCase.ToStore(n), out var v) ? v : null,
                     parentShellPid.ToString(System.Globalization.CultureInfo.InvariantCulture)))
            yield return (name, value, exported);
        yield return ("PWD", BashPath.ToShell(location), true);
        yield return (ShellVariables.ShellChildVariable, "1", true);
        yield return ("PSBASH_DASH_C", plan.DashC ? "1" : null, false);
        yield return ("PSBASH_STDIN_SHELL", null, false);
        yield return (ShellVariables.LauncherParentPidVariable, null, false);
        // bash puts no time limit on a child shell (InvokeBashBashCommand: the launcher's idle bound covers the outer call).
        yield return ("PSBASH_TIMEOUT", null, false);
    }

    /// <summary>
    /// The shell's home folder, in shell form: the exported HOME it inherits (<c>HOME=/x bash -c ...</c> included); null when
    /// it inherits none (<c>unset HOME</c>), and the account's folder is used. On Windows the calling shell's <c>$HOME</c>:
    /// there that is the user profile, not the variable HOME (SdkWorker.SyncHomeToEnvironment).
    /// </summary>
    private static string? Home(SessionState caller) =>
        OperatingSystem.IsWindows() ? caller.PSVariable.GetValue("HOME") as string
        : ShellExports.Get("HOME") is { } home ? BashPath.ToShell(home) : null;

    /// <summary><c>$0</c>, the positional parameters and <c>BASH_SOURCE</c>, as the launcher's preamble sets them.</summary>
    private static string Preamble(Plan plan) =>
        plan.Zero is { } zero
            ? PsBuild.PositionalPreamble(zero, plan.Args, plan.IsFile)
            : "$global:BashPositional = @(); $global:BASH_SOURCE = @(); ";

    /// <summary>False: the shell is gone (stopped, or its output is complete) and nothing takes the item.</summary>
    private bool Put(bool error, object item)
    {
        try { _out.Add((error, item), _stop.Token); return true; }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) { }   // completed, or disposed
        return false;
    }

    /// <summary>What the shell writes to a copy of its own stdout or stderr (<c>{ echo x &gt;&amp;3; } 3&gt;&amp;1</c>): in order with the
    /// rest of its output. Once the shell was stopped (<c>| head -1</c>, Ctrl-C) nothing reads it and it is dropped, as after a
    /// SIGPIPE. False when the shell ended by itself (a job it left behind writes on).</summary>
    private bool WriteOwn(int fd, string text)
    {
        if (Volatile.Read(ref _stopped)) return true;
        if (fd == 2) return Put(true, FileSystemHelpers.StderrBytesRecord(text)) || Volatile.Read(ref _stopped);
        return PutLines(text, line => Put(false, line), rest =>
        {
            if (!Volatile.Read(ref _stopped)) PsBash.Core.Stdio.ShellStdio.WriteTerminal(1, rest);
        }) || Volatile.Read(ref _stopped);
    }

    /// <summary>Hands <paramref name="text"/> to <paramref name="put"/> line by line. False when it took none (the caller writes
    /// all of it elsewhere); when it stops taking them part way, only what is left goes to <paramref name="late"/>.</summary>
    internal static bool PutLines(string text, Func<object, bool> put, Action<string> late)
    {
        int taken = 0;
        foreach (var line in BashRuntime.EmitBashLines(text))
        {
            if (!put(line))
            {
                if (taken == 0) return false;
                late(text[taken..]);
                return true;
            }
            int end = text.IndexOf('\n', taken);
            taken = end < 0 ? text.Length : end + 1;
        }
        return true;
    }

    /// <summary>A record of the cmdlet's pipeline input, onto the shell's stdin. False once the shell has ended.</summary>
    internal bool Feed(object record)
    {
        if (Volatile.Read(ref _completed) != 0) return false;
        if (_stdin is null || _stdin.IsAddingCompleted) return true;
        _stdin.Add(record);
        return true;
    }

    /// <summary>Whether the shell has ended (its reader can stop the producer).</summary>
    internal bool Ended => Volatile.Read(ref _completed) != 0;

    /// <summary>Emit what the shell has written so far, without waiting.</summary>
    internal void PumpAvailable()
    {
        while (_out.TryTake(out var item)) Emit(item);
    }

    /// <summary>End of input: run the shell to its end, emitting its output; its status. Once.</summary>
    internal int Complete()
    {
        if (_finished) return 0;
        _finished = true;
        _stdin?.CompleteAdding();
        try
        {
            foreach (var item in _out.GetConsumingEnumerable(_stop.Token)) Emit(item);
        }
        catch (OperationCanceledException) { return 130; }
        // The status is End's, taken after the script's invocation (BindShell's release): wait for it.
        try { _ended.Wait(_stop.Token); }
        catch (OperationCanceledException) { return 130; }
        int status = Status();
        RestoreProcessCwd();
        return status;
    }

    private static int? ExitCodeOf(Exception? ex) =>
        ex?.Data["psbash.exitcode"] as int? ?? ex?.InnerException?.Data["psbash.exitcode"] as int?;

    private static bool EndsTheScript(ErrorRecord record) =>
        ExitCodeOf(record.Exception) is not null || record.Exception is RuntimeException { WasThrownFromThrowStatement: true };

    private void Emit((bool Error, object Item) entry)
    {
        if (!entry.Error)
        {
            _cmdlet.WriteObject(entry.Item);
            return;
        }
        var record = (ErrorRecord)entry.Item;
        _lastError = record;
        // An error that ended the script (a `throw` reaches the stream once the script statement is over), as the host
        // takes one out of Invoke (SdkWorker.RunCommand): a reported one was written already, its status is its own.
        var ex = record.Exception;
        int? code = ExitCodeOf(ex);
        if (EndsTheScript(record))
        {
            _thrown = code ?? 1;
            bool reported = ex?.Data["psbash.reported"] is true || ex?.InnerException?.Data["psbash.reported"] is true;
            if (!reported) FileSystemHelpers.WriteStderrBytes(_cmdlet, "ps-bash: " + ex?.Message + "\n");
            return;
        }
        // As text, the way a child shell's stderr arrives (and as a job's does, BashJobOutput): a record of the nested
        // script is its stderr, never an error of the caller's (a CommandNotFound there must not make the caller 127).
        FileSystemHelpers.WriteStderrBytes(_cmdlet, StderrRecord.Payload(record.ToString(), record.TargetObject));
    }

    /// <summary>The shell's exit status, as the host computes a command's (SdkWorker.RunCommand).</summary>
    private int Status()
    {
        if (_started is not null)
        {
            try { _ps.EndInvoke(_started); }
            catch (PipelineStoppedException) { return _forcedExit ?? 130; }
            catch (System.Management.Automation.ParseException ex)
            {
                FileSystemHelpers.WriteStderrBytes(_cmdlet, "ps-bash: parse error: " + ex.Message + "\n");
                return 2;
            }
            catch (RuntimeException ex)
            {
                bool reported = ex.ErrorRecord?.Exception?.Data["psbash.reported"] is true || ex.InnerException?.Data["psbash.reported"] is true;
                if (!reported) FileSystemHelpers.WriteStderrBytes(_cmdlet, "ps-bash: " + ex.Message + "\n");
                int paramStatus = ex.ErrorRecord?.Exception?.Data["psbash.exitcode"] as int? ?? ex.InnerException?.Data["psbash.exitcode"] as int? ?? 1;
                return FileStatus(paramStatus);
            }
            catch (Exception ex)
            {
                FileSystemHelpers.WriteStderrBytes(_cmdlet, "ps-bash: " + ex.Message + "\n");
                return 1;
            }
        }
        if (_ps.InvocationStateInfo.State == PSInvocationState.Stopped) return _forcedExit ?? 130;
        if (!_ranToEnd && _thrown is int thrown) return FileStatus(thrown);
        int status = _exitStatus ?? 0;
        // bash: a command not found is 127 when nothing set a status after it (SdkWorker's rule).
        if (status == 0 && _ps.HadErrors && _lastError is { } last
            && (last.CategoryInfo?.Reason == "CommandNotFoundException" || last.Exception is CommandNotFoundException))
            status = 127;
        return status;
    }

    /// <summary>127 (<c>${x?}</c>, unbound variable) is the <c>-c</c> status; a script file exits 1 for it (SdkWorker's rule).</summary>
    private int FileStatus(int status) => status == 127 && !_dashC ? 1 : status;

    /// <summary>A <c>cd</c> in the shell moved the process directory, which is the caller's too: put it back.</summary>
    private void RestoreProcessCwd()
    {
        // Not compared with where it stands now: that cannot be read in a folder the shell removed.
        if (_processCwd is not null) WorkingDirectory.TryEnter(_processCwd);
    }

    /// <summary>Ctrl-C, or the pipeline stopping: the shell stops with it.</summary>
    internal void Stop()
    {
        Volatile.Write(ref _stopped, true);
        _stop.Cancel();
        _stdin?.CompleteAdding();
        try { _ps.BeginStop(null, null); }
        catch (Exception) { }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _completed) == 0) Stop();
        RestoreProcessCwd();
        // The PowerShell instance is not disposed until it has ended: disposing it stops the pipeline synchronously,
        // which the runspace's release (BindShell) then waits on from the same thread.
        if (_started is null || _started.IsCompleted) _ps.Dispose();
        else _ = Task.Run(() => { try { _started.AsyncWaitHandle.WaitOne(); } finally { _ps.Dispose(); } });
        _stop.Dispose();
        _stdin?.Dispose();
        _out.Dispose();
    }

    /// <summary>The shell's stdin: the cmdlet's pipeline records as they arrive, EOF once its input ends.</summary>
    private sealed class QueueSource(BlockingCollection<object> queue, CancellationToken stop) : IStdinRecordSource
    {
        public bool TryReadNext(CancellationToken ct, out object? record)
        {
            using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, stop);
            try
            {
                if (queue.TryTake(out var item, Timeout.Infinite, both.Token)) { record = item; return true; }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The shell is being stopped: its input ends.
            }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }   // completed and empty
            record = null;
            return false;
        }

        public void Dispose() { }
    }
}
