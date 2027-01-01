using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// What a command reads: the stdin scope of a compound command, < file, <&N, here-documents and here-strings, and the feed of
// a simple command or a program from them. Whether code reads stdin at all: PsEmitter.StdinProbe.cs. Output redirects:
// PsEmitter.Redirects.cs.
public static partial class PsEmitter
{
    /// <summary>
    /// True while emitting inside a COMPOUND command's stdin scope — a compound used as a pipe stage
    /// or given <c>&lt; file</c> / <c>&lt;&lt;&lt;</c>, whose incoming data sits in
    /// <c>$global:__BashStdIn</c> (<see cref="PsBuild.StdinScope"/>). A stdin-reading simple command
    /// emitted here is fed from that queue (<see cref="EmitSimpleFed"/>). Pipe-target stages (i &gt; 0)
    /// and the body of a <c>while read</c> loop that streams <c>$input</c> reset it: their stdin is the
    /// pipe, not the shared queue. See emitter-strategy.md "Compound-command stdin".
    /// </summary>
    [ThreadStatic]
    private static bool _inStdinScope;

    /// <summary>Lexical nesting of <c>&lt; /dev/null</c> scopes (names <see cref="PsBuild.EmptyStdinScope"/>'s save variable).</summary>
    [ThreadStatic]
    private static int _emptyStdinDepth;

    /// <summary>Run <paramref name="emit"/> with <see cref="_inStdinScope"/> set to <paramref name="value"/>.</summary>
    private static string WithStdinScope(bool value, Func<string> emit)
    {
        var prior = _inStdinScope;
        _inStdinScope = value;
        try { return emit(); }
        finally { _inStdinScope = prior; }
    }

    private static string WithPipeStageFeed(bool value, Func<string> emit)
    {
        var prior = _pipeStageFeedsInput;
        _pipeStageFeedsInput = value;
        try { return emit(); }
        finally { _pipeStageFeedsInput = prior; }
    }

    private static bool HasInputRedirect(ImmutableArray<Redirect> redirects) =>
        !redirects.IsDefaultOrEmpty && redirects.Any(r => r.Fd == 0 && r.Op is "<" or "<<" or "<<<");

    /// <summary>
    /// A SIMPLE command whose stdin is not the scope's or the pipe's: an input redirection (<see cref="HasInputRedirect"/>)
    /// or <c>&lt;&amp;N</c> on a descriptor opened by <c>exec</c> (N &gt;= 3, <see cref="TryEmitFdRedirect"/>: its stdin is
    /// <c>Read-BashFd N</c>). Fed the scope's queue or the stage's pipe as well, <c>Read-BashFd</c> could not bind it
    /// (<c>{ exec 6&lt;&amp;0; cat &lt;&amp;6; }</c>, <c>echo x | cat &lt;&amp;6</c>), and a feed would have drained the stdin a later
    /// command reads. Every "does this simple command read the inherited stdin" site asks this.
    /// </summary>
    private static bool HasOwnStdin(ImmutableArray<Redirect> redirects) =>
        HasInputRedirect(redirects) || !redirects.IsDefaultOrEmpty && redirects.Any(IsDescriptorInput);

    /// <summary>
    /// <c>&lt;&amp;N</c> (N &gt;= 3, a descriptor <c>exec</c> opened) or <c>&lt;&amp;$fd</c> (known when it expands): the
    /// command's stdin is that descriptor (<c>Read-BashFd</c>, <see cref="PsBuild.DescriptorStdinScope"/>). <c>&lt;&amp;0</c>
    /// changes nothing, and <c>&lt;&amp;-</c> / <c>&lt;&amp;1</c> have no equivalent (<see cref="EmitDupRedirect"/>).
    /// </summary>
    private static bool IsDescriptorInput(Redirect r) =>
        IsDescriptorInput(r, out _)
        || (r.Fd == 0 && r.Op == "<&" && r.FdVar is null && r.Here is null
            && GetLiteralValue(r.Target) is null && IsPlainVarRefWord(r.Target));

    /// <summary>
    /// A compound command that is given its own stdin (<c>&lt; file</c>, <c>&lt;&lt;&lt;</c>, <c>&lt;&amp;N</c>) emits its
    /// body INSIDE a stdin scope; one without redirects inherits the surrounding scope unchanged.
    /// </summary>
    private static string EmitCompoundBody(ImmutableArray<Redirect> redirects, Func<string> emitBody) =>
        HasOwnStdin(redirects) ? WithStdinScope(true, emitBody) : emitBody();

    /// <summary>
    /// True while the simple command being emitted is a PIPE-TARGET stage (index &gt; 0). A stage that the
    /// emitter has to wrap in a script block (<c>&amp; { … }</c>: RC-7 splat hoisting, an env prefix) must
    /// forward the stage's pipeline input explicitly — PowerShell hands it to the block's <c>$input</c> only,
    /// never to the commands inside — so such wrappers emit <c>$input | cmd …</c> when this is set. Cleared
    /// for the body of a command / process substitution (<see cref="EmitCaptured"/>).
    /// </summary>
    [ThreadStatic]
    private static bool _pipeStageFeedsInput;

