using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// Pipelines: the stages, each in the shell bash gives it, and the status the pipeline leaves. Running one in a single
// cmdlet: PsEmitter.FusedPipeline.cs. The stdin of a stage: PsEmitter.Stdin.cs.
public static partial class PsEmitter
{
    /// <summary>Above 0 while the last stage of a pipeline is emitted under <c>shopt -s lastpipe</c>.</summary>
    [ThreadStatic] private static int _lastpipeStageDepth;

    /// <summary>
    /// The command an <c>exec</c> pipe stage runs (<c>exec cmd</c>, <c>builtin exec cmd</c>, <c>command exec -- cmd</c>), or
    /// null for any other stage. A function named exec is called instead (the bare word only: the wrappers skip it).
    /// </summary>
    private static Command.Simple? PipeStageExecCommand(Command.Simple s)
    {
        int at = 0;
        while (at < s.Words.Length && GetLiteralValue(s.Words[at]) is "builtin" or "command") at++;
        if (at > 0 && at < s.Words.Length && GetLiteralValue(s.Words[at]) == "--") at++;
        if (at >= s.Words.Length || GetLiteralValue(s.Words[at]) != "exec") return null;
        if (at == 0 && (_definedFunctions?.Contains("exec") == true || _unitFunctions?.Contains("exec") == true)) return null;
        return ExecCommandOf(s with { Words = s.Words.RemoveRange(0, at) });
    }

    /// <summary>True for a literal <c>shopt -s ... lastpipe</c>, false for <c>shopt -u ... lastpipe</c>, else null.</summary>
    private static bool? LastpipeShoptValue(Command.Simple c)
    {
        if (c.Words.Length < 3 || GetLiteralValue(c.Words[0]) != "shopt") return null;
        bool? set = null, named = false;
        for (int k = 1; k < c.Words.Length; k++)
        {
            switch (GetLiteralValue(c.Words[k]))
            {
                case "-s": set = true; break;
                case "-u": set = false; break;
                case "lastpipe": named = true; break;
            }
        }
        return named == true ? set : null;
    }

    /// <summary>
    /// A SIMPLE command can still emit a PowerShell statement LIST — the runtime-`eval`
    /// block (`$__psbash_eval_src = …; …; Invoke-Expression …`), an env-pair prefix
    /// (`$env:X = "1"; cmd`), a `cd` rewrite. None of those is a valid bare pipeline
    /// segment, so `eval "find …" | sort` failed with "An empty pipe element is not
    /// allowed". <see cref="IsCompoundPipelineStage"/> already handles loops / groups /
    /// conditionals; this covers the statement-list SIMPLE commands it does not see.
    /// `&amp; { … }` (not `$( … )`) keeps the stage streaming, and its child scope
    /// matches bash, which runs every pipe stage in its own subshell.
    /// <para>
    /// The wrap hands its statements NO input: a block's <c>$input</c> reaches no command inside it. It is for a stage
    /// that is not fed (the first stage, a pipefail stage already fed by its own wrapper); a FED stage whose text is
    /// <see cref="IsUnpipeableStage"/> is re-emitted in a stdin scope instead (TryEmitInputRedirect, EmitSimplePipeStage).
    /// REGRESSION: <c>( exec cat &lt; &lt;(echo q3) )</c> became <c>... | &amp; { Invoke-BashCat; return }</c> and printed nothing.
    /// Guard: UnpipeableFedStageGuardTests.
    /// </para>
    /// </summary>
    private static string WrapPipelineStageIfStatementList(string emitted) =>
        IsUnpipeableStage(emitted) ? $"& {{ {emitted} }}" : emitted;

    /// <summary>
    /// True when <paramref name="emitted"/> is no pipe element: a statement list (<c>Invoke-BashCat; return</c>, an env
    /// prefix's save/restore) or a <c>$( ... )</c> EXPRESSION (<c>return</c> outside a function, <c>true</c>), which PowerShell
    /// allows only as a pipeline's first element (<c>echo x | return 3</c> failed the parse of the whole script).
    /// A dot-sourced block with statements (<c>. { a; b }</c>) counts too: its statements never see the block's input.
    /// Only a <c>; </c> at depth 0 makes a statement list (<see cref="PsBuild.IsPipeElement"/>): one nested in an argument
    /// (<c>Invoke-BashHead -n $($__psbash_av = ...; ...)</c>, a <c>&lt;( )</c> body) does not. REGRESSION: taken for one,
    /// the reader was re-emitted unfed (<c>set -u; head -n $((n+1)) &lt; f</c> printed nothing), and as a pipefail stage it
    /// was wrapped in <c>&amp; { }</c>, whose statements never saw the stage's records.
    /// </summary>
    private static bool IsUnpipeableStage(string emitted) =>
        !PsBuild.IsPipeElement(emitted)
        || emitted.StartsWith(". {", StringComparison.Ordinal) && PsBuild.HasUnquotedStatementSeparator(emitted);

    [ThreadStatic] private static int _timeDepth;

    /// <summary>A stage of the pipeline being emitted seeds its status (<see cref="SeedStageStatus"/>).</summary>
    [ThreadStatic] private static bool _stageSeedUsed;

