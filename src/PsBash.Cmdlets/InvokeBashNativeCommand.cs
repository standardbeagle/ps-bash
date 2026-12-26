using System.Collections;
using System.Diagnostics;
using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>Invoke-BashNative -- NAME ARGS...</c>: runs a native-candidate command whose stderr bash merges into its stdout
/// (<c>git x 2&gt;&amp;1</c>, <c>make &amp;&gt;log</c>, <c>cc x.c |&amp; less</c>, <c>{ git a; git b; } 2&gt;&amp;1</c>). The emitter puts
/// it in front of such a command (<c>PsEmitter.NativeMergeRunner</c>).
/// <para>
/// <b>Why.</b> PowerShell runs a program with two pipes, one for stdout and one for stderr, and merges them on its
/// side; lines the program wrote to fd 1 and fd 2 in turn come out in whatever order PowerShell's two readers saw
/// them. When <see cref="StderrMerge.JoinsStdout"/> holds and NAME is a program, this cmdlet starts it itself with ONE
/// pipe for fd 1 and fd 2 (<see cref="ChildStdio"/>), streams its output, feeds it the pipeline input (or lets it
/// inherit the process stdin, as PowerShell would), and sets <c>$LASTEXITCODE</c>.
/// </para>
/// <para>
/// It also starts the program itself, merged or not, in a background job and in a session that holds secrets
/// (<see cref="OwnsEnvironment"/>), and for a Windows batch file, which PowerShell's launcher hands to <c>cmd.exe</c>
/// with its arguments unescaped (<see cref="PsBash.Core.Runtime.Processes.BatchFile"/>), and when PowerShell would
/// expand one of the arguments again (<see cref="ProgramArguments"/>).
/// </para>
/// <para>
/// Otherwise — NAME is a function, alias, cmdlet or script, or the stage downstream splits stderr off again
/// (<c>2&gt;&amp;1 &gt;/dev/null</c>) — the command runs exactly as without this cmdlet: as a steppable pipeline of
/// <c>&amp; NAME ARGS</c>.
/// </para>
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashNative")]
public sealed class InvokeBashNativeCommand : BashCmdlet
{
    /// <summary>The command: a name; or what <c>Resolve-BashCommand -ExactOutput</c> made of a word known only at run time,
    /// a name with its first arguments (<c>$CC</c> is <c>gcc -O2</c>) or a script block.</summary>
    [Parameter(Mandatory = true, Position = 0)]
    [AllowNull]
    [AllowEmptyString]
    [AllowEmptyCollection]
    public object? Command { get; set; }

    private string Name { get; set; } = "";

    [Parameter(Position = 1, ValueFromRemainingArguments = true)]
    [AllowNull]
    [AllowEmptyString]
    [AllowEmptyCollection]
    public object?[]? Arguments { get; set; }

    [Parameter(ValueFromPipeline = true)]
    [AllowNull]
    public PSObject? InputObject { get; set; }

    /// <summary>
    /// The program may run on the host's terminal (<see cref="PsBash.Core.HostTerminal"/>): set by the lookup stand-in
    /// (<see cref="HostTerminalLookup"/>) for a command word, never by the emitter.
    /// </summary>
    [Parameter]
    public SwitchParameter HostTerminal { get; set; }

    /// <summary>
    /// Set by a stand-in that steps this cmdlet (<see cref="PsBash.Core.Parser.PsBuild.SteppedProgram"/>): it is told that the program
    /// reads no more, and asks the stages before it to stop itself. Without one the cmdlet asks.
    /// </summary>
    [Parameter]
    public SteppedProgram? Stepped { get; set; }

    /// <summary>
    /// The output is written as bytes, to a file or another program: started here, never by PowerShell, which cuts it into
    /// lines and loses the CR before each LF and whether the last line ended (<see cref="ChildOutputForm"/>).
    /// </summary>
    [Parameter]
    public SwitchParameter ExactOutput { get; set; }

    /// <summary>
    /// A pipe stage or <c>prog &lt; f</c>: started here so that it is fed here. PowerShell's own stdin writer reports a broken pipe
    /// and drops what the program printed when it ends before it read everything (<c>yes | prog</c>). Not where its output
    /// would go to a console: there PowerShell gives the program the terminal.
    /// </summary>
    [Parameter]
    public SwitchParameter PipedInput { get; set; }

    /// <summary>The input is the stage before's records, not yet text (<see cref="PsBash.Core.Parser.PsBuild.ProgramRunner"/>).</summary>
    [Parameter]
    public SwitchParameter Records { get; set; }