    /// <summary>Whether the code being emitted reads a stdin scope (BashTranspiler's eval entry sets it).</summary>
    internal static bool InStdinScope { get => _inStdinScope; set => _inStdinScope = value; }

    /// <summary>Numbers the save variable of each dot-sourced eval stdin scope (see <see cref="EmitEvalWithStdin"/>).</summary>
    [ThreadStatic] private static int _evalStdinSeq;

    /// <summary>
    /// An <c>eval</c> that is handed stdin (<c>... | eval "$c"</c>, <c>eval "$c" &lt;&lt;&lt; text</c>). Its emission is a
    /// statement list (the runtime block, or a static text transpiled inline), which is no pipeline element - the whole
    /// script failed to parse - and the commands in the eval text must read the piped records. Emit the eval inside a
    /// stdin scope (a static text is transpiled in it; a runtime text sees <c>$global:__BashStdIn</c> and is transpiled
    /// in it at run time) and run it in a block that turns <c>$input</c> into that scope. A pipe stage is a subshell
    /// (<c>&amp;</c>); a here-string keeps the current shell (dot-sourced, so <c>eval 'x=1' &lt;&lt;&lt; q</c> sets x).
    /// </summary>
    private static string EmitEvalWithStdin(Func<string> emitEval, bool dotSource)
    {
        var body = WithStdinScope(true, emitEval);
        return dotSource ? DotStdinBlock(body) : "& { " + PsBuild.StdinScope(body) + " }";
    }

    /// <summary>A body run in this shell with the block's pipe as its stdin scope (eval / source text fed a file).</summary>
    private static string DotStdinBlock(string body) =>
        ". { " + PsBuild.StdinScope(body, "__psbash_evin_prev" + _unitNameSalt + (++_evalStdinSeq)) + " }";

    /// <summary>
    /// Feed <paramref name="simple"/> from the enclosing compound's shared stdin when it is inside a
    /// stdin scope and is a command that reads stdin (<see cref="StdinReaders"/>): the emitted text
    /// becomes <c>feed | cmd</c>. A command that carries its own input (<c>&lt; file</c>, heredoc,
    /// env-pair prefix, or any statement-list emission) is left alone — its text is not a single
    /// pipeable element. A non-ps-bash program gets the shared stdin as its real process stdin
    /// (<see cref="PsBuild.NativeStdinScope"/>) — only when it resolves to an application, and what it
    /// does not read is put back — so a user function or a program that ignores stdin is never starved
    /// of what it would not have read, nor blocked on a stdin that never ends.
    /// </summary>
    private static string EmitSimpleFed(Command.Simple simple) => IntegerArrayAround(simple, EmitSimpleFedCore(simple));

    private static string EmitSimpleFedCore(Command.Simple simple)
    {
        var text = EmitSimple(simple);
        if (_inStdinScope) NoteStdinUse(simple);
        // A run-time command name (`$c`, `"$tool"`) may read stdin. Whether it does is known only once it resolves:
        // `-Fed` has the runtime feed the scope's queue to a reader and leave it for anything else. Piped
        // unconditionally, `printf`/`test` never ran on an empty queue and failed to bind a queued line.
        const string dynPrefix = "& (Resolve-BashCommand ";
        if (_inStdinScope && simple.EnvPairs.IsEmpty && simple.HereDocs.IsDefaultOrEmpty && !HasOwnStdin(simple.Redirects)
            && (text.StartsWith(dynPrefix, StringComparison.Ordinal) || text.StartsWith(PsBuild.ProgramRunner(exactOutput: true, pipedInput: false, records: true) + dynPrefix[2..], StringComparison.Ordinal))
            && !PsBuild.IsStatementList(text))
            return dynPrefix + "-Fed " + text.Substring(text.IndexOf(dynPrefix[2..], StringComparison.Ordinal) + dynPrefix.Length - 2);
        // The same with a splatted operand (`f() { $SH --norc "$@"; }`): the head is resolved first inside `& { ... }`.
        const string dynHoist = "& { $__bashhead = (Resolve-BashCommand -Words ";
        if (_inStdinScope && simple.EnvPairs.IsEmpty && simple.HereDocs.IsDefaultOrEmpty && !HasOwnStdin(simple.Redirects)
            && text.StartsWith(dynHoist, StringComparison.Ordinal))
            return "& { $__bashhead = (Resolve-BashCommand -Fed -Words " + text.Substring(dynHoist.Length);
        if (!_inStdinScope
            || !simple.EnvPairs.IsEmpty
            || !simple.HereDocs.IsDefaultOrEmpty
            || HasOwnStdin(simple.Redirects)
            || simple.Words.IsDefaultOrEmpty
            || StdinOperands(simple) is not ({ } name, var args)
            || !PsBuild.IsPipeElement(text)
            || (text.StartsWith("& {", StringComparison.Ordinal) && !text.StartsWith("& { $__bashsplat", StringComparison.Ordinal)))
            return text;

        // The one decision (StdinReaders.Plan; a run-time name gets it in the psm1 BashDynamicCommandBody). `command cat` /
        // `command -p sort` are planned as the command they run, which Invoke-BashCommand hands the pipeline.
        var plan = StdinReaders.Plan(name, args);
        if (plan == StdinPlan.None)
            return text;
        if (plan == StdinPlan.Pipe)
        {
            if (text.StartsWith("& { $__bashsplat", StringComparison.Ordinal))
                text = WithPipeStageFeed(true, () => EmitSimple(simple));
            return PsBuild.StdinFeed + " | " + text;
        }

        // Not `feed | prog`: probing the shared stdin before the program starts BLOCKED until a record
        // arrived or the stdin ended, so under a launcher whose stdin is an open, silent pipe (an agent's
        // shell tool) every native command hung — `git --version` included. The program gets the stdin as
        // its real process stdin instead, and the command ends when the program does.
        // REGRESSION: `command prog` and `command nosuch` were piped the feed, and hung as any program did.
        string program = name == "command" && StdinReaders.CommandTarget(args) is { } target ? target.Name : name;
        return PsBuild.NativeStdinScope(program, text);
    }