    /// <summary>
    /// THE start of every pipe stage whose body is shell code (a compound command, a subshell, a function or eval stage):
    /// bash runs each stage in a subshell that begins with the status from before the pipeline, so a bare <c>exit</c>
    /// or <c>return</c> there, or <c>$?</c>, sees it (<c>false; { exit; } | cat</c>: PIPESTATUS <c>1 0</c>). The stages of
    /// a PowerShell pipeline start interleaved, and the ones ahead had reset <c>$LASTEXITCODE</c> (a cmdlet's start,
    /// <c>Invoke-BashPipeStage</c>) or set it (<c>true; false | { exit; }</c>) by the time a stage's body ran.
    /// <see cref="EmitPipeline"/> captures the status before the pipeline starts (<see cref="PsBuild.WithPipeEntryStatus"/>).
    /// </summary>
    private static string SeedStageStatus()
    {
        _stageSeedUsed = true;
        return PsBuild.SeedStageStatus;
    }

    /// <summary>
    /// Set by <see cref="EmitStatementBody"/> for a pipeline at a statement position where <c>set -e</c> is armed
    /// (not a condition, an <c>&amp;&amp;</c>/<c>||</c> operand or a negation); <see cref="EmitPipeline"/> takes it.
    /// </summary>
    [ThreadStatic] private static bool _pipelineAtArmedStatement;

    /// <summary>
    /// The compound stages being emitted belong to such a pipeline: bash runs each in a subshell that inherits
    /// <c>-e</c>, so a failure in it ends that stage (<see cref="EmitCompoundStage"/>).
    /// </summary>
    [ThreadStatic] private static bool _armedStages;

    /// <summary>The variable holding the errexit suppression as it was before the armed pipeline being emitted.</summary>
    [ThreadStatic] private static string? _armedBase;
    [ThreadStatic] private static bool _armedBaseUsed;
    [ThreadStatic] private static int _armedBaseDepth;

    /// <summary>A stage's text with its armed pipeline's suppression lifted (<see cref="PsBuild.ErrexitLifted"/>).</summary>
    private static string LiftArmedStage(string stage)
    {
        _armedBaseUsed = true;
        return PsBuild.ErrexitLifted(stage, _armedBase!);
    }

    private static string EmitPipeline(Command.Pipeline pipeline)
    {
        // `time [-p] pipeline`: emit the pipeline itself, then wrap it in the timing report.
        if (pipeline.Time != PipelineTime.None)
        {
            int depth = _timeDepth++;
            try
            {
                var untimed = pipeline with { Time = PipelineTime.None };
                string text = untimed.Commands.Length == 1 && !untimed.Negated ? Emit(untimed.Commands[0]) : EmitPipeline(untimed);
                return PsBuild.Timed(text, pipeline.Time == PipelineTime.Posix, "$__psbash_time" + depth);
            }
            finally { _timeDepth--; }
        }
        var entryScope = _inStdinScope;
        // Each stage of a real pipeline is a subshell in bash: errexit inside one never ends the script. A negated
        // statement decides its suppression at run time (EmitStatementBody); its body keeps the checks.
        bool runtimeNegation = _negationGuardedAtRuntime;
        _negationGuardedAtRuntime = false;
        bool exempt = pipeline.Commands.Length > 1 || (pipeline.Negated && !runtimeNegation);
        bool savedArmedStages = _armedStages;
        _armedStages = _pipelineAtArmedStatement && _errexitSetMode && pipeline.Commands.Length > 1 && !pipeline.Negated;
        _pipelineAtArmedStatement = false;
        if (exempt) _errexitExemptDepth++;
        // Every stage starts with the status from before the pipeline (SeedStageStatus): a stage that seeded it needs that
        // status captured before the pipeline starts, and a pipeline inside a stage captures its own.
        bool savedSeedUsed = _stageSeedUsed;
        _stageSeedUsed = false;
        try
        {
            string text = EmitPipelineStages(pipeline, entryScope);
            if (_stageSeedUsed) text = PsBuild.WithPipeEntryStatus(text);
            // `shopt -s lastpipe; echo 1+1 | read -a r`: the last stage runs in the shell, and its write into an integer
            // array converts after the pipeline, as after the builtin on its own (IntegerArrayAround).
            return _scriptLastpipe && pipeline.Commands.Length > 1 && pipeline.Commands[^1] is Command.Simple lastStage
                ? IntegerArrayAround(lastStage, text) : text;
        }
        finally
        {
            _stageSeedUsed = savedSeedUsed;
            _inStdinScope = entryScope;
            _armedStages = savedArmedStages;
            if (exempt) _errexitExemptDepth--;
        }
    }

    /// <summary>
    /// <c>yes | { …; }</c> / <c>seq … | { …; }</c>: a literal-argument producer that can be unbounded, piped into a
    /// compound that opens a stdin scope. The scope reads the producer lazily from a background runspace
    /// (<see cref="PsBuild.StdinScopeLazy"/>) so a reader that stops early (<c>head -n1</c>, a lone <c>read</c>)
    /// ends the producer — a script block after a pipe would only start once the producer finished (never).
    /// Other producers keep the eager scope (<see cref="PsBuild.StdinScope"/>). Returns the emitted producer of such a
    /// two-stage pipeline (used by <c>EmitCompoundStage</c>'s stage stdin), or null for any other pipeline.
    /// </summary>
    private static string? LazyProducerText(Command.Pipeline pipeline)
    {
        if (pipeline.Commands.Length != 2 || pipeline.Negated || pipeline.Ops[0] != "|"
            || pipeline.Commands[0] is not Command.Simple producer
            || !producer.EnvPairs.IsEmpty || !producer.HereDocs.IsDefaultOrEmpty
            || !producer.Redirects.IsDefaultOrEmpty || producer.Words.IsDefaultOrEmpty
            || GetLiteralValue(producer.Words[0]) is not ("yes" or "seq"))
            return null;
        foreach (var w in producer.Words)
            if (GetLiteralValue(w) is null) return null;
        return TryEmitMappedCommand(producer, out var producerText) ? producerText : null;
    }