    private StreamingChildProcess? _child;
    // The shell's stdin, fed to the program in place of the process stdin (JobStdin), or via a shared OS pipe (_ownStdin).
    private PsBash.Core.StdinCursor? _shellStdin;
    private NativeStdinBridge? _ownStdin;
    private SteppablePipeline? _fallback;
    private bool _finished;

    protected override void BeginProcessing()
    {
        base.BeginProcessing();
        var command = Command is PSObject wrapped ? wrapped.BaseObject : Command;
        var args = new List<string>();
        if (command is not (string or ScriptBlock) && command is IEnumerable words)
        {
            args = FlattenArguments([words]);
            command = args.Count > 0 ? args[0] : null;
            if (args.Count > 0) args.RemoveAt(0);
        }
        args.AddRange(FlattenArguments(Arguments));
        if (command is ScriptBlock block)
        {
            BeginFallback(block, args);
            return;
        }
        Name = command as string ?? command?.ToString() ?? "";
        // A program file PowerShell would look for in another folder is found here, and only here.
        string? own = ProgramPaths.Own(SessionState, Name);
        // The one lookup of NAME (the host's command-lookup hook counts it as a use, as running it would).
        CommandInfo? info = null;
        // A job runspace's hook would hand back the stand-in that calls this cmdlet (JobProgramLookup): look past it.
        try { if (own is null) info = PsBash.Core.CommandLookupRaw.Run(() => InvokeCommand.GetCommand(Name, CommandTypes.All)); }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex)) { info = null; }

        // A program file the OS cannot start as it is runs as ProgramFile's stand-in (the host's lookup hook already
        // gave one; a runspace without the hook, Pester's, did not).
        object? standIn = own is not null
            ? ProgramPaths.StandIn(own, Name) is { } instead ? ScriptBlock.Create(instead) : null
            : info is ApplicationInfo file && PsBash.Core.ProgramFile.Plan(file.Path) is { } launch
                ? ScriptBlock.Create(launch.StandInScript(PsBash.Core.ProgramFile.Shown(Name, file.Path)))
                : null;
        string? program = own ?? (info as ApplicationInfo)?.Path;
        // In a background job a program is always started here: PowerShell would give it the process environment,
        // the foreground's scalars, not the job's (ScalarOverlay, background-jobs.md section 3). Likewise where its
        // environment or argv has a value PowerShell's launcher would turn into U+FFFD (Linux: an invalid byte,
        // NativeRunner).
        bool merge = StderrMerge.JoinsStdout(this);
        if (standIn is null && program is not null && TryRunOnHostTerminal(program, args, merge))
            return;
        // A batch file always: PowerShell's launcher passes its arguments to cmd.exe unescaped (PsBash.Core.Runtime.Processes.BatchFile).
        if (standIn is null && program is not null
            && (own is not null || merge || ExactOutput || FeedsProgram || OwnsLaunch(SessionState) || IsBatchFile(program)
                || ProgramArguments.Rewritten(this, args) || PsBash.Core.ProcessScalars.ChildNeedsExactBytes(args)))
        {
            StartProgram(program, args, merge);
            return;
        }

        // A CommandInfo runs without a second lookup; an unknown name goes through PowerShell's lookup, so the
        // host's command-not-found handling reports it exactly as before.
        object target = standIn ?? (object?)info ?? Name;
        // Not found: the status is 127 from here on, before the message is written (`nosuchcmd 2>&1 | head -1` stops
        // this stage once head has the message, and PIPESTATUS reads the status it had: InvokeBashPipeStageCommand).
        if (info is null && standIn is null) FileSystemHelpers.SetLastExitCode(this, 127);
        BeginFallback(target, args);
    }

    private bool FeedsProgram => PipedInput && MyInvocation.ExpectingInput && !StderrMerge.OutputGoesToConsole(this);

    private void BeginFallback(object target, List<string> args)
    {
        // `[` is called by that name, spelled in the call: Invoke-BashTest knows its bracket form from it (InnerCommand).
        _fallback = ScriptBlock.Create(Name == "[" ? "param($__psbash_cmd, $__psbash_args) & '[' @__psbash_args"
                : "param($__psbash_cmd, $__psbash_args) & $__psbash_cmd @__psbash_args")
            .GetSteppablePipeline(CommandOrigin.Internal, new object[] { target, args.ToArray<object>() });
        _fallback.Begin(this);
    }

    protected override void ProcessRecord()
    {
        if (_finished) return;
        if (_fallback is not null)
        {
            // Without upstream input the command runs once with none (a program keeps the inherited stdin).
            if (!MyInvocation.ExpectingInput) _fallback.Process();
            else if (Records) FeedText(_fallback);
            else _fallback.Process(InputObject);
            return;
        }
        if (InputObject is null || _child is not { StdinOpen: true }) return;
        var bytes = InputObject.BaseObject is byte[] raw ? raw : NativeStdinBridge.RecordBytes(InputObject);
        if (!_child.WriteStdin(this, bytes))
        {
            // The program stopped reading: bash's producer dies of SIGPIPE.
            Finish();
            if (Stepped is { } standIn) standIn.Stopped(this);
            else UpstreamStop.Throw(this);
            return;
        }
        _child.PumpAvailable(this);
    }

    /// <summary>The record's text, a string for every line; only a last piece without its line end stays a record that says so.</summary>
    private void FeedText(SteppablePipeline command)
    {
        string text = BashRuntime.RecordBytes(InputObject);
        int start = 0;
        for (int end; (end = text.IndexOf('\n', start)) >= 0; start = end + 1) command.Process(text[start..end]);
        if (start < text.Length) command.Process(BashRuntime.BytesRecord(text[start..]));
    }

    protected override void EndProcessing()
    {
        if (_finished && _child is null) return;
        if (_fallback is not null)
        {
            // No AdoptLastExitCode: PowerShell publishes the program's status after this returns, and it stands as a
            // status set by no cmdlet (BashCmdlet); reading it here took the stage ahead's.
            _fallback.End();
            return;
        }
        Finish();
    }

    protected override void StopProcessing()
    {
        _child?.Kill();
        _fallback?.Dispose();
    }

    protected override void DisposeResources()
    {
        _child?.Dispose();
        ReleaseOwnStdin();
        _fallback?.Dispose();
    }

    /// <summary>
    /// Runs the program on the host's terminal when this is a command word (<see cref="HostTerminal"/>) whose stderr is
    /// not merged into a pipe and <see cref="HostTerminalLookup.TryRun"/> takes it. False: start it as before.
    /// </summary>
    private bool TryRunOnHostTerminal(string path, List<string> args, bool merge)
    {
        if (!HostTerminal || merge) return false;
        if (!HostTerminalLookup.TryRun(this, Name, path, args)) return false;
        _finished = true;
        return true;
    }

    private void StartProgram(string path, List<string> args, bool merge)
    {
        try
        {
            // Inside the try: a batch file's command line refuses an argument cmd.exe cannot pass on (a line break).
            var psi = ProgramStartInfo(this, path, args);
            // Piped input is fed to it; otherwise it reads the process stdin, as a program PowerShell starts does.
            // Not merged, its stderr goes through this cmdlet's error stream (StreamingChildProcess).
            bool piped = MyInvocation.ExpectingInput;
            // Outside the foreground (a background job, env's command) the process stdin is the foreground's: such a
            // program reads its own compound stdin (a job's top level: end of input, as bash's /dev/null) through a
            // pipe of its own, never by a swap of the process stdin (NativeStdinBridge.Enter refuses it there); a stdin
            // the shell reads too has one pipe for all its programs (NativeStdinBridge.ForChild).
            if (!piped && PsBash.Core.ScalarOverlay.Current is not null
                && NativeStdinBridge.ForChild(SharedStdin.Get(SessionState)) is { } own)
                _ownStdin = own;
            _shellStdin = piped || _ownStdin is not null ? null : JobStdin(SessionState);
            bool feeds = piped || _shellStdin is not null;
            _child = BashRuntime.StartChildProcessStreaming(psi, keepStdinOpen: feeds,
                new ChildStdioMode(MergeStderr: merge, InheritStdin: !feeds,
                    InheritStderr: (ExactOutput || PipedInput) && !merge && StderrMerge.ErrorsGoToConsole(this),
                    Stdin: _ownStdin?.ChildStdin),
                ChildOutputForm.For(this, ExactOutput));
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            ReleaseOwnStdin();
            // Found but not runnable (bash: "cannot execute", 126).
            FileSystemHelpers.WriteBashError(this, ShellDiagnostic.Prefix(SessionState) + $"{Name}: {ex.Message}");
            FileSystemHelpers.SetLastExitCode(this, 126);
        }
    }

    /// <summary>
    /// The stdin a program started in a job runspace reads when nothing is piped to it: the shell's shared stdin (a nested
    /// shell's pipe, <c>bash -c 'prog' &lt;&lt;&lt; hi</c>; a compound's). The process stdin is the host's, never this shell's,
    /// and NativeStdinBridge, which hands it over in the foreground, is process-wide. Null: the process stdin, as before.
    /// Only a cursor whose wait can be cancelled: the feed must end when the program does, read or not.
    /// </summary>
    internal static PsBash.Core.StdinCursor? JobStdin(SessionState state)
        => PsBash.Core.ScalarOverlay.CurrentJob is not null && SharedStdin.Get(state) is PsBash.Core.StdinCursor { CanCancelWait: true } cursor
            ? cursor : null;

    /// <summary>
    /// Moves the shell's stdin into the program, record by record, until it ends or the program exits; what the program
    /// did not take stays in the cursor, except a record it was handed and never read.
    /// </summary>
    private void FeedShellStdin(PsBash.Core.StdinCursor stdin)
    {
        var child = _child!;
        using var exited = new CancellationTokenSource();
        child.CancelOnExit(exited);
        try
        {
            while (!Stopping && stdin.TryDequeue(exited.Token, out var record))
            {
                var bytes = record is PSObject { BaseObject: byte[] raw } ? raw : record as byte[] ?? NativeStdinBridge.RecordBytes(record);
                if (!child.WriteStdin(this, bytes)) return;
                child.PumpAvailable(this);
            }
        }
        catch (OperationCanceledException) { }
        finally { child.CloseStdin(); }
    }

    private void Finish()
    {
        if (_child is null || _finished) return;
        if (_shellStdin is { } shellStdin)
        {
            _shellStdin = null;
            FeedShellStdin(shellStdin);
        }
        _finished = true;
        int exitCode;
        try { exitCode = _child.Complete(this); }
        finally { ReleaseOwnStdin(); }
        if (Stopping) return;
        FileSystemHelpers.SetLastExitCode(this, exitCode);
    }

    /// <summary>The program is gone: what it left of its own stdin goes back to the compound's (NativeStdinBridge.Exit).</summary>
    private void ReleaseOwnStdin()
    {
        var own = _ownStdin;
        _ownStdin = null;
        own?.Exit();
    }

    /// <summary>
    /// Whether a program started now must get its environment from ps-bash (<see cref="BashVariableStore.ApplyTo"/>)
    /// rather than from PowerShell's launcher, which copies the process environment: in a background job (its scalars
    /// are its own store) and in a session that holds secrets (they are never in the process environment). A session with a
    /// host's store and no secrets keeps the launcher its host chose.
    /// </summary>
    internal static bool OwnsEnvironment
        => PsBash.Core.ScalarOverlay.CurrentJob is not null || PsBash.Core.ShellSecrets.Current is not null;

    /// <summary>Whether ps-bash starts this session's programs itself: for their environment (<see cref="OwnsEnvironment"/>),
    /// or because PowerShell would start them in another folder than the session's (one its location could not enter, or one
    /// that is gone).</summary>
    internal static bool OwnsLaunch(SessionState session)
        => OwnsEnvironment || SessionDirectory.MayBeAhead || SessionDirectory.WouldStartElsewhere(session);

    /// <summary>
    /// For a cmdlet that runs a command by name (<c>env</c>, <c>xargs</c>, <c>find -exec</c>, <c>command</c>): the program
    /// path to run through <see cref="RunMerged"/> when the cmdlet's stderr goes down the pipeline
    /// (<see cref="StderrMerge.Redirected"/>: merged, or split off to a file or <c>/dev/null</c>), the cmdlet runs in a
    /// background job, a session holding secrets or a folder PowerShell cannot enter (<see cref="OwnsLaunch"/>), PowerShell would rewrite one of
    /// <paramref name="args"/> (<see cref="ProgramArguments"/>), the program needs exact bytes
    /// (<see cref="PsBash.Core.ProcessScalars.ChildNeedsExactBytes"/>), or the program is a batch file
    /// (<see cref="PsBash.Core.Runtime.Processes.BatchFile"/>), and
    /// <paramref name="name"/> is a program the OS starts as it is; null otherwise (run it by name as before, where the
    /// lookup hook gives a <c>#!</c> script or a document <see cref="PsBash.Core.ProgramFile"/>'s stand-in).
    /// </summary>
    internal static string? MergedProgramPath(PSCmdlet cmdlet, string name, IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        // In a background job always: PowerShell would start it with the process environment, not the job's scalars.
        if (string.IsNullOrEmpty(name)) return null;
        // Likewise when its output is written as bytes (ChildOutputForm) or its environment or argv has a value
        // PowerShell's launcher would turn into U+FFFD (NativeRunner): `xargs prog` over input with an invalid byte,
        // `find -exec prog {}` over such a name.
        bool ours = StderrMerge.Redirected(cmdlet) || ChildOutputForm.WrittenAsBytes(cmdlet)
            || OwnsLaunch(cmdlet.SessionState) || ProgramArguments.Rewritten(cmdlet, args)
            || PsBash.Core.ProcessScalars.ChildNeedsExactBytes(args);
        // Off Windows there is no batch file: no lookup unless the program is ours to start anyway.
        if (!ours && !OperatingSystem.IsWindows()) return null;
        try
        {
            if (ProgramPaths.Own(cmdlet.SessionState, name) is { } own) return ProgramPaths.StandIn(own, name) is null ? own : null;
            return ProgramLookup.Find(cmdlet, name) is { } app && (ours || IsBatchFile(app.Path))
                ? app.Path
                : null;
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            return null;
        }
    }

    /// <summary>
    /// Run program <paramref name="path"/> with its output streamed through <paramref name="cmdlet"/>, and return its exit
    /// status: ONE pipe for its stdout and stderr when <see cref="StderrMerge.JoinsStdout"/> (<see cref="ChildStdio"/>),
    /// else its stderr through the cmdlet's error stream, where the redirect downstream picks it up. Its stdin is <paramref name="input"/>'s
    /// records when given, else the process stdin when <paramref name="inheritStdin"/>, else empty (xargs:
    /// <c>/dev/null</c>). It starts in the session's folder. A program that cannot be started throws, as running it
    /// through PowerShell would.
    /// </summary>
    internal static int RunMerged(PSCmdlet cmdlet, string path, IEnumerable<string> args, bool inheritStdin,
        IEnumerable<object?>? input = null)
    {
        var psi = ProgramStartInfo(cmdlet, path, args);
        using var child = BashRuntime.StartChildProcessStreaming(psi, keepStdinOpen: input is not null,
            new ChildStdioMode(MergeStderr: StderrMerge.JoinsStdout(cmdlet), InheritStdin: input is null && inheritStdin,
                InheritStderr: StderrMerge.ErrorsGoToConsole(cmdlet)),
            ChildOutputForm.For(cmdlet, exact: false));
        if (input is not null)
        {
            foreach (var record in input)
            {
                if (record is null) continue;
                var pso = PSObject.AsPSObject(record);
                var bytes = pso.BaseObject is byte[] raw ? raw : NativeStdinBridge.RecordBytes(pso);
                if (!child.WriteStdin(cmdlet, bytes)) break; // it stopped reading: the rest is dropped
            }
        }
        return child.Complete(cmdlet);
    }

    internal static ProcessStartInfo ProgramStartInfo(PSCmdlet cmdlet, string path, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo { FileName = path, UseShellExecute = false };
        if (IsBatchFile(path))
        {
            // cmd.exe parses a batch file's command line itself: the C runtime quoting of ArgumentList does not hold
            // there. Throws for an argument cmd.exe cannot pass on (a line break), before anything starts.
            psi.FileName = PsBash.Core.Platform.SystemTools.WindowsCommandProcessor;
            psi.Arguments = PsBash.Core.Runtime.Processes.BatchFile.Arguments(path, args as IReadOnlyList<string> ?? args.ToList());
        }
        else
        {
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        SessionDirectory.StartIn(psi, cmdlet.SessionState);
        return psi;
    }

    /// <summary>The arguments as a program receives them: arrays spread, each value as text.</summary>
    internal static List<string> FlattenArguments(object?[]? arguments)
    {
        var list = new List<string>();
        if (arguments is null) return list;
        foreach (var a in arguments) Add(list, a);
        return list;

        static void Add(List<string> list, object? value)
        {
            var v = value is PSObject pso ? pso.BaseObject : value;
            switch (v)
            {
                case null:
                    return;
                case string s:
                    list.Add(s);
                    return;
                case IEnumerable items when v is not IDictionary:
                    foreach (var item in items) Add(list, item);
                    return;
                default:
                    list.Add(LanguagePrimitives.ConvertTo<string>(value));
                    return;
            }
        }
    }

    internal static bool IsBatchFile(string path) => PsBash.Core.Runtime.Processes.BatchFile.Is(path);
}