    // Heredoc: emit as @"body"@ | cmd (or @'body'@ for no-expand).
    private static bool TryEmitHereDoc(Command.Simple cmd, out string result)
    {
        if (cmd.HereDocs.IsDefaultOrEmpty)
        {
            result = "";
            return false;
        }

        // Only stdin's here-documents are here: `cmd 3<<EOF`, `exec 4<<< x`, `{v}<<EOF` are redirections of their own
        // descriptor (Redirect.Here), opened by FdOpenStep like any other.

        // When multiple heredocs exist, use the last one for stdin (bash behavior).
        var innerCmd = new Command.Simple(cmd.Words, cmd.EnvPairs, cmd.Redirects);
        // `x=$(cat) <<EOF`: there is no command to read the here-document (a command substitution in the value has the
        // shell's own stdin), so the body is dropped rather than piped into nothing.
        if (cmd.Words.IsEmpty)
        {
            result = EmitSimple(innerCmd);
            return true;
        }
        // eval / source / . run text in this shell whose commands read the here-document: a stdin scope around them
        // (`. ./f <<< "$in"` with `read l` in f; `. /dev/stdin <<< "$code"` runs it). REGRESSION: source was piped
        // into a bare `. $(...)`, so the file's commands read nothing and /dev/stdin was empty.
        if (cmd.EnvPairs.IsEmpty && RunsShellText(cmd))
        {
            string hereText = EmitHereDocLiteral(cmd.HereDocs[^1]);
            result = RedirectGroup(WithStdinScope(true, () => EmitSimple(innerCmd)), body => $"{hereText} | Emit-BashLine | {DotStdinBlock(body)}");
            return true;
        }
        // A command proven not to read stdin (`echo {a} <<<x`, `true <<EOF`, `printf hi <<<x`): the body is evaluated and
        // discarded, then the command runs on its own. REGRESSION: piped the body, a cmdlet with no pipeline input refused
        // the records ("The input object cannot be bound") and `true <<<x` (an expression) failed the whole script's parse.
        // A bare `exec <<EOF` rebinds the shell's own stdin: not this case.
        if (IsProvenStdinFreeWhateverOperands(innerCmd) && !HasInputRedirect(innerCmd.Redirects) && GetLiteralValue(cmd.Words[0]) != "exec")
        {
            result = PsBuild.DiscardHereText(EmitHereDocLiteral(cmd.HereDocs[^1]), EmitSimple(innerCmd));
            return true;
        }
        // The command is the pipe stage after the body (`body | Emit-BashLine | cmd`): any script block its emission wraps it in
        // (a splat hoist, an env prefix, the run-time exec branch of `$SH >out <<EOF`) must hand the block's input on, or the
        // command reads nothing (`f=-; cat $f <<EOF`, `$SH >stdout <<EOF` printed nothing).
        string cmdText = WithStdinScope(false, () => WithPipeStageFeed(true, () => EmitSimple(innerCmd)));
        // A real program must read the heredoc's bytes, not PowerShell's per-record `\r\n` rendering of them;
        // every other consumer keeps receiving the records as before.
        result = $"{EmitHereDocLiteral(cmd.HereDocs[^1])} | Emit-BashLine | {NativeStdinFeedOrNull(innerCmd)}{cmdText}";
        return true;
    }