    // Mapped commands whose cmdlet has no pipeline-input parameter (bash ignores stdin for them too). du has one, used only
    // when its operands name stdin (StdinReaders.ShouldFeed).
    private static readonly HashSet<string> StdinIgnoringCommands = new(StringComparer.Ordinal)
    {
        "seq", "sleep", "pwd", "date", "basename", "dirname", "uname", "whoami", "hostname", "id", "echo",
        "printf", "expr", "mktemp", "readlink", "realpath", "which", "ls", "ps", "stat", "du", "touch", "mkdir", "chmod",
        "rmdir", "tree", "kill", "yes", "tput", "ping", "traceroute", "umask", "ulimit",
    };

    private static string EmitPipelineStages(Command.Pipeline pipeline, bool entryScope)
    {
        var sb = new StringBuilder();
        // pipefail script: each stage reports its own status (Invoke-BashPipeStage) into $__pf.
        bool perStage = _pipefailMode && pipeline.Commands.Length > 1;
        int stageStart = 0;
        for (int i = 0; i < pipeline.Commands.Length; i++)
        {
            // Only the FIRST stage reads the enclosing compound's stdin; every later stage reads
            // the pipe. (A compound stage re-enters a scope of its own below.)
            _inStdinScope = i == 0 && entryScope;
            if (i > 0)
            {
                var op = pipeline.Ops[i - 1];
                // `a |& b`: a's stderr records reach b as STDOUT records (PsBuild.MergeStderrIntoStdout), never as ErrorRecords,
                // whose message already holds its line's `\n` and so read as one more empty line under the record -> bytes rule.
                if (op == "|&")
                    sb.Append(PsBuild.MergeStderrIntoStdout).Append(" | ");
                else
                    sb.Append(" | ");
            }
            stageStart = sb.Length;
            // `git a |& less`, `{ git a; git b; } |& less`: the stage's stderr goes down the pipe with its stdout, so a
            // program in it runs through Invoke-BashNative (NativeMergeRunner). Transpile resets the depth after a throw.
            bool mergeStage = i < pipeline.Ops.Length && pipeline.Ops[i] == "|&";
            if (mergeStage) _stderrMergeDepth++;
            bool exactStage = i < pipeline.Ops.Length && TakesOutputAsBytes(pipeline.Commands[i + 1]);
            if (exactStage) _exactOutputDepth++;

            var cmd = pipeline.Commands[i];
            // `tail -f log | exec grep x`, `cat /dev/zero | exec head -c 5`: a stage is a subshell, so exec's command is the
            // whole stage. It runs as the stage itself, which streams; as a state-builtin stage (the subshell scope below)
            // its records were collected before it started, and an endless producer never let it start. A lastpipe stage
            // runs in the shell itself, where exec ends the shell.
            if (pipeline.Commands.Length > 1 && cmd is Command.Simple execStage
                && !(_scriptLastpipe && i > 0 && i == pipeline.Commands.Length - 1)
                && PipeStageExecCommand(execStage) is { } execCommand)
                cmd = execCommand;
            // `... | echo "[$(cat)]"`: echo ignores the pipe, but the command substitution inherits it as stdin.
            // Run the stage as `{ echo ...; }`, whose stdin scope hands the pipe to the substitution.
            if (i > 0 && cmd is Command.Simple { EnvPairs.IsEmpty: true, Words.Length: >= 1 } substStage
                && GetLiteralValue(substStage.Words[0]) is { } substName && StdinIgnoringCommands.Contains(substName)
                && !HasOwnStdin(substStage.Redirects) && substStage.HereDocs.IsDefaultOrEmpty
                && substStage.Words.Any(w => ContainsCommandSub(w.Parts)))
                cmd = new Command.BraceGroup(substStage, ImmutableArray<Redirect>.Empty);
            // Every pipe stage is a subshell (the last one too, unless lastpipe): a builtin that changes the shell's state
            // runs as `( cmd )`, whose scope saves and restores that state, hands it the pipe and ends at its exit -
            // `... | read v`, `... | set -- a b`, `... | shift`, `... | . f`, `... | eval "$c"`, `cd / | cat`, `exit 55 | (exit 44)`
            // (PIPESTATUS 55 44). REGRESSION: only read/mapfile (last stage) and exit were wrapped; `... | . f` and
            // `... | eval` leaked variables and $#, `... | shift` could not bind the pipe, `... | set -- a b` was not valid
            // PowerShell. A lastpipe stage runs in the shell itself.
            if (pipeline.Commands.Length > 1 && cmd is Command.Simple { Words.Length: >= 1 } stateStage
                && GetLiteralValue(stateStage.Words[0]) is { } stateName
                && (SubshellStageBuiltins.Contains(stateName)
                    || stateName is "builtin" or "command" && WrappedCommandName(stateStage) is { } wrappedState && SubshellStageBuiltins.Contains(wrappedState))
                && !(_scriptLastpipe && i > 0 && i == pipeline.Commands.Length - 1))
                cmd = new Command.Subshell(stateStage, ImmutableArray<Redirect>.Empty, KeepsLoopLevel: true);
            // `... | cat 3>f`, `... | cat {v}>f`: a descriptor of the command's own is opened around it and put back after it
            // (WithScopedHighFds, FdOpensGated), which only the command's own emission does. REGRESSION: a later stage's
            // redirect tail wrote `3>` as PowerShell's warning stream, so a failed open was a raw .NET error that escaped
            // `2>`, and a good one wrote nothing. As `{ cmd; }` the group's stdin scope hands it the pipe.
            if (i > 0 && cmd is Command.Simple fdStage && OpensDescriptorsAroundItself(fdStage))
                cmd = new Command.BraceGroup(fdStage, ImmutableArray<Redirect>.Empty);
            // Every pipe stage is a subshell: a lexical `break` must not reach the enclosing loop through the stage's script
            // block (a lastpipe stage runs in the shell itself). A compound stage starts with no loop (bash warns); a simple
            // stage, at any position, keeps the loop level, so `eval break | cat` and `echo q | break` end only that stage
            // (silently; with no loop around it the break warns). A later simple stage that runs a loop jump is a subshell
            // (SubshellStageBuiltins), which gives it the scope to end. REGRESSION: `echo q | break` in a loop warned.
            bool lastpipeHere = _scriptLastpipe && i > 0 && i == pipeline.Commands.Length - 1;
            string? wholePipelineText = null;
            // Each stage of a real pipeline is a nested emission scope (EmitterScope): a return it emits leaves the stage.
            WithLoopBarrier(pipeline.Commands.Length > 1 && !lastpipeHere,
                pipeline.Commands[i] is Command.Simple && !LoopControlWarnsHere ? LoopBarrierKind.EndsSubshell : LoopBarrierKind.Warn,
                () =>
                {
                    if (pipeline.Commands.Length == 1) { EmitStage(); return 0; }
                    var stageScope = EmitterScope.Enter();
                    try { EmitStage(); } finally { stageScope.Restore(); }
                    return 0;
                });
            if (mergeStage) _stderrMergeDepth--;
            if (exactStage) _exactOutputDepth--;
            // A read loop that ran its lazily read producer itself is the whole pipeline (set inside EmitStage).
            if (wholePipelineText is not null) return wholePipelineText;
            void EmitStage()
            {
            if (i > 0 && cmd is Command.Simple simple)
            {
                bool isLastStage = i == pipeline.Commands.Length - 1;
                // A command that never reads stdin has no pipeline-input parameter, so PowerShell rejects the upstream
                // records (`echo a | seq 2`), and a ProcessRecord cmdlet with an empty upstream never runs (`sleep 0.1 | seq 3`).
                // Drain the input inside a block and run the command once, as bash does.
                bool ignoresStdin = simple.Words.Length >= 1 && simple.EnvPairs.IsEmpty && GetLiteralValue(simple.Words[0]) is { } stdinName
                    && StdinIgnoringCommands.Contains(stdinName)
                    // `... | du --files0-from=-`: the operands can still name the pipe.
                    && !(StdinOperands(simple) is ({ } fedName, var fedArgs) && StdinReaders.ShouldFeed(fedName, fedArgs));
                // `... | cmd < file`, `... | cmd <<< text`, `... | cmd <<EOF`: the redirect replaces the pipe as the stage's stdin, so the
                // upstream records are drained and the command runs exactly as it would on its own.
                bool ownStdin = HasOwnStdin(simple.Redirects)
                    || !simple.HereDocs.IsDefaultOrEmpty && simple.HereDocs.Any(h => h.Fd < 3);
                // A command run inside the drain block expands its words when the block runs, after the stages ahead have
                // set the status: the block starts with the status from before the pipeline (`false; true | echo $?`: 1).
                // `... | cmd < "$f"` with f=/dev/stdin reads the pipe after all: it becomes the stage's stdin scope.
                if (ownStdin)
                {
                    string own = SeedStageStatus() + WithPipeStageFeed(false, () => Emit(simple));
                    sb.Append(simple.HereDocs.IsDefaultOrEmpty && simple.Redirects.Any(MayRedirectFromStdin)
                        ? "& { " + PsBuild.StdinScope(own) + " }"
                        : PsBuild.DrainStageInput(own));
                }
                else
                {
                    string stage;
                    if (simple.EnvPairs.IsEmpty)
                        stage = EmitSimplePipeStage(simple, isLastStage);
                    else
                    {
                        // `… | VAR=v cmd`: the prefix applies to THAT stage only. Emit the bare stage, then
                        // wrap it in the save/set/restore block (which has to forward the stage's input).
                        var bare = simple with { EnvPairs = ImmutableArray<EnvPair>.Empty };
                        stage = WrapEnvPairsForPipeStage(
                            simple.EnvPairs, WithEnvShadow(simple.EnvPairs, () => EmitSimplePipeStage(bare, isLastStage)));
                    }
                    sb.Append(ignoresStdin ? PsBuild.DrainStageInput(SeedStageStatus() + stage) : stage);
                }
            }
            else if (pipeline.Commands.Length > 1 && IsCompoundPipelineStage(cmd))
            {
                // A compound command used as a pipeline stage emits PowerShell
                // *statements*, not a pipeable expression: a subshell / brace group
                // becomes `try { } finally { }`; a for/while loop becomes
                // `$__psbash_iter = 0; foreach (...) { ... }`; an `if`/`case` becomes
                // an `if`/`switch` block. None of these are a valid bare pipeline
                // segment — PowerShell rejects `foreach (...) {} | sort` with
                // "An empty pipe element is not allowed". Wrapping in `& { ... }`
                // turns the statement list into a single pipeable command, and
                // matches bash, which runs every pipe stage in its own subshell.
                // This applies at ANY position (incl. the first stage), not just i > 0.
                //
                // A compound after the first stage additionally needs the piped records
                // on its stdin: bash connects the pipe to the group's fd 0, so
                // `echo hi | { read y; ... }` reads "hi" and `{ sort; }` sorts it.
                // PowerShell's `& { }` does not feed `$input` to the commands inside, so
                // EmitCompoundStage drains it into the shared stdin queue (a stdin scope)
                // that `read` and the fed readers consume from. The body still runs
                // ONCE — bash's semantics, unlike a per-line ForEach-Object envelope.
                bool lastpipeStage = _scriptLastpipe && i > 0 && i == pipeline.Commands.Length - 1;
                string stage = EmitCompoundStage(cmd, isFirstStage: i == 0, entryScope, lastpipeStage,
                    i == 1 ? pipeline : null, out bool gated, out bool wholePipeline);
                // A read loop that pulls its lines from a lazily read producer runs the producer itself.
                if (wholePipeline) { wholePipelineText = stage; return; }
                // A streamed read loop gets the gate that stops its producer as a pipeline element of its own, in front of
                // the stage (and outside a pipefail stage wrapper, so the stop reaches this pipeline).
                if (gated)
                {
                    sb.Append(PsBuild.PipeGate).Append(" | ");
                    stageStart = sb.Length;
                }
                sb.Append(stage);
            }
            else if (pipeline.Commands.Length > 1)
                sb.Append(WrapPipelineStageIfStatementList(Emit(cmd)));
            else
                sb.Append(Emit(cmd));
            }

            // `echo "${x:?}" | head`: each stage is a subshell, so the parameter error ends only that stage.
            if (pipeline.Commands.Length > 1)
            {
                var rawStage = sb.ToString(stageStart, sb.Length - stageStart);
                // `${cmd=echo} hi | wc -l`: the stage's words are expanded in that subshell, so an assignment they make
                // stays there (bash: cmd is unset afterwards). A lastpipe stage runs in the shell itself.
                bool assigningStage = cmd is Command.Simple { Words.IsDefaultOrEmpty: false } ws && ws.Words.Any(MutatesShellState)
                    && !(_scriptLastpipe && i > 0 && i == pipeline.Commands.Length - 1);
                // `f | cat` with f a function of this script: the call runs in that subshell too, so its assignments stay
                // there and its `exit` ends only the stage (PIPESTATUS 3 0) - the scope is what catches the body's
                // run-time decided exit (PsBuild.DynamicExit). As a bare stage, `exit` in f ended the whole script.
                bool functionStage = cmd is Command.Simple { Words.IsDefaultOrEmpty: false } fs
                    && GetLiteralValue(fs.Words[0]) is { } stageName
                    && (_definedFunctions?.Contains(stageName) == true || _unitFunctions?.Contains(stageName) == true)
                    && !(_scriptLastpipe && i > 0 && i == pipeline.Commands.Length - 1);
                // The FIRST stage also takes the scope when its text can end the stage at run time: eval/source text
                // (`eval 'exit 3' | cat`, `source ./s.sh | cat` - exit, errexit and break there end only the stage), a
                // `break` that ends it, or, in a script that runs eval/source text, a command that may be a function defined
                // there (`f | cat`), which the emitter cannot tell from a program. Without the scope the run-time exit
                // (PsBuild.DynamicExit) ended the whole script.
                bool runTimeExitStage = i == 0 && cmd is Command.Simple { Words.IsDefaultOrEmpty: false } rs
                    && (GetLiteralValue(rs.Words[0]) is "eval" or "fc" or "source" or "."
                        || _runsDynamicCode && GetLiteralValue(rs.Words[0]) is { } rsName && !IsMappedCommandName(rsName) && !StateChangingBuiltins.Contains(rsName)
                        || rawStage.Contains("throw [PsBash.Cmdlets.BashSubshellExitException]", StringComparison.Ordinal)
                           && !rawStage.Contains("catch [PsBash.Cmdlets.BashSubshellExitException]", StringComparison.Ordinal));
                // `echo x | builtin read v`, `builtin cd / | cat`: a state builtin behind the `builtin`/`command` wrapper is
                // still a stage of its own (bash: a subshell), but the wrapper hid it from the forms above, so `v` and the
                // cwd leaked into the shell. A lastpipe stage runs in the shell itself.
                bool wrappedStateStage = cmd is Command.Simple { Words.Length: > 1 } wrapped
                    && GetLiteralValue(wrapped.Words[0]) is "builtin" or "command"
                    && WrappedCommandName(wrapped) is { } wrappedName && StateChangingBuiltins.Contains(wrappedName)
                    && !(_scriptLastpipe && i > 0 && i == pipeline.Commands.Length - 1);
                if (assigningStage || functionStage || runTimeExitStage || wrappedStateStage || rawStage.Contains("BashParamErrorException]::Reported", StringComparison.Ordinal)
                    && !rawStage.Contains("catch [PsBash.Cmdlets.BashParamErrorException]", StringComparison.Ordinal))
                {
                    sb.Length = stageStart;
                    // `set -e; g() { false; echo in-g; }; g | cat`: the stage inherits -e, so g ends at false. The body's
                    // errexit checks fire once the pipeline's suppression is lifted for the stage, and their run-time
                    // exit (PsBuild.DynamicExit) ends only the stage, as in a compound stage (EmitCompoundStage).
                    string Lifted(string stage) => functionStage && _armedStages ? LiftArmedStage(stage) : stage;
                    // Its body starts with the status from before the pipeline (`false; f | cat` with `f() { return; }`).
                    sb.Append(i == 0
                        ? PsBuild.ShellStateScope(SeedStageStatus() + Lifted(rawStage))
                        : "& { " + PsBuild.ShellStateGuard(SeedStageStatus() + Lifted(PsBuild.ForwardStageInput(rawStage))) + " }");
                }
            }

            if (perStage)
            {
                // The stage as emitted may be a statement list (the first stage is not wrapped above); a
                // steppable pipeline holds ONE pipeline, so such a stage becomes `& { … }` first.
                var stageText = sb.ToString(stageStart, sb.Length - stageStart);
                // The first stage may be an expression (`$(false)`), which no steppable pipeline can hold.
                stageText = i == 0 && !stageText.StartsWith("& {", StringComparison.Ordinal)
                    ? $"& {{ {stageText} }}"
                    : WrapPipelineStageIfStatementList(stageText);
                // A trailing redirection (`cat >/dev/null`) cannot be the root of a steppable pipeline (it throws a
                // NullReferenceException on Begin): run it in a script block that feeds `$input` to the stage.
                if (i > 0 && !stageText.StartsWith("& {", StringComparison.Ordinal)
                    && System.Text.RegularExpressions.Regex.IsMatch(stageText, @"\s\d?>{1,2}[&\s]?\S"))
                    stageText = $"& {{ {PsBuild.ForwardStageInput(stageText)} }}";
                sb.Length = stageStart;
                sb.Append(PsBuild.PipefailStage(i, stageText));
            }
        }

        var body = sb.ToString();
        if (perStage)
            // The pipeline's status under pipefail: the last stage that failed (0 when none did).
            body = PsBuild.PipefailPipeline(pipeline.Commands.Length, body);

        if (TryEmitFusedPipeline(pipeline, body, perStage, entryScope) is { } fused) return fused;

        if (pipeline.Negated)
            // Negate the bash exit code stored in $global:LASTEXITCODE.
            // Using $global:LASTEXITCODE (not PowerShell's $?) ensures we check the bash
            // exit code set by the runtime (e.g. Invoke-BashGrep sets it to 1 on no-match)
            // rather than PowerShell's own cmdlet-success flag.
            body += "; " + PsBuild.NegateLastStatus;

        return body;
    }