    /// <summary>
    /// Render a here-doc / here-string body as a PowerShell string literal, ready to be
    /// piped through <c>Emit-BashLine</c>. Shared by the simple-command heredoc path and
    /// the compound-command <c>done &lt;&lt;&lt; "$x"</c> path so both agree on
    /// variable translation and terminator-collision escaping (<c>&lt;&lt;-</c> tab
    /// stripping is done by the parser, not here).
    /// </summary>
    private static string EmitHereDocLiteral(HereDoc hereDoc)
    {
        // A here-string is a word (bash 5.2: tilde, parameter, command and arithmetic expansion, quote removal - no
        // splitting, no globbing), expanded as an assignment value is, plus its newline (HereDoc.Word).
        if (hereDoc.Word is { } word)
            return PsBuild.HereStringValue(EmitAssignmentValue(word));
        // <<-EOF tab stripping already happened in the parser
        // (BashParser.CollectHereDocBodies), so Body is exactly what bash stores.
        string body = hereDoc.Body;
        if (hereDoc.Expand)
            body = TranslateHereDocVars(body);

        // A PowerShell here-string ends at the first line that begins with its
        // terminator (`"@` for @"..."@, `'@` for @'...'@). A heredoc body containing
        // such a line would close the string early — bash prints the line literally,
        // ps-bash threw "missing terminator". When that collision is present fall back
        // to an ordinary quoted string (whose value is identical to the here-string
        // content); otherwise keep the here-string, the readable common-case form.
        return HereStringWouldBreak(body, hereDoc.Expand)
            ? (hereDoc.Expand
                ? "\"" + EscapeForDoubleQuotedHereDocBody(body) + "\""
                : PsBuild.SingleQuote(body))
            : (hereDoc.Expand
                ? $"@\"\n{body}\n\"@"
                : $"@'\n{body}\n'@");
    }

    /// <summary>
    /// The file of a <c>&lt; file</c> redirect, as an argument for the <c>Invoke-BashCat</c> that
    /// reads it. A literal was mapped by <see cref="TransformRedirectTarget"/>; a target known only at
    /// run time (<c>&lt; $d/f</c>, d=/tmp) goes through the runtime path policy
    /// (<see cref="PsBuild.RuntimeInputFile"/>).
    /// </summary>
    /// <param name="word">The target.</param>
    /// <param name="asText">What reads it reads text, so <c>&lt; &lt;(cat f)</c> comes without f's byte-order mark, as <c>cat f | ...</c> does.</param>
    private static string EmitInputRedirectTarget(CompoundWord word, bool asText = false)
    {
        // The name is no option and no stdin: `$(< -)` and `cat < -n` read the files of those names.
        if (TryGetPureLiteralText(word.Parts, out var name) && name.StartsWith('-')) return PsBuild.SingleQuote("./" + name);
        var target = TransformRedirectTarget(WithProcessSubAsText(asText || _processSubAsText, () => EmitArgWord(word)));
        return target == "$null" || TryGetPureLiteralText(word.Parts, out _)
            ? target
            : PsBuild.RuntimeInputFile(target);
    }

    // Input redirects (< file) become "Invoke-BashCat file | cmd".
    // Special case: `< /dev/null` means "no input" — `Get-Content $null`
    // throws in PowerShell, so the command runs inside an EMPTY stdin scope
    // (PsBuild.EmptyStdinScope) where every stdin reader sees end of input.
    private static bool TryEmitInputRedirect(Command.Simple cmd, out string result)
    {
        // Only fd 0 is stdin: `exec 7<file` / `cmd 3<file` open ANOTHER descriptor and must not feed the command.
        var inputRedirect = cmd.Redirects.FirstOrDefault(r => r.Op == "<" && r.Fd == 0);
        if (inputRedirect is null)
        {
            result = "";
            return false;
        }

        // `cat 0<> f` / `echo XY 0<> f >&0`: `<>` opens f for reading and writing, creating it and never truncating it;
        // a later `>&0` / `2>&0` writes into that file (from its start). Read as `< f` once f exists.
        if (inputRedirect.ReadWrite)
        {
            int at = cmd.Redirects.IndexOf(inputRedirect);
            var plain = cmd.Redirects.Select((r, i) =>
                i == at ? r with { ReadWrite = false }
                : i > at && r.Op == ">&" && r.Fd is 1 or 2 && r.FdVar is null && GetLiteralValue(r.Target) == "0"
                    ? new Redirect("<", r.Fd, inputRedirect.Target, ReadWrite: true)
                    : r);
            TryEmitInputRedirect(cmd with { Redirects = [.. plain] }, out var fed);
            string rwTarget = EmitFileRedirectTarget(inputRedirect.Target);
            result = RedirectGroup(fed, body => ". { " + PsBuild.ReadWriteInputOpen(rwTarget, body) + " }");
            return true;
        }
        var remaining = cmd.Redirects.Remove(inputRedirect);
        var innerCmd = new Command.Simple(cmd.Words, cmd.EnvPairs, remaining);
        var target = EmitInputRedirectTarget(inputRedirect.Target, asText: ReadsStdinAsText(cmd));

        if (target == "$null")
        {
            // Dropping the redirect used to mean "no stdin"; since the launcher forwards its own stdin it
            // meant the LIVE stdin (`read x </dev/null` read a line, `eval 'prog' </dev/null` fed prog).
            // Inside the empty scope every reader is fed as in any stdin scope — natives get an OS pipe at
            // EOF — so the result is end of input, whatever surrounds the command.
            _emptyStdinDepth++;
            // Its readers read the EMPTY scope, never the surrounding one (SealedFromStdinProbe): `ssh h cmd < /dev/null`
            // in a read loop's body leaves the loop its lines, and the loop may still stream.
            // A return in it (`return 6 </dev/null`, `eval 'return 7' </dev/null`) leaves the function past the block.
            try { result = SealedFromStdinProbe(() => RedirectGroup(WithStdinScope(true, () => EmitSimpleFedCore(innerCmd)), b => PsBuild.EmptyStdinScope(b, _emptyStdinDepth))); }
            finally { _emptyStdinDepth--; }
            return true;
        }

        // `$(<file)` — bash's read-a-file shorthand: a redirect with NO command, whose
        // value is the file's contents. Emitting the usual `Invoke-BashCat f | <cmd>` with
        // an empty <cmd> produced a dangling `|` ("An empty pipe element is not
        // allowed"), which failed the parse of the whole file. With no command the
        // redirect IS the command.
        // The command is the pipe stage after the file (`Invoke-BashCat f | cmd`): fed like a here-document's command, so a
        // wrapper its emission needs (a splat hoist: `g=-; cat $g < f` read nothing) hands the file on.
        // A target that cannot be opened fails the command before it runs (bash: status 1, the command never starts).
        // Device paths (`/dev/stdin`, `/dev/zero`) are the runtime's own and always open.
        bool guarded = !(TryGetPureLiteralText(inputRedirect.Target.Parts, out var literalTarget)
                         && DevicePath.Classify(literalTarget, windows: false, out _) != DeviceKind.None);
        string? failTail = guarded ? InputFailTail(cmd.Redirects, inputRedirect) : null;
        // The redirect-failure flag is this command's own: lowered after it ran (a `$( )` in its words that failed and was
        // handled is not its failure), unless an output file of its own reports on it after the command (Invoke-BashRedirect).
        bool clearsNested = !HasOpenableRedirect(remaining);
        bool noCommand = innerCmd.Words.IsDefaultOrEmpty && innerCmd.EnvPairs.IsDefaultOrEmpty;
        if (noCommand && !guarded && DevicePath.IsStdin(literalTarget))
        {
            // A bare `< /dev/stdin` reopens the stdin the shell has and reads none of it: it is `:`, and the next command
            // gets the input. REGRESSION: `< "/dev/stdin"` read it all away. As `$(< /dev/stdin)` it reads that stdin.
            if (!ReferenceEquals(cmd, _captureBody))
            {
                result = EmitSimple(innerCmd with { Words = [NoAliasWord(":")] });
                return true;
            }
            _stdinOpaque = true;
        }
        // It reads that pipe, never a stdin scope around it (`builtin eval cat < f` in a script that reads stdin fed its
        // cat from the scope: the file was lost).
        var inner = noCommand ? "" : WithStdinScope(false, () => WithPipeStageFeed(true, () => EmitSimple(innerCmd)));
        if (inner.Length == 0)
        {
            // `$(< f)` is `$(cat f)`: Get-Content took the name as a pattern and as PowerShell's (`$(<'a[b]')` read ab).
            // Only a lone `$(< file)` reads the file out; any other bare redirect just opens it. Its other redirects
            // (`$(< f 2>/dev/null)`) still apply; emitted as a command they were an expression after a pipe.
            // Get-Content only for a device path, which it alone knows: it reads a name from PowerShell's location, and `\` in it as `/`.
            // The command's own stdin (`$(< "/dev/stdin")`) is cat's to read, never the host process's.
            string reader = guarded || DevicePath.IsStdin(literalTarget) ? "Invoke-BashCat" : "Get-Content";
            var read = new StringBuilder(ReferenceEquals(cmd, _captureBody) && !remaining.Any(r => r.Fd == 1 || r.Op is "&>" or "&>>")
                ? $"{reader} {target}" : $"{reader} {target} | Out-Null");
            if (!remaining.IsDefaultOrEmpty) AppendRedirectTail(read, remaining);
            result = read.ToString();
            // `x=$(< missing)`: reported (status 1), as for a command, before the file is read.
            if (guarded) result = InputRedirectGuarded(target, result, static r => r, failTail, clearsNested);
            return true;
        }

        // The file is the command's STDIN, which is a byte stream: `Invoke-BashCat` feeds it as exact
        // records (no CRLF/BOM rewriting, a missing final newline kept, invalid UTF-8 bytes carried as
        // escaped-byte markers — see RawBytes), where Get-Content would decode lossily and always
        // terminate the last line (`wc -c < f` was one byte high). A mapped consumer takes those records
        // as-is; a native / unmapped consumer needs their TEXT (the binder would format a record object).
        bool mappedConsumer = TryEmitMappedCommand(innerCmd, out _);
        // `. ./f < in`: the sourced commands read the file, in this shell - a stdin scope, as for a here-document
        // (EmitEvalWithStdin). REGRESSION: piped into a bare `. $(...)`, `read` in f read nothing.
        // `eval 'return 7' < f`, `return 6 < f`: a statement list too (no pipe stage: the whole script failed to parse); run
        // as source's text is, and a return in it leaves the function (RedirectGroup).
        // So is any other command whose emission is no pipe element (IsUnpipeableStage: exec's `cmd; return`, `true`'s
        // `$( )`): wrapped in `& { }` as the stage after the file, its statements never saw the file. REGRESSION:
        // `( exec cat < <(echo q3) )` printed nothing, and `( exec cat < f; echo after )` printed only "after".
        // Any other builtin emitted in place (not a mapped cmdlet) is also statements, not a command a pipe can feed:
        // `true < f` was `Invoke-BashCat f | $($global:LASTEXITCODE = 0; ...)`, and PowerShell refused the WHOLE script
        // ("Expressions are only allowed as the first element of a pipeline"). Guard: BuiltinRedirectParseabilityTests.
        if (innerCmd.EnvPairs.IsDefaultOrEmpty
            && (RunsShellText(innerCmd)
                || (GetLiteralValue(innerCmd.Words[0]) is { } builtinName
                    && (builtinName is "return" or "exit"
                        || (!mappedConsumer && BashBuiltins.Names.Contains(builtinName) && _definedFunctions?.Contains(builtinName) != true))))
            || IsUnpipeableStage(inner))
        {
            // Its readers take the file from the scope (EmitSimpleFed), not from a pipe into the statement list.
            // The file is a cursor its readers pull one record at a time (PsBuild.FileStdinScope), never a pipe into the
            // block: a block after a pipe starts only once the file was read to its end (`exec head -c 5 < /dev/zero` hung).
            // REGRESSION: emitted with EmitSimple, `set -u; head -n $((n+1)) < f` re-emitted head unfed (it printed nothing).
            var fed = WithStdinScope(true, () => WithPipeStageFeed(false, () => EmitSimpleFedCore(innerCmd)));
            string Feed(string body) => PsBuild.FileStdinScope(target, body, "__psbash_fin_prev" + _unitNameSalt + (++_evalStdinSeq));
            result = guarded ? InputRedirectGuarded(target, fed, Feed, failTail, clearsNested) : RedirectGroup(fed, Feed);
            return true;
        }
        // The command is the pipe stage after the file: one pipeline element (an expression or a statement list was fed above).
        result = mappedConsumer
            ? $"Invoke-BashCat {target} -RawStdinBytes | {inner}"
            : $"Invoke-BashCat {target} -RawStdinBytes | {NativeStdinFeedStage(innerCmd, inner)}{inner}";
        if (guarded)
            result = InputRedirectGuarded(target, result, static r => r, failTail, clearsNested);
        return true;
    }