    /// <summary>
    /// One SIMPLE command as a pipe-target stage (index &gt; 0) of <see cref="EmitPipelineStages"/>, WITHOUT
    /// its env prefix (the caller wraps that). The stage's pipeline input is forwarded by any script-block
    /// wrapper the emission needs (<see cref="_pipeStageFeedsInput"/>).
    /// </summary>
    private static string EmitSimplePipeStage(Command.Simple simple, bool isLastStage)
    {
        bool savedFeed = _pipeStageFeedsInput;
        _pipeStageFeedsInput = true;
        try
        {
            // A quoted spelling of a builtin, ps-bash command or function (`| 'cat'`) is the bare stage, as in EmitSimple:
            // `printf x | 'cat'` took the native-program feed in front of Invoke-BashCat.
            simple = UnquoteBuiltinName(simple);
            // true/false as pipe targets need a cmdlet form, not a subexpression.
            // $($global:LASTEXITCODE = 0; [void]$true) cannot be a pipeline segment.
            var word0 = simple.Words.Length >= 1 ? GetLiteralValue(simple.Words[0]) : null;
            // Redirects are allowed here (e.g. `… | true 2>&1`): `true`/`false` ignore
            // stdin, so we emit Out-Null and append any redirects. Excluding the redirect
            // case sent it to the Emit fallback, which emitted the bare subexpression
            // `$($global:LASTEXITCODE = 0; [void]$true)` — not a valid pipeline segment.
            if (simple.Words.Length >= 1 && simple.EnvPairs.IsEmpty && IsConstantStatusBuiltin(simple, out _))
            {
                var noop = new StringBuilder("Out-Null");
                EmitPipeTargetRedirects(simple, noop);
                if (isLastStage || _pipefailMode)
                {
                    // Consume all piped input; `true` / `:` succeed (exit 0), `false` fails (exit 1).
                    // Out-Null is a valid pipeline cmdlet; the status is set after the pipeline.
                    noop.Append(word0 == "false"
                        ? "; $($global:LASTEXITCODE = 1; Write-Error '' -ErrorAction SilentlyContinue)"
                        : "; $global:LASTEXITCODE = 0");
                }
                return noop.ToString();
            }

            // `... | source f` / `... | . f`: the file's commands read the pipe, as eval text does.
            if (word0 is "eval" or "source" or "." && simple.EnvPairs.IsEmpty)
            {
                var evalSb = new StringBuilder(EmitEvalWithStdin(
                    () => TryEmitMappedCommand(simple, out var evalText) ? evalText : Emit(simple), dotSource: false));
                EmitPipeTargetRedirects(simple, evalSb);
                return evalSb.ToString();
            }

            if (TryEmitMappedCommand(simple, out var mapped))
            {
                var mappedSb = new StringBuilder(mapped);
                // Append any redirects from the pipe target (TryEmitMappedCommand only handles args)
                EmitPipeTargetRedirects(simple, mappedSb);
                return mappedSb.ToString();
            }

            // A non-mapped pipe target (native/external program, or a
            // PowerShell command ps-bash does not wrap) receives the
            // pipeline through PowerShell's native binder, which FORMATS
            // each object — a BashObject renders as its property table
            // ("BashText NoTrai…"), not its text. bash pipes bytes, so
            // convert every upstream object to its bash text first. This
            // is the ONE shared rule for cmdlet-output → native stdin. The
            // runtime converter decides by what the name resolves to: a
            // program gets bytes, a foreign cmdlet or function text (an object
            // with no BashText is stringified), and ps-bash's OWN cmdlets
            // (Format-Styled, …) the records unchanged
            // (ConvertToBashNativeStdinCommand; spec emitter-strategy.md
            // §Objects between stages).
            // A statement list or an expression is no pipe element, and in `& { }` its statements never see the stage's
            // records: it runs in a stdin scope, whose readers take them (as a compound stage's do, EmitCompoundStage).
            var emitted = Emit(simple);
            return IsUnpipeableStage(emitted)
                ? "& { " + PsBuild.StdinScope(WithStdinScope(true, () => WithPipeStageFeed(false, () => EmitSimpleFed(simple)))) + " }"
                : NativeStdinFeedStage(simple, emitted) + emitted;
        }
        finally { _pipeStageFeedsInput = savedFeed; }
    }

    /// <summary>
    /// A compound command as a stage of a multi-stage pipeline: <c>&amp; { … }</c>. A stage AFTER the
    /// first receives the pipe as its stdin, so it opens a stdin scope (<see cref="PsBuild.StdinScope"/>):
    /// every stdin-reading command inside — <c>sort</c>, <c>cat</c>, <c>read</c>, a native — consumes the
    /// same queue, in order. The FIRST stage keeps whatever stdin its surroundings have. The one other form is
    /// a <c>while read</c> loop whose body reads nothing: it runs per record as the records arrive
    /// (<see cref="PsBuild.StreamingReadLoopStage"/>). See emitter-strategy.md "Stage stdin".
    /// </summary>
    /// <param name="cmd">The compound command.</param>
    /// <param name="isFirstStage">True for the pipeline's first stage, which keeps its surroundings' stdin.</param>
    /// <param name="entryScope">Whether the pipeline itself runs inside a stdin scope.</param>
    /// <param name="lastpipeStage">The last stage under <c>shopt -s lastpipe</c>: it runs in the shell itself.</param>
    /// <param name="pipeline">The two-stage pipeline this is the second stage of, whose producer may be read lazily
    /// (<see cref="LazyProducerText"/>); null otherwise.</param>
    /// <param name="gated">Set when the stage is a streamed read loop, which needs <see cref="PsBuild.PipeGate"/> in front.</param>
    /// <param name="wholePipeline">Set when the returned text runs the producer of <paramref name="pipeline"/> too: it is the whole pipeline.</param>
    private static string EmitCompoundStage(Command cmd, bool isFirstStage, bool entryScope, bool lastpipeStage, Command.Pipeline? pipeline,
        out bool gated, out bool wholePipeline)
    {
        gated = false;
        wholePipeline = false;
        // bash runs every pipe stage in a subshell: `{ x=2; } | cat` must leave x alone. A Subshell stage already
        // carries its own scope; a function definition changes the function table by design here.
        // The guard, not a nested scope: the stage's own `& { }` is the scope, and it must keep its `$input`.
        string Scoped(string inner) => cmd is Command.Subshell or Command.ShFunction || lastpipeStage ? inner : PsBuild.ShellStateGuard(inner);

        // `{ exit 9; } | cat`: `exit` leaves only the stage (a subshell), as in `( exit 9 )`; the stage's `& { }` is
        // what its scoped `return` returns from. A lastpipe stage runs in the shell itself, and a function body is
        // not part of the stage.
        bool ownsExit = !lastpipeStage && cmd is not Command.ShFunction;
        string Body(Func<string>? emitBody = null)
        {
            emitBody ??= () => Emit(cmd);
            // The stage starts with the status from before the pipeline (SeedStageStatus), whatever its form.
            string emit() => SeedStageStatus() + emitBody();
            if (lastpipeStage)
            {
                // It inherits -e like any stage, and being the shell itself its failing command ends the script.
                bool lastArmed = _armedStages;
                int lastExempt = _errexitExemptDepth;
                if (lastArmed) _errexitExemptDepth = 0;
                _armedStages = false;
                _lastpipeStageDepth++;
                try
                {
                    string text = emit();
                    return lastArmed ? LiftArmedStage(text) : text;
                }
                finally { _lastpipeStageDepth--; _armedStages = lastArmed; _errexitExemptDepth = lastExempt; }
            }
            if (!ownsExit) return emit();
            var scope = EmitterScope.Enter();
            _subshellDepth++; var subRoOuter = EnterSubshellTables();
            // `{ echo one; false; echo two; } | cat` under set -e: the stage is a subshell that inherits -e, so it ends
            // at `false` (its status 1); the pipeline's status is still the last stage's. The stage's statements get
            // their errexit checks, which leave the stage's `& { }` (the scoped `return`), and the pipeline's suppression
            // is lifted for them. As in a subshell, the ERR trap runs inside only under errtrace.
            bool armed = _armedStages;
            string? armedBase = _armedBase;
            int savedExempt = _errexitExemptDepth;
            if (armed) { _errexitExemptDepth = 0; PsBuild.ErrTrapNeedsErrtrace = true; }
            // A stage that turns -e on itself (`! { set -e; false; echo x; } | cat`) gets its checks even where the
            // pipeline is exempt: the subshell's own -e applies inside it.
            else if (_errexitMode && BodySetsErrexit(cmd)) _errexitExemptDepth = 0;
            _armedStages = false;
            // A subshell starts with no loop (as EmitSubshell): `for i in 1 2; do echo x | { break; }; done` warns and
            // carries on in bash, and a `break 2` in a stage's own loop leaves that loop only. A labelled break here
            // unwound the stage's pipeline into the enclosing loop and ended it. A simple stage run as a subshell keeps the
            // stage's barrier (Command.Subshell.KeepsLoopLevel): `echo q | break` in a loop ends only the stage.
            _loopLabels = null;
            if (cmd is not Command.Subshell { KeepsLoopLevel: true }) _loopBarrier = LoopBarrierKind.Warn;
            try
            {
                string text = emit();
                if (!armed) return text;
                _armedBase = armedBase;
                return LiftArmedStage(text);
            }
            finally
            {
                scope.Restore();
                LeaveSubshellTables(subRoOuter);
                _armedStages = armed;
                _errexitExemptDepth = savedExempt;
            }
        }

        if (isFirstStage)
            return $"& {{ {Scoped(Body())} }}";

        // `producer | while read l; do ...; done` (no input redirect of its own, which would replace the pipe).
        if (cmd is Command.While { IsUntil: false } readStage && !HasOwnStdin(readStage.Redirects)
            && IsWhileRead(readStage.Cond, out var readVars, out var readOptions))
        {
            // A body that reads nothing: the loop handles each record as it arrives (a process block), not the collected
            // input after the producer has finished, behind the gate that stops the producer once the loop is done
            // (EmitPipelineStages puts it in front). Its output redirects (`done > f`, `done 2>&1`) apply to that stage.
            // A body that reads the stage's stdin too (`read b`, `cat`, `head -1`, a nested read loop) must take from the
            // same cursor as the loop, in order: a process block sees one record and cannot wait for the next, so the
            // loop reads the stage's stdin scope line by line -- the pipe's records (or a lazily read endless producer).
            int depth = _loopDepth;
            string gate = "$__psbash_wg" + depth;
            bool canStream = !lastpipeStage && readStage.Redirects.All(r =>
                r.FdVar is null && r.Here is null && r.Fd is 1 or 2 && !r.Op.StartsWith('<'));
            bool stream = false;
            string loop = Body(() =>
            {
                string text = EmitWhileRead(readVars, readOptions,
                    () =>
                    {
                        if (!canStream) return WithStdinScope(true, () => Emit(readStage.Body));
                        var b = EmitReadLoopBody(readStage.Body);
                        stream = !b.Reads;
                        return b.Text;
                    },
                    () => stream ? new ReadLoopFeed(ReadLoopFeedKind.Records, "@($_)", gate + ".Done = $false") : ReadLoopFeed.Shared);
                // Pulled from the scope, the loop's own redirects wrap it inside the stage: the dot-sourced block they put
                // around it does not hide its input, which is the shared stdin, not `$input`.
                return stream ? text : ApplyCompoundRedirects(text, readStage.Redirects, stdinScope: false);
            });
            if (stream)
            {
                gated = true;
                var streamed = new StringBuilder(PsBuild.StreamingReadLoopStage(gate, "$__psbash_ws" + depth, loop,
                    begin: ReadLoopJoinerVar(depth) + " = " + PsBuild.NewReadLoopJoiner(readOptions.Raw) + "; "));
                AppendRedirectTail(streamed, readStage.Redirects);
                return streamed.ToString();
            }
            return StageStdin(Scoped(loop), out wholePipeline);
        }

        // Every other compound stage -- whatever its form -- reads the pipe through the same stdin scope: a `$( )` in an
        // arithmetic command or `[[ ]]`, a `select` prompt, a function definition's neighbours all inherit it in bash.
        return StageStdin(WithStdinScope(true, () => Scoped(Body())), out wholePipeline);

        // THE way a compound stage after the first gets the pipe as its stdin (emitter-strategy.md "Stage stdin"): the
        // stage's own block turns its pipeline input into the shared stdin cursor BEFORE any wrapper inside it (a
        // redirect's dot-sourced block, the subshell guard, a loop, a function, a `$( )`) could hide `$input`, and every
        // reader inside consumes that cursor. An unbounded literal producer (`yes`, `seq`) is read lazily instead, so a
        // stage that stops reading ends it; that text runs the producer too, so it is the whole pipeline.
        string StageStdin(string body, out bool whole)
        {
            string? lazy = pipeline is null ? null : LazyProducerText(pipeline);
            whole = lazy is not null;
            return lazy is not null
                ? $"& {{ {PsBuild.StdinScopeLazy(lazy, body)} }}"
                : $"& {{ {PsBuild.StdinScope(body)} }}";
        }
    }

    /// <summary>
    /// True for compound commands whose emission is a PowerShell statement (or
    /// statement list) rather than a pipeable expression. Such a command must be
    /// wrapped in <c>&amp; { ... }</c> when it appears as a stage of a multi-stage
    /// pipeline, or PowerShell rejects the pipe ("An empty pipe element is not
    /// allowed"). Simple commands and and-or/command lists are not included —
    /// simple commands already emit pipeable cmdlet calls, and lists never appear
    /// directly as a pipeline stage (bash grammar: a stage is compound-or-simple).
    /// </summary>
    private static bool IsCompoundPipelineStage(Command cmd) =>
        cmd is Command.Subshell or Command.BraceGroup or Command.ForIn or Command.ForArith
            or Command.While or Command.If or Command.Case or Command.ArithCommand
            or Command.ShFunction or Command.Select
            // `[[ ]]` and a bare assignment emit an expression (`$(if ...)`), which PowerShell allows only as
            // the FIRST pipeline element: `[[ a = b ]] | [[ a = b ]]` was a parse error.
            or Command.BoolExpr or Command.ShAssignment;
}