    /// <summary>
    /// A simple command fed <c>&lt; file</c> (<paramref name="feed"/> builds the feed around its emitted
    /// <paramref name="body"/>) behind the guard that reports a file it cannot open, through <see cref="RedirectGroup(string, Func{string, string})"/>:
    /// a return in the body leaves the function (when the file cannot be opened the body never runs, nor returns).
    /// </summary>
    private static string InputRedirectGuarded(string target, string body, Func<string, string> feed, string? failTail, bool clearsNested)
    {
        return RedirectGroup(body, b =>
            PsBuild.SimpleInputRedirectGuard(target, feed(b), failTail, clearsNested));
    }

    /// <summary>
    /// <c>eval</c> / <c>source</c> / <c>.</c>, run directly or through <c>builtin</c> / <c>command</c> (an optional
    /// <c>--</c> between): text this shell runs, whose readers take the command's stdin from a scope. REGRESSION:
    /// <c>command . ./s &lt; f</c> piped the file into a bare <c>. $(...)</c>, so the sourced <c>read</c> got nothing.
    /// </summary>
    private static bool RunsShellText(Command.Simple cmd)
    {
        if (cmd.Words.IsDefaultOrEmpty) return false;
        var name = GetLiteralValue(cmd.Words[0]);
        if (name is "eval" or "source" or ".") return true;
        if (name is not ("builtin" or "command") || cmd.Words.Length < 2) return false;
        int at = GetLiteralValue(cmd.Words[1]) == "--" ? 2 : 1;
        return at < cmd.Words.Length && GetLiteralValue(cmd.Words[at]) is "eval" or "source" or ".";
    }

    /// <summary>
    /// True when <paramref name="body"/> contains a line that begins with the
    /// PowerShell here-string terminator (<c>"@</c> for an expanding heredoc,
    /// <c>'@</c> for a literal one). Such a line closes the here-string early, so
    /// the emitter must fall back to an ordinary quoted string instead.
    /// </summary>
    private static bool HereStringWouldBreak(string body, bool expand)
    {
        string terminator = expand ? "\"@" : "'@";
        int pos = 0;
        while (pos < body.Length)
        {
            int nl = body.IndexOf('\n', pos);
            int lineStart = pos;
            // A '\r' before the '\n' is part of the line, not its start.
            if (string.CompareOrdinal(body, lineStart, terminator, 0, terminator.Length) == 0)
                return true;
            if (nl < 0) break;
            pos = nl + 1;
        }
        return false;
    }

    /// <summary>
    /// Escape a heredoc body for placement inside a non-here double-quoted string
    /// while preserving the <c>@"..."@</c> expansion contract: <c>$</c> and
    /// backtick keep their here-string meaning (interpolation / escape), and only
    /// a literal <c>"</c> — which would close the ordinary string — is backtick
    /// escaped. (A body that already contains a backtick-escaped quote is a
    /// documented corner the fallback does not round-trip; the common heredoc
    /// bodies that hit this path do not.)
    /// </summary>
    private static string EscapeForDoubleQuotedHereDocBody(string body) =>
        PsBuild.EscapeDoubleQuoteMarks(body);

    /// <summary>
    /// Translate bash variable references ($VAR, ${VAR}) in heredoc body text
    /// to PowerShell equivalents ($env:VAR).
    /// </summary>
    private static string TranslateHereDocVars(string body)
    {
        var sb = new StringBuilder();
        int pos = 0;
        int len = body.Length;

        while (pos < len)
        {
            // Backslash escapes an expansion char in an unquoted heredoc: bash
            // renders \$ \` \\ as the literal char (no expansion). Emit the literal
            // backtick-escaped so the interpolating @"..."@ here-string does not
            // re-interpret it — this is also what stops `\$(cmd)` from executing.
            if (body[pos] == '\\' && pos + 1 < len)
            {
                char n = body[pos + 1];
                if (n == '$') { sb.Append("`$"); pos += 2; continue; }
                if (n == '`') { sb.Append("``"); pos += 2; continue; }
                if (n == '\\') { sb.Append('\\'); pos += 2; continue; }
                // Other \x: bash keeps the backslash literally.
                sb.Append(body[pos]); pos++;
                continue;
            }
            if (body[pos] == '$' && pos + 1 < len && body[pos + 1] == '(')
            {
                // $(...) command substitution. bash EXPANDS it in an unquoted
                // heredoc — so transpile the inner command to PowerShell and keep
                // it as a subexpression. Passing the raw `$(date)` through executed
                // it as PowerShell (Get-Date), a quoting-seam code-execution leak.
                int cclose = FindMatchingParenQuoteAware(body, pos + 1);
                if (cclose >= 0)
                {
                    sb.Append(EmitHereDocCommandSub(body[pos..(cclose + 1)]));
                    pos = cclose + 1;
                }
                else
                {
                    // Unbalanced — emit a literal, escaped `$` so nothing executes.
                    sb.Append("`$"); pos++;
                }
            }
            else if (body[pos] == '`')
            {
                // `...` command substitution — same story; a raw backtick was also
                // swallowed as a PowerShell escape, silently destroying the sub.
                int bclose = body.IndexOf('`', pos + 1);
                if (bclose >= 0)
                {
                    sb.Append(EmitHereDocCommandSub(body[pos..(bclose + 1)]));
                    pos = bclose + 1;
                }
                else
                {
                    sb.Append("``"); pos++;
                }
            }
            else if (body[pos] == '$' && pos + 1 < len && body[pos + 1] == '{')
            {
                // ${...} — find the matching (balanced) close brace so nested
                // expansions like ${x:-${y}} are captured whole.
                int close = FindMatchingBrace(body, pos + 1);
                if (close >= 0)
                {
                    string content = body[(pos + 2)..close];
                    if (IsSimpleHereDocVarName(content))
                    {
                        // Plain ${VAR} -> $env:VAR (cheap, known-good).
                        sb.Append(EmitSimpleVar(content, strict: true));
                    }
                    else
                    {
                        // Parameter expansion with an operator (${x:-fallback},
                        // ${x#pre}, ${x^^}, …). Emitting the raw content as a
                        // variable name produced $env:x:-fallback. Decompose the
                        // whole ${...} and route through the real braced-var
                        // emitter, then wrap in $(...) so it expands inside the
                        // @"..."@ here-string.
                        var parts = BashParser.DecomposeWord(body[pos..(close + 1)]);
                        sb.Append("$(");
                        sb.Append(EmitWord(new CompoundWord(parts)));
                        sb.Append(')');
                    }
                    pos = close + 1;
                }
                else
                {
                    sb.Append(body[pos]);
                    pos++;
                }
            }
            else if (body[pos] == '$' && pos + 1 < len && body[pos + 1] is (>= '0' and <= '9') or '#' or '?' or '@' or '*' or '$' or '!')
            {
                // Positional / special parameter ($1 $# $@ $* $? $$ $!): one character, `$10` is `$1` then `0`.
                sb.Append(EmitSimpleVar(body[pos + 1].ToString(), inDoubleQuote: true, strict: true));
                pos += 2;
            }
            else if (body[pos] == '$' && pos + 1 < len && IsHereDocVarStart(body[pos + 1]))
            {
                pos++; // skip $
                int start = pos;
                while (pos < len && IsHereDocVarChar(body[pos]))
                    pos++;
                string name = body[start..pos];
                sb.Append(EmitSimpleVar(name, strict: true));
            }
            else
            {
                sb.Append(body[pos]);
                pos++;
            }
        }

        return sb.ToString();
    }

    /// <summary>Index of the <c>)</c> matching the <c>(</c> at <paramref name="openParen"/>,
    /// honoring nesting and quoted/escaped spans; -1 if unbalanced.</summary>
    private static int FindMatchingParenQuoteAware(string s, int openParen)
    {
        int depth = 0;
        for (int i = openParen; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\' && i + 1 < s.Length) { i++; continue; }
            if (c == '\'')
            {
                i++;
                while (i < s.Length && s[i] != '\'') i++;
                continue;
            }
            if (c == '"')
            {
                i++;
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length) i++;
                    i++;
                }
                continue;
            }
            if (c == '(') depth++;
            else if (c == ')' && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// Transpile a heredoc-embedded command substitution (<c>$(cmd)</c> or
    /// <c>`cmd`</c>) to the newline-preserving PowerShell subexpression form.
    /// Heredoc expansion follows double-quote rules, so the STRING form
    /// (<see cref="EmitCommandSubString"/>) is correct, not the word-split array.
    /// </summary>
    private static string EmitHereDocCommandSub(string raw)
    {
        var parts = BashParser.DecomposeWord(raw);
        var sb = new StringBuilder();
        foreach (var p in parts)
            sb.Append(p is WordPart.CommandSub cs ? EmitCommandSubString(cs) : EmitWordPart(p));
        return sb.ToString();
    }

    /// <summary>Index of the <c>}</c> closing the <c>${</c> whose <c>{</c> is at <paramref name="openBrace"/>
    /// (<see cref="BashLexer.DollarBraceClose"/>: `${u:-{h}}` closes at its first `}`); -1 if unclosed.</summary>
    private static int FindMatchingBrace(string s, int openBrace) => BashLexer.DollarBraceClose(s, openBrace - 1);

    /// <summary>True when the brace content is a bare variable name (no expansion
    /// operator), so <c>${VAR}</c> can take the cheap <c>$env:VAR</c> path.</summary>
    private static bool IsSimpleHereDocVarName(string content)
    {
        if (content.Length == 0) return false;
        foreach (char c in content)
            if (!IsHereDocVarChar(c)) return false;
        return true;
    }

    private static bool IsHereDocVarStart(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_';

    private static bool IsHereDocVarChar(char c) =>
        c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or '_' or (>= '0' and <= '9');

    /// <summary>
    /// The stage that sits in front of a NON-MAPPED command to turn the upstream records into its stdin. A
    /// command word that could be a real program (<see cref="StdinReaders.Kind.Native"/>) gets
    /// <see cref="PsBuild.NativeStdinFeed"/> — the exact bytes bash would write, never PowerShell's per-record
    /// <c>\r\n</c> — which falls back to the record's text when the name turns out to be a function or alias.
    /// Anything else (a builtin, a computed command word) keeps the plain text conversion.
    /// The result ends in <c>| </c>, ready to be followed by the command.
    /// </summary>
    /// <remarks>None when <paramref name="emitted"/> takes the records themselves (<see cref="PsBuild.ProgramRunner"/>).</remarks>
    private static string NativeStdinFeedStage(Command.Simple simple, string emitted) =>
        NativeStdinFeedOrNull(simple)
        ?? (emitted.Contains(PsBuild.RunnerTakesRecords, StringComparison.Ordinal) ? "" : "ForEach-Object { Get-BashText $_ } | ");

    /// <summary><see cref="NativeStdinFeedStage"/>'s converter stage, or null when the command is not a native candidate.</summary>
    private static string? NativeStdinFeedOrNull(Command.Simple simple) =>
        !simple.Words.IsDefaultOrEmpty
        && GetLiteralValue(simple.Words[0]) is { Length: > 0 } name
        && StdinReaders.Classify(name) == StdinReaders.Kind.Native
        && !TryEmitMappedCommand(simple, out _)
            ? PsBuild.NativeStdinFeed(name) + " | "
            : null;
}
