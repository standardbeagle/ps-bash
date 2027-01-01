using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// Where a command's output goes and which descriptors it opens: the redirect tail of a simple and a compound command, the
// descriptor table, and the block a redirected body runs in (RedirectGroup). Input: PsEmitter.Stdin.cs. A command-less
// exec: PsEmitter.ExecRedirect.cs.
public static partial class PsEmitter
{
    /// <summary>
    /// Nonzero while emitting the body of a compound command whose stderr bash merges into its stdout
    /// (<c>{ ...; } 2&gt;&amp;1</c>, <c>( ... ) &amp;&gt;f</c>, a compound stage before <c>|&amp;</c>): a program inside runs through
    /// <c>Invoke-BashNative</c> (<see cref="NativeMergeRunner"/>), which gives it one pipe for stdout and stderr when the
    /// merge holds at run time.
    /// </summary>
    [ThreadStatic]
    private static int _stderrMergeDepth;

    private static bool HasOpenableRedirect(ImmutableArray<Redirect> redirects)
    {
        if (redirects.IsDefaultOrEmpty) return false;
        foreach (var r in redirects)
            if (MayFailToOpen(r) || IsUncheckedDescriptorCopy(redirects, r, out _, anyDescriptor: true)) return true;
        return false;
    }

    /// <summary>
    /// A redirect that opens a file, so it can fail with a shell diagnostic (<c>nodir/f: No such file or directory</c>):
    /// <c>&lt; &gt; &gt;&gt; &gt;| &amp;&gt; &amp;&gt;&gt;</c> and <c>&gt;&amp;word</c> (= <c>&amp;&gt;</c>). Not a dup onto a
    /// descriptor (<c>2&gt;&amp;1</c>, <c>&gt;&amp;-</c>), a here-document or here-string, or the literal <c>/dev/null</c>.
    /// </summary>
    private static bool MayFailToOpen(Redirect r)
    {
        if (r.Here is not null) return false;
        string? literal = GetLiteralValue(r.Target);
        if (literal == DevicePath.Null) return false;
        return r.Op switch
        {
            "<" or ">" or ">>" or ">|" or "&>" or "&>>" => true,
            ">&" => literal is null || !(literal == "-" || IsAllDigits(literal)),
            _ => false,
        };
    }

    /// <summary>
    /// The redirect tail the report of an input redirect that cannot be opened goes through
    /// (<see cref="PsBuild.InputRedirectFailure"/>): the stdout/stderr redirects written BEFORE <paramref name="input"/>,
    /// which bash has applied when it reaches the <c>&lt;</c> (left to right), so <c>cmd 2&gt;/dev/null &lt; missing</c>
    /// is silent and <c>cmd &gt;out &lt; missing</c> still creates <c>out</c>. Null when there are none.
    /// </summary>
    private static string? InputFailTail(IEnumerable<Redirect> redirects, Redirect input)
    {
        List<Redirect>? before = null;
        foreach (var r in redirects)
        {
            if (ReferenceEquals(r, input)) break;
            if (r.FdVar is null && r.Here is null && r.Fd is 1 or 2 && r.Op is not ("<" or "<<" or "<<<"))
                (before ??= new List<Redirect>()).Add(r);
        }
        if (before is null) return null;
        var sb = new StringBuilder();
        // Those redirects alone: a prelude in force (WithFdPrelude) would apply the ones after the failing one too.
        WithFdPrelude([], _redirectCommandName, () => AppendRedirectTail(sb, before));
        return sb.ToString();
    }

    /// <summary>The redirections of a command at statement position: a simple command's, an assignment's, a compound's.</summary>
    private static ImmutableArray<Redirect> StatementRedirects(Command cmd) => cmd switch
    {
        Command.Simple s => s.Redirects,
        Command.ShAssignment a => a.Redirects,
        _ => CompoundRedirects(cmd),
    };

    /// <summary>
    /// <c>( ... ) 7&gt;&amp;1</c>, <c>{ ...; } 3&gt;log</c>: a numbered descriptor opened for one compound command only. Left in
    /// the redirect tail it came out raw (<c>} 7&gt;&amp;1</c>), and PowerShell read the <c>&amp;</c> as its background
    /// operator: the command ran as a job, whose <c>$using:</c> rewrite broke every <c>$global:</c> assignment.
    /// Opened before the command, as <c>exec N...</c> would, and put back after it (an earlier <c>exec</c> of the same
    /// descriptor names its file again: PsBuild.ScopedDescriptors). An open that fails skips the command, is reported where
    /// fd 2 points at its place in <paramref name="all"/> and raises the open-failure flag for the statement's one check
    /// (<see cref="PsBuild.ScopedDescriptors"/>); <paramref name="clearsNested"/>: the command has no redirection of its own
    /// that reports a failed open.
    /// </summary>
    private static string WithScopedHighFds(string command, List<Redirect> highFds, IReadOnlyList<Redirect> all, bool clearsNested)
    {
        if (highFds.Count == 0) return command;
        // An open that fails (`3>&5` with 5 not open, `3>/nodir/f`) keeps the command from running and is reported where
        // fd 2 points at its place in the list: through the fd 1 / fd 2 redirects before it (InputFailTail).
        var opens = highFds.Select(r => (FdOpenStep(r, exec: false), InputFailTail(all, r))).ToList();
        return PsBuild.ScopedDescriptors(highFds.Select(r => r.Fd).Distinct(), opens, command, clearsNested);
    }

    /// <summary>
    /// THE <c>Invoke-BashExecFd</c> call that opens one redirection's descriptor (its number, or a <c>{name}</c> one the
    /// runtime allocates), for <c>exec</c> (<see cref="TryEmitExec"/>), a simple command (<see cref="WithScopedHighFds"/>,
    /// the <c>{name}</c> path) and a compound command alike: a file (<c>&lt;</c>, <c>&gt;</c>, <c>&gt;&gt;</c>,
    /// <c>&lt;&gt;</c>), a dup or close (<c>&gt;&amp;M</c>, <c>&gt;&amp;-</c>), a move (<c>N&gt;&amp;M-</c>: the dup, then, for
    /// <paramref name="exec"/>, M closed; for one command M stays open, as it is again after it), or a here-document's /
    /// here-string's text (<see cref="Redirect.Here"/>, opened as text: operator <c>&lt;&lt;&lt;</c>).
    /// REGRESSION: <c>exec {hd}&lt;&lt;EOF</c> opened a file named by the delimiter, and <c>exec 4&gt;&amp;3-</c> a file named <c>3-</c>.
    /// </summary>
    private static string FdOpenStep(Redirect r, bool exec)
    {
        string op = r.Here is null ? r.OpenOperator : "<<<";
        string target = r.Here is { } here ? "(" + EmitHereDocLiteral(here) + ")"
            // `3>$v` with v='a b': a file target that is not one word is "$v: ambiguous redirect" (Invoke-BashExecFd
            // fails the open), as for stdout (EmitFileRedirectTarget). It opened a file named `a b`.
            : r.Op is "<" or ">" or ">>" or ">|" && IsUnquotedSplitWord(r.Target) && !HasBraceExpansion(r.Target.Parts)
                ? OneWordOrAmbiguous(EmitUnquotedSplitWordArray(r.Target), r.Target)
                : EmitArgWord(r.Target);
        if (r.FdVar is { } fdVar)
            return PsBuild.ExecFdNamed(fdVar, op, target);
        if (r.Here is null && MovedFd(r) is { } from)
        {
            string dup = PsBuild.ExecFd(r.Fd, r.Op, PsBuild.SingleQuote(from.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return exec ? dup + "; " + PsBuild.ExecFdClose(from) : dup;
        }
        return PsBuild.ExecFd(r.Fd, op, target);
    }

    /// <summary>The descriptor M of a move, <c>N&gt;&amp;M-</c> / <c>N&lt;&amp;M-</c> (bash: dup M onto N, then close M); null otherwise.</summary>
    private static int? MovedFd(Redirect r) =>
        r.Op is ">&" or "<&" && GetLiteralValue(r.Target) is { Length: > 1 } t && t[^1] == '-' && TryParseDescriptor(t[..^1], out int m)
            ? m : null;

    /// <summary>A move on stdout / stderr (<c>&gt;&amp;3-</c>) as the dup it is for this command's output (the close of 3 is not modelled).</summary>
    private static Redirect AsDupWhenMove(Redirect r) =>
        r.Here is null && r.Fd is 1 or 2 && MovedFd(r) is { } m
            ? r with { Target = LiteralWord(m.ToString(System.Globalization.CultureInfo.InvariantCulture)) }
            : r;

    // Stdout-to-stderr redirects (>&2 or 1>&2). The command's stdout/stderr redirects are
    // applied by the fd model (TryAppendModelledRedirectTail) in bash's left-to-right dup
    // order — `>&2 2>/dev/null` still shows the output, `2>/dev/null >&2` discards it, `>f >&2`
    // truncates f — and stdout bound for stderr goes through PsBuild.StdoutToStderrStage, an
    // error-stream record, so redirects of an ENCLOSING command (`{ echo e >&2; } 2>/dev/null`)
    // and `2>&1` apply to it. Every other redirect (`< f`, …) stays on the command.
    private static bool TryEmitStderrRedirect(Command.Simple cmd, out string result)
    {
        result = "";
        if (!cmd.Redirects.Any(IsStdoutToStderrDup))
            return false;

        // `2<> f` too: a read-write open of fd 1 / 2 is an output target of the model (`echo XY 2<> f >&2` writes into f).
        static bool IsOutputRedirect(Redirect r) =>
            r.Fd is 1 or 2 && (r.Op is ">" or ">|" or ">>" or "&>" or "&>>" or ">&" || (r.Op == "<" && r.ReadWrite));
        var output = cmd.Redirects.Where(IsOutputRedirect).ToList();
        var innerCmd = new Command.Simple(cmd.Words, cmd.EnvPairs,
            cmd.Redirects.Where(r => !IsOutputRedirect(r)).ToImmutableArray());

        var tail = new StringBuilder();
        if (TryAppendModelledRedirectTail(tail, output))
        {
            string inner = EmitSimple(innerCmd);
            result = WithTailAfterWords(inner, _splatBlock, tail.ToString());
            return true;
        }

        // A list the model does not cover (user fds): the first `>&2` wins, as before.
        var dup = cmd.Redirects.First(IsStdoutToStderrDup);
        var rest = new Command.Simple(cmd.Words, cmd.EnvPairs, cmd.Redirects.Remove(dup));
        result = EmitSimple(rest) + PsBuild.StdoutToStderrStage;
        return true;
    }

    private static bool IsStdoutToStderrDup(Redirect r) =>
        r.Op == ">&" && r.Fd == 1 && GetLiteralValue(r.Target) == "2";

    // Arguments of `:` / `true` / `false` are ignored but still expanded (side effects
    // of `${x:=v}`, `$(cmd)`, `$((i++))`). Plain literals have no effect and are skipped
    // (so a `--help` word can never be parsed as a PowerShell operator).
    private static string EmitNoOpArgPrelude(Command.Simple cmd)
    {
        var sb = new StringBuilder();
        for (int i = 1; i < cmd.Words.Length; i++)
        {
            var lit = GetLiteralValue(cmd.Words[i]);
            if (lit is not null) continue; // a plain literal has no side effects
            bool isLast = i == cmd.Words.Length - 1;
            if (IsUnquotedSplitWord(cmd.Words[i]))
            {
                // `: $x` / `: *.txt`: the word splits / globs, and `$_` becomes the LAST resulting word.
                sb.Append("$__psbash_nv = @(").Append(EmitUnquotedSplitWordArray(cmd.Words[i])).Append("); ");
                if (isLast)
                    sb.Append("$global:BashLastArg = if ($__psbash_nv.Count) { [string]$__psbash_nv[-1] } else { ':' }; ");
                continue;
            }
            if (isLast)
            {
                sb.Append("$global:BashLastArg = [string](").Append(EmitWord(cmd.Words[i])).Append("); ");
                continue;
            }
            sb.Append("[void](").Append(EmitWord(cmd.Words[i])).Append("); ");
        }
        return sb.ToString();
    }

    /// <summary>
    /// bash performs a command's redirections even when the command writes nothing: <c>: &gt; f</c> creates
    /// or truncates f, <c>true &gt;&gt; f</c> creates it, and a target in a missing directory fails the
    /// command (<c>bash: d/f: No such file or directory</c>, status 1) before it runs. Words expand first
    /// (<see cref="EmitNoOpArgPrelude"/>), then the redirections open their targets, left to right.
    /// A target that cannot be opened leaves <c>$global:LASTEXITCODE</c> at 1 (set by the cmdlet), so the
    /// caller sets its own status to 0 BEFORE these statements and keeps the failure after them.
    /// </summary>
    private static string EmitNoOpRedirectTouches(Command.Simple cmd)
    {
        var sb = new StringBuilder();
        // Redirections apply left to right, so `2>/dev/null` silences the failure of the targets AFTER it
        // (`: 2>/dev/null > nodir/f` is quiet; `: > nodir/f 2>/dev/null` reports before the silencing).
        bool stderrSilenced = false;
        bool checkedBefore = false;
        foreach (var redirect in cmd.Redirects)
        {
            // `: >&7` / `true 2>/dev/null >&7` / `: <&7` with 7 not open: "7: Bad file descriptor" where fd 2 points at
            // that point of the list, status 1, and the later redirections are not made. The copy was skipped (status 0).
            if (IsUncheckedDescriptorCopy(cmd.Redirects, redirect, out int copied))
            {
                string check = PsBuild.DescriptorCheck(copied, InputFailTail(cmd.Redirects, redirect));
                sb.Append(checkedBefore ? PsBuild.WhileRedirectsSucceed(check) : check).Append("; ");
                checkedBefore = true;
                continue;
            }
            // `: 1<> f` opens f read-write: created when missing, never truncated - an appending open.
            bool readWrite = redirect.ReadWrite && redirect.Fd is 1 or 2 && redirect.FdVar is null;
            bool append = redirect.Op is ">>" or "&>>" || readWrite;
            bool opensFile = redirect.Op is ">" or ">>" or "&>" or "&>>"
                || (redirect.Op == ">&" && redirect.Fd == 1) || readWrite;
            if (!opensFile) continue;

            var target = EmitFileRedirectTarget(redirect.Target);
            // `/dev/null` maps to $null; `>&2` / `>&-` / `2>&1` duplicate or close a descriptor, not a file.
            if (target == "$null" || (redirect.Op == ">&" && (IsAllDigits(target) || target == "-")))
            {
                stderrSilenced |= redirect.Fd == 2 && target == "$null";
                continue;
            }
            string touch = PsBuild.TouchRedirectTarget(target, append, redirect.Force) + (stderrSilenced ? " 2>$null" : "");
            sb.Append(checkedBefore ? PsBuild.WhileRedirectsSucceed(touch) : touch).Append("; ");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Body of the `$( … )` that stands for <c>:</c> / <c>true</c> / a bare redirection: expand the
    /// arguments, set status 0, open the redirect targets, and — only when a target failed to open —
    /// flip <c>$?</c> so a following <c>||</c> / <c>if</c> sees the failure (the cmdlet already set
    /// <c>$global:LASTEXITCODE</c> to 1).
    /// </summary>
    private static string EmitNoOpSuccessBody(Command.Simple cmd)
    {
        var touches = EmitNoOpRedirectTouches(cmd);
        var sb = new StringBuilder(EmitNoOpArgPrelude(cmd));
        sb.Append("$global:LASTEXITCODE = 0; ").Append(touches);
        // The failure flip must be the LAST statement: any later successful statement would reset `$?`.
        sb.Append(touches.Length > 0
            ? "if ($global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue } else { [void]$true }"
            : "[void]$true");
        return sb.ToString();
    }

    /// <summary>
    /// <c>cmd &gt;&amp;N</c> / <c>cmd &lt;&amp;N</c> with N &gt;= 3: a descriptor opened by <c>exec</c>. The command's output
    /// is piped to <c>Write-BashFd N</c>, or its stdin is the rest of <c>Read-BashFd N</c>. N of 0-2 keeps the
    /// ordinary redirect handling.
    /// </summary>
    private static bool TryEmitFdRedirect(Command.Simple cmd, out string result)
    {
        result = "";
        if (cmd.Redirects.IsDefaultOrEmpty || cmd.Words.Length < 1 || !cmd.HereDocs.IsDefaultOrEmpty)
            return false;

        foreach (var r in cmd.Redirects)
        {
            if (r.FdVar is null && GetLiteralValue(r.Target) is null
                && (IsPlainVarRefWord(r.Target) && (r.Op == ">&" && r.Fd == 1 || r.Op == "<&" && r.Fd == 0)
                    || IsGlobWord(r.Target) && r.Op == ">&" && r.Fd == 1))
            {
                result = EmitRunTimeFdRedirect(cmd, r);
                return true;
            }
        }

        Redirect? input = null;
        var rest = ImmutableArray.CreateBuilder<Redirect>();
        foreach (var r in cmd.Redirects)
        {
            if (IsDescriptorInput(r, out _)) { input = r; continue; }
            rest.Add(r);
        }
        // `cmd >&N` is not taken out here: it is applied in order with the command's other redirections
        // (TryAppendModelledRedirectTail), so `>&3 2>&1` and `2>&1 >&3` differ as in bash.
        if (input is null)
            return false;
        IsDescriptorInput(input, out int inFd);

        var restCmd = new Command.Simple(cmd.Words, cmd.EnvPairs, rest.ToImmutable());
        string body = PipedAfterDescriptor(restCmd);
        // A command whose emission is no pipe element (`: <&3`, exec's `cmd; return`, eval text) reads the descriptor through
        // a stdin scope: after `Read-BashFd 3 |` it was an expression after a pipe, or statements that saw nothing.
        bool scoped = IsUnpipeableStage(body);
        if (scoped)
            body = DescriptorFed(restCmd, inFd.ToString(System.Globalization.CultureInfo.InvariantCulture));
        else
            body = $"Read-BashFd {inFd} | " + PsBuild.PipeStage(body);
        // N must be open when bash applies `<&N`; a closed one is reported where fd 2 points then (InputFailTail:
        // `cat 2>/dev/null <&5` is silent) and the command does not run (PsBuild.DescriptorInputGuard).
        result = RedirectGroup(body, b =>
            PsBuild.DescriptorInputGuard(inFd, b, InputFailTail(cmd.Redirects, input), dotSourced: true, clearsNested: false));
        return true;
    }

    /// <summary>
    /// <paramref name="rest"/> (the command without its <c>&lt;&amp;</c>) run with descriptor <paramref name="fdWord"/> as its
    /// stdin scope (<see cref="PsBuild.DescriptorStdinScope"/>), its readers fed from it (<see cref="EmitSimpleFed"/>).
    /// </summary>
    private static string DescriptorFed(Command.Simple rest, string fdWord) =>
        RedirectGroup(WithStdinScope(true, () => WithPipeStageFeed(false, () => EmitSimpleFed(rest))),
            b => ". { " + PsBuild.DescriptorStdinScope(fdWord, b, "__psbash_fdin_prev" + _unitNameSalt + (++_evalStdinSeq)) + " }");

    /// <summary>
    /// <paramref name="rest"/> as the stage after <c>Read-BashFd N |</c>: it reads that pipe, never the stdin scope around it.
    /// REGRESSION: in a scope (a script that reads the launcher's stdin, a group given <c>&lt; f</c>) <c>eval cat &lt;&amp;3</c>
    /// inlined to a cat fed from the scope, which dropped the descriptor's lines (and waited on a terminal's stdin).
    /// </summary>
    private static string PipedAfterDescriptor(Command.Simple rest) =>
        WithStdinScope(false, () => WithPipeStageFeed(true, () => EmitSimple(rest)));

    /// <summary>
    /// <c>cmd &gt;&amp;$fd</c> / <c>cmd &lt;&amp;$fd</c>: what the word means is known only when it expands
    /// (<c>exec {fd}&gt;f; echo hi &gt;&amp;$fd</c>). A number duplicates that descriptor (<c>Write-BashFd</c> /
    /// <c>Read-BashFd</c>, which also fail an unopened one); for output anything else is a file for both streams
    /// (<c>&gt;&amp;word</c> is <c>&amp;&gt;word</c>), for input <c>-</c> closes stdin. The word is a plain variable
    /// reference, so evaluating it again in the chosen branch has no side effect.
    /// </summary>
    private static string EmitRunTimeFdRedirect(Command.Simple cmd, Redirect dyn)
    {
        // `>& "$@"`: each element is its own word; anything but exactly one is "ambiguous redirect" (status 1, the
        // command does not run). Joined into one string it named a file `2 3 c d`.
        if (IsQuotedArrayAllWord(dyn.Target))
        {
            string one = EmitRunTimeFdRedirectCore(cmd, dyn, "$__psbFd = [string]$__psbFdW[0]; ");
            var only = ((WordPart.DoubleQuoted)dyn.Target.Parts[0]).Parts[0];
            string shown = only is WordPart.BracedVarSub b ? "\"${" + b.Name + b.Suffix + "}\"" : "\"$@\"";
            return "$__psbFdW = @(" + EmitUnquotedSplitWordArray(dyn.Target) + "); if ($__psbFdW.Count -ne 1) { "
                + PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote(shown + ": ambiguous redirect")) + "; " + PsBuild.SetStatus(1) + " } else { " + one + " }";
        }
        // `>& 1*`: the word is pathname-expanded first; one match (a file named 10) is the descriptor 10. No match keeps the
        // pattern (a file); several leave '' so the file branch reports the ambiguous redirect.
        if (IsGlobWord(dyn.Target))
            return EmitRunTimeFdRedirectCore(cmd, dyn, "$__psbFdW = @(" + EmitUnquotedSplitWordArray(dyn.Target)
                + "); $__psbFd = if ($__psbFdW.Count -eq 1) { [string]$__psbFdW[0] } else { '' }; ");
        return EmitRunTimeFdRedirectCore(cmd, dyn, "$__psbFd = [string](" + EmitWord(dyn.Target) + "); ");
    }

    private static string EmitRunTimeFdRedirectCore(Command.Simple cmd, Redirect dyn, string value)
    {
        string plain = WithExactOutput(dyn.Op == ">&", () => EmitSimple(cmd with { Redirects = cmd.Redirects.Remove(dyn) }));
        if (dyn.Op == ">&")
        {
            string file = EmitSimple(cmd with { Redirects = cmd.Redirects.Replace(dyn, dyn with { Op = "&>" }) });
            string sink = PsBuild.IsStatementList(plain) ? "& { " + plain + " }" : plain;
            return value + "if ($__psbFd -match '^[0-9]+$') { " + sink + " | Write-BashFd ([int]$__psbFd) } else { " + file + " }";
        }
        // A command that is no pipe element reads the descriptor through a stdin scope (`eval cat <&$fd`, `: <&$fd`).
        if (IsUnpipeableStage(plain))
            return value + DescriptorFed(cmd with { Redirects = cmd.Redirects.Remove(dyn) }, "$__psbFd");
        var dash = new CompoundWord(ImmutableArray.Create<WordPart>(new WordPart.Literal("-")));
        string closed = EmitSimple(cmd with { Redirects = cmd.Redirects.Replace(dyn, dyn with { Target = dash }) });
        return value + "if ($__psbFd -eq '0') { " + plain + " } elseif ($__psbFd -match '^[0-9]+$') { Read-BashFd ([int]$__psbFd) | "
            + PipedAfterDescriptor(cmd with { Redirects = cmd.Redirects.Remove(dyn) }) + " } else { " + closed + " }";
    }

    /// <summary>A word that is only variable references (<c>$fd</c>, <c>"${fd}"</c>): no operator, nothing to run.</summary>
    private static bool IsPlainVarRefWord(CompoundWord w)
    {
        static bool Ref(WordPart p) => p is WordPart.SimpleVarSub || p is WordPart.BracedVarSub { Suffix: null or "", ArgWord: null };
        return !w.Parts.IsDefaultOrEmpty && w.Parts.All(p => Ref(p) || p is WordPart.DoubleQuoted dq && dq.Parts.Length > 0 && dq.Parts.All(Ref));
    }

    /// <summary>
    /// The redirects of a builtin the emitter writes out as statements (<see cref="BashBuiltins.RunAsSource"/>,
    /// <see cref="BashBuiltins.CallStackBuiltins"/>, also through <c>builtin</c> / <c>command</c>) when one feeds its stdin
    /// (<c>&lt;</c>, <c>&lt;&gt;</c>, a here-document or here-string) or duplicates its stdout (<c>1&gt;&amp;2</c>), here-documents as
    /// compound redirects; null otherwise. A function of the name, <c>readarray</c> (a reader cmdlet) and a redirect-only
    /// <c>exec</c> (its redirects are permanent) keep their own paths, as do here-documents on descriptors 3 and up.
    /// </summary>
    private static ImmutableArray<Redirect>? InlineBuiltinStreamRedirects(Command.Simple cmd)
    {
        if (cmd.Words.IsDefaultOrEmpty || (cmd.Redirects.IsDefaultOrEmpty && cmd.HereDocs.IsDefaultOrEmpty)) return null;
        int at = 0;
        while (at < cmd.Words.Length - 1 && GetLiteralValue(cmd.Words[at]) is "builtin" or "command") at++;
        // eval / source / . keep their own stdin paths (a stdin scope named per call, as their text may nest one).
        if (GetLiteralValue(cmd.Words[at]) is not { } name
            || !(BashBuiltins.RunAsSource.Contains(name) || BashBuiltins.CallStackBuiltins.Contains(name))
            || name is "readarray" or "exec" or "eval" or "source" or "."
            || (at == 0 && _definedFunctions?.Contains(name) == true))
            return null;
        if (!cmd.HereDocs.IsDefaultOrEmpty && cmd.HereDocs.Any(h => h.Fd != 0)) return null;
        // A here-text on a builtin that reads no stdin (`true <<<x`, `cd d <<EOF`) is evaluated and dropped by the one
        // non-reader path (PsBuild.DiscardHereText), not fed through a stdin scope.
        bool hereFeeds = !cmd.HereDocs.IsDefaultOrEmpty && !IsProvenStdinFreeWhateverOperands(cmd);
        // `:` / `true` write nothing: a copy of their stdout is only checked, where the list reaches it
        // (EmitNoOpRedirectTouches: `: >&5` with 5 not open fails), never a stream.
        bool writes = at > 0 || name is not (":" or "true");
        bool stream = hereFeeds || (!cmd.Redirects.IsDefaultOrEmpty && cmd.Redirects.Any(r => r.FdVar is null
            && ((r.Fd == 0 && r.Op is "<") || (writes && r.Fd == 1 && r.Op is ">&"))));
        if (!stream) return null;
        var all = cmd.Redirects.IsDefaultOrEmpty ? ImmutableArray<Redirect>.Empty : cmd.Redirects;
        if (!cmd.HereDocs.IsDefaultOrEmpty)
            all = all.AddRange(cmd.HereDocs.Select(h => new Redirect("<<", 0, new CompoundWord(ImmutableArray<WordPart>.Empty), Here: h)));
        return all;
    }

    /// <summary>
    /// A special form's text with the command's redirect tail. A statement list (`cd`, `eval`) is grouped as `. { ... }`
    /// first, so the tail covers every statement and side effects stay in the caller's scope; a single command (`read`)
    /// takes the tail itself. Grouped, `Invoke-BashCat f | . { Invoke-BashRead w } 2>$null` read nothing: the group does
    /// not hand its pipe to the command inside (`read w &lt; f 2>/dev/null` was status 1 with w empty).
    /// </summary>
    /// <param name="emitted">The form's text.</param>
    /// <param name="words">The statements <paramref name="emitted"/> starts with that expand the command's words. They stay
    /// outside the redirected group, for bash expands the words first: <c>cd $(cmd) 2>/dev/null</c> prints cmd's errors.</param>
    /// <param name="redirects">The command's redirects.</param>
    private static string WithRedirectTailOn(string emitted, string words, ImmutableArray<Redirect> redirects)
    {
        if (words.Length > 0)
        {
            string rest = emitted[words.Length..];
            // A block that ran in the words may have left the return flag raised, and a refused redirect skips the body that
            // clears it (`h() { eval "$(f)" >nodir/x; echo on; }`).
            return RedirectGroup(rest, body => ". { " + words + (body == rest ? "" : PsBuild.GroupReturnVar + " = $false; ")
                + PsBuild.WithRedirectTail(body, tail => AppendRedirectTail(tail, redirects)) + " }");
        }
        if (!IsSingleRuntimeCommand(emitted) && emitted != _splatBlock)
            return RedirectGroup(emitted, body => PsBuild.WithRedirectTail(body, tail => AppendRedirectTail(tail, redirects)));
        var sb = new StringBuilder(emitted);
        AppendRedirectTail(sb, redirects);
        return sb.ToString();
    }

    private static string EmitRedirect(Redirect r)
    {
        var target = EmitFileRedirectTarget(r.Target);
        // An expanded file target (`2> $dir/f`, dir=/c/Users/...) is only known at run time,
        // so the literal `/c/…` rewrite above cannot see it: map it when it is evaluated.
        // fd-dup/close ops (`>&`, `<&`) take an fd number, not a path — left alone.
        if (UnixPathTranslationEnabled && r.Op is not (">&" or "<&")
            && TryGetStaticArgValue(r.Target) is null)
            target = PsBuild.RuntimeWindowsPath(target);

        return r.Op switch
        {
            // Not a PowerShell stream: `9>f.txt` / `9>$null` were literal ARGUMENTS ("hi 9>f.txt"), and `9>&1` ended in
            // PowerShell's background `&`. (A simple command opens it around itself: ScopedHighFdRedirects.)
            _ when r.Fd > 6 => $"<# ps-bash: fd {r.Fd} {r.Op} redirect ignored #>",
            // `cmd 1<<EOF`, `cmd 2<<< w`, `cmd 2< f`: input on an output descriptor has no PowerShell stream (`1<>` / `2<>`
            // are the modelled tail's).
            _ when r.Here is not null || (r.Op == "<" && r.Fd is 1 or 2) => $"<# ps-bash: fd {r.Fd} input redirect ignored #>",
            ">&" or "<&" when r.Fd > 2 && target == "0" => $"<# ps-bash: fd {r.Fd} {r.Op} redirect ignored #>",
            ">" => r.Fd == 1 ? $">{target}" : $"{r.Fd}>{target}",
            ">>" => r.Fd == 1 ? $">>{target}" : $"{r.Fd}>>{target}",
            // Every descriptor duplication / close is built by EmitDupRedirect: none is left raw, where PowerShell took the
            // `&` of `0<&3` for its background operator and ran the command as a job.
            ">&" or "<&" => EmitDupRedirect(r),
            // `&>file` / `&>>file` — redirect (or append) BOTH stdout and stderr.
            // PowerShell: `>file 2>&1` / `>>file 2>&1` (stdout to the file, then
            // stderr to wherever stdout now points).
            "&>" => $">{target} 2>&1",
            "&>>" => $">>{target} 2>&1",
            // `cmd 7<file` opens descriptor 7 FOR the command; nothing here reads it, and the raw `7<file` is a
            // PowerShell parse error ("'<' is reserved"). Stdin is untouched, as in bash.
            "<" when r.Fd > 2 => $"<# ps-bash: fd {r.Fd} input redirect ignored #>",
            _ => $"{r.Fd}{r.Op}{target}",
        };
    }

    /// <summary>
    /// THE emission of a descriptor duplication or close (<c>N&gt;&amp;M</c>, <c>N&lt;&amp;M</c>, <c>N&gt;&amp;-</c>,
    /// <c>&gt;&amp;word</c>) in a redirect tail. PowerShell has one: <c>2&gt;&amp;1</c>. A dup onto itself (<c>&lt;&amp;0</c>,
    /// <c>2&gt;&amp;2</c>) changes nothing (empty); <c>&gt;&amp;-</c> / <c>2&gt;&amp;-</c> discard; <c>&gt;&amp;file</c> is
    /// <c>&amp;&gt;file</c>. Anything else (a user descriptor, <c>1&gt;&amp;2</c> outside the modelled tail, closing stdin,
    /// a word known only at run time) is a visible no-op comment that never holds the target's text. A descriptor a
    /// command READS (<c>&lt;&amp;3</c>, <c>&lt;&amp;$fd</c>, <see cref="IsDescriptorInput(Redirect)"/>) or writes (<c>&gt;&amp;3</c>)
    /// is taken before the tail (TryEmitFdRedirect, the compound scopes). REGRESSION: <c>echo q | { X=1 cat &lt;&amp;0; }</c>
    /// emitted <c>Invoke-BashCat 0&lt;&amp;0</c>, which PowerShell ran as a background job ("The pwsh executable cannot be
    /// found ... Start-Job"). Guard: Host.Tests DupRedirectParseabilityTests.
    /// </summary>
    private static string EmitDupRedirect(Redirect r)
    {
        var word = r.FdVar is null ? TryGetStaticArgValue(r.Target) : null;
        if (word == "-")
            return r.Op == ">&" && r.Fd is 1 or 2 ? (r.Fd == 1 ? ">$null" : "2>$null")
                : $"<# ps-bash: closing fd {r.Fd} ({r.Op}-) has no PowerShell equivalent #>";
        if (word is not null && IsAllDigits(word) && int.TryParse(word, out int n))
        {
            if (n == r.Fd) return "";
            if (r.Op == ">&" && r.Fd == 2 && n == 1) return "2>&1";
            return $"<# ps-bash: fd {r.Fd}{r.Op}{n} has no PowerShell equivalent #>";
        }
        if (r.Op == ">&" && r.Fd == 1)
            return EmitRedirect(r with { Op = "&>" });
        return $"<# ps-bash: fd {r.Fd}{r.Op}word has no PowerShell equivalent #>";
    }

    /// <summary>A dup of a descriptor onto itself (<c>&lt;&amp;0</c>, <c>1&gt;&amp;1</c>, <c>2&gt;&amp;02</c>): no change.</summary>
    private static bool IsSelfDup(Redirect r) =>
        r.Op is ">&" or "<&" && r.FdVar is null && GetLiteralValue(r.Target) is { } t && IsAllDigits(t)
        && int.TryParse(t, out int n) && n == r.Fd;

    // True only for a non-empty run of ASCII digits — used to tell a numeric fd-merge
    // target (`>&2`) from a file target (`>&out.txt`).
    private static bool IsAllDigits(string s)
    {
        if (s.Length == 0)
            return false;
        foreach (char c in s)
            if (c < '0' || c > '9')
                return false;
        return true;
    }

    /// <summary>
    /// The path of a `> word` / `>> word` / `2> word` file redirect. An unquoted glob or variable is expanded like any word: exactly
    /// one result is the file (no match leaves a glob as its own text); several, or none for a variable, is "ambiguous redirect",
    /// naming the word as written (<c>$x: ambiguous redirect</c>): the <see cref="RedirectTarget.Ambiguous"/> stand-in, which
    /// fails the redirect's open (status 1, the command does not run).
    /// </summary>
    private static string EmitFileRedirectTarget(CompoundWord word)
    {
        // `> "$@"`, `> "${a[@]}"`: one word per element, so anything but exactly one is ambiguous too.
        // `> two-$star`: a variable glued to text is split and pathname-expanded too (star='*' writes two-bar).
        if (IsUnquotedSplitWord(word) && !HasBraceExpansion(word.Parts))
            return OneWordOrAmbiguous(EmitUnquotedSplitWordArray(word), word);
        // `> a-{one,two}`: brace expansion gives several words, also an ambiguous redirect (the array reached -Path).
        if (!word.Parts.IsDefaultOrEmpty && word.Parts.Any(p => p is WordPart.BracedTuple or WordPart.BracedRange))
            return OneWordOrAmbiguous(EmitArgWord(word), word);
        return EmitGuardedTarget(word);
    }

    /// <summary>The single word <paramref name="words"/> expands to, else the ambiguous-redirect stand-in naming <paramref name="word"/>.</summary>
    private static string OneWordOrAmbiguous(string words, CompoundWord word)
        => "$(& { $__rt = @(" + words + "); if ($__rt.Count -eq 1) { $__rt[0] } else { [PsBash.Core.RedirectTarget]::Ambiguous("
           + PsBuild.SingleQuote(WordAsWritten(word)) + ") } })";

    private static string TransformRedirectTarget(string target)
    {
        if (target == DevicePath.Null)
            return "$null";
        if (target.StartsWith("/tmp/"))
            return PsBuild.TempPath(target[5..]);
        if (TryTranslateMsysDrivePath(target, out var translated))
            return translated;
        return target;
    }

    /// <summary>
    /// True when unix-path translation is opted in via <c>PSBASH_UNIX_PATHS=1</c>
    /// (set by the Shell layer from the <c>--unix-paths</c> CLI flag). Off by
    /// default so direct ps-bash users don't get surprise path rewrites; on for
    /// wrappers (Claude Code, OpenCode) that emit unix-shaped paths assuming a
    /// POSIX filesystem.
    /// </summary>
    private static bool UnixPathTranslationEnabled
        => Environment.GetEnvironmentVariable("PSBASH_UNIX_PATHS") == "1";

    /// <summary>
    /// Translate a unix-style drive path (<c>/c/Users/...</c>, <c>/mnt/c/...</c>)
    /// into a Windows path (<c>C:\Users\...</c>) when translation is enabled, using
    /// the shared <see cref="WindowsPath"/> mapper. Applied uniformly to redirect
    /// targets, command operands (<see cref="TransformWordPath"/>), and <c>cd</c>
    /// targets (<see cref="EmitCd"/>) so an absolute drive path resolves the same
    /// way everywhere — otherwise <c>cat /c/x</c> / <c>cd /c/x</c> resolve
    /// <c>/c/x</c> against the current drive and become <c>C:\c\x</c>.
    /// </summary>
    private static bool TryTranslateMsysDrivePath(string path, out string windowsPath, bool allowBareDriveRoot = false)
    {
        // A bare `/x` (one letter, nothing after) is a Windows switch as an operand
        // (`cmd /c`, `robocopy /e`, `taskkill /f`), never a drive. Like MSYS, only `/x/...` is
        // converted; `cd /c` (the one place a bare root is unambiguous) opts in.
        bool bareSwitch = !allowBareDriveRoot && path.Length == 2 && path[0] == '/';
        if (!bareSwitch && !_operandsAreText && UnixPathTranslationEnabled && WindowsPath.TryMapUnixDrivePath(path, out windowsPath))
            return true;
        windowsPath = path;
        return false;
    }

    private static void EmitPipeTargetRedirects(Command.Simple cmd, StringBuilder sb)
    {
        if (cmd.Redirects.IsEmpty) return;
        AppendRedirectTail(sb, cmd.Redirects);
    }

    /// <summary>
    /// Append a command's redirect tail to <paramref name="sb"/>. Stdout/stderr redirects are
    /// modelled as bash applies them — left to right, per fd, LAST one wins — by
    /// <see cref="TryAppendModelledRedirectTail"/>: every FILE target goes through one
    /// <c>Invoke-BashRedirect</c> stage (stderr via a <c>2&gt;&amp;1</c> merge, so it is written
    /// byte-faithfully, not by PowerShell's CRLF/cmdlet-prefixed native <c>2&gt; f</c>), and only
    /// <c>$null</c> / the <c>2&gt;&amp;1</c> merge stay native, each at most once (PowerShell
    /// rejects redirecting a stream twice). A tail with a redirect the model does not cover
    /// (user fds, <c>&lt;&amp;</c>, …) keeps the legacy emission below.
    /// <para>Single source for EmitSimple, EmitSubshell, and
    /// <see cref="EmitPipeTargetRedirects"/>: the subshell <c>&lt; file</c> bug came
    /// from this selection being copy-pasted three times and a fix landing in only one.
    /// Input redirects (<c>&lt; file</c>) are the caller's responsibility — they wrap
    /// the whole command (<c>Get-Content | …</c>), so partition them out first.</para>
    /// </summary>
    private static void AppendRedirectTail(StringBuilder sb, IEnumerable<Redirect> redirects)
    {
        // A dup onto itself (`<&0`, `2>&2`) changes nothing: dropped first, the rest of the list can still be modelled.
        var list = redirects.Where(r => !IsSelfDup(r)).Select(AsDupWhenMove).ToList();
        string? splatBlock = _splatBlock; // a target emitted below may set its own
        var tail = new StringBuilder();
        if (!TryAppendModelledRedirectTail(tail, list))
            AppendLegacyRedirectTail(tail, list);
        string redirected = WithTailAfterWords(sb.ToString(), splatBlock, tail.ToString());
        sb.Clear().Append(redirected);
    }

    // One fd's destination while a redirect list is applied: the terminal default, the null
    // device, an opened file (index into the open list), or a copy of the OTHER fd's default
    // taken by a dup before that fd was redirected — fd 2: `2>&1 >f` (StdoutDefault); fd 1:
    // `>&2 2>/dev/null` (StderrDefault — stdout still reaches the terminal's stderr).
    // Table: what the shell's descriptor table names as fd N (FdDest.File = N) when the command runs (`2>&3`); Closed: a
    // closed descriptor (`>&-`). Either one sends the streams through the route stage (AppendRoutedRedirectTail).
    private enum FdDestKind { Default, Null, File, StdoutDefault, StderrDefault, Table, Closed }

    private readonly record struct FdDest(FdDestKind Kind, int File = -1);

    /// <summary>
    /// Emit a stdout/stderr redirect list as bash's fd model (see <see cref="AppendRedirectTail"/>).
    /// False — nothing appended — when a redirect is outside the model.
    /// </summary>
    private static bool TryAppendModelledRedirectTail(StringBuilder sb, IReadOnlyList<Redirect> redirects)
    {
        if (redirects.Count == 0)
            return true;

        var opened = new List<(string Target, bool Append, bool Force, bool ReadWrite)>();
        // Where fd 2 pointed as each target was opened: that open's error is reported there (bash opens left to right,
        // so `2>/dev/null >nodir/f` is silent and `2>e >nodir/f` writes the report into e).
        var openDiag = new List<FdDest>();
        // The table descriptors the list dups (`>&5`, `2>&5`), each checked at its place in the list, with fd 2 as it is
        // there: one that is not open fails the command, reported there (`2>/dev/null >&5` is silent, `>&5 2>/dev/null`
        // is not) - the Invoke-BashRedirect stage's plan (RedirectOpenPlan).
        var checks = new List<(int Fd, int OpensBefore, FdDest Diag)>();
        var fd1 = new FdDest(FdDestKind.Default);
        var fd2 = new FdDest(FdDestKind.Default);
        FdDest Open(string target, bool append, bool force = false, bool readWrite = false)
        {
            if (target == "$null") return new FdDest(FdDestKind.Null);
            opened.Add((target, append, force, readWrite));
            openDiag.Add(fd2);
            return new FdDest(FdDestKind.File, opened.Count - 1);
        }

        // The command's whole list when a caller applies its numbered descriptors itself (WithScopedHighFds):
        // `3>&1 1>&2 2>&3` resolves here in bash's left-to-right order, fd 3 included.
        var applied = FdPreludeFor(redirects);
        Dictionary<int, FdDest>? high = null;
        foreach (var r in applied)
        {
            if (!ReferenceEquals(applied, redirects) && !ContainsRef(redirects, r))
            {
                TrackHighFd(r, fd1, fd2, ref high);
                continue;
            }
            if (r.Fd is not (1 or 2))
                return false;
            var target = EmitFileRedirectTarget(r.Target);
            switch (r.Op)
            {
                case ">" or ">|" or ">>":
                {
                    var dest = Open(target, r.Op == ">>", r.Force);
                    if (r.Fd == 1) fd1 = dest; else fd2 = dest;
                    break;
                }
                case "&>" or "&>>":
                    fd1 = fd2 = Open(target, r.Op == "&>>");
                    break;
                case "<" when r.ReadWrite:
                {
                    // `echo XY 1<> f` / `cmd 2<> f`: f opened for reading and writing - created if missing, never
                    // truncated, written from its start (bash: `abcdef` becomes `XY\ndef`). REGRESSION: `2<> f` was dropped.
                    var dest = Open(target, append: false, readWrite: true);
                    if (r.Fd == 1) fd1 = dest; else fd2 = dest;
                    break;
                }
                case ">&" when target == "-":
                    // A closed stdout fails the command's writes (`echo hi >&-`: write error, status 1); a closed stderr
                    // only loses the messages.
                    if (r.Fd == 1) fd1 = new FdDest(FdDestKind.Closed); else fd2 = new FdDest(FdDestKind.Null);
                    break;
                case ">&" when target == r.Fd.ToString(System.Globalization.CultureInfo.InvariantCulture):
                    break; // `1>&1` / `2>&2`: a dup onto itself changes nothing
                case ">&" when r.Fd == 2 && target == "1":
                    // fd 2 becomes a copy of fd 1 AS IT IS NOW (bash dup2 semantics).
                    fd2 = fd1.Kind switch
                    {
                        FdDestKind.Default => new FdDest(FdDestKind.StdoutDefault),
                        FdDestKind.StderrDefault => new FdDest(FdDestKind.Default), // `>&2 2>&1`
                        _ => fd1,
                    };
                    break;
                case ">&" when r.Fd == 1 && target == "2":
                    // `>&2`: fd 1 becomes a copy of fd 2 AS IT IS NOW — `2>/dev/null >&2` discards
                    // stdout, `>&2 2>/dev/null` still shows it, `2>f >&2` writes both to f.
                    fd1 = fd2.Kind switch
                    {
                        FdDestKind.Default => new FdDest(FdDestKind.StderrDefault),
                        FdDestKind.StdoutDefault => new FdDest(FdDestKind.Default), // `2>&1 >&2`
                        _ => fd2,
                    };
                    break;
                case ">&" when TryParseDescriptor(target, out int fromFd) && fromFd >= 3:
                    // `2>&3`, `>&3`: a copy of what descriptor N names at this point (the table's, or what this list set).
                    if (high is null || !high.TryGetValue(fromFd, out var set) || set.Kind == FdDestKind.Closed)
                        checks.Add((fromFd, opened.Count, fd2));
                    if (r.Fd == 1) fd1 = RelativeTo(1, AbsoluteDest(fromFd, fd1, fd2, high));
                    else fd2 = RelativeTo(2, AbsoluteDest(fromFd, fd1, fd2, high));
                    break;
                case ">&" when r.Fd == 1 && !IsAllDigits(target):
                    // `>&file` is bash's synonym for `&>file`.
                    fd1 = fd2 = Open(target, append: false);
                    break;
                default:
                    return false;
            }
        }

        // The open files the final fds no longer point at were still opened (created / truncated)
        // in order by bash: `echo x >a >b` leaves an empty `a`.
        var truncate = new List<string>();
        var touch = new List<string>();
        for (int i = 0; i < opened.Count; i++)
        {
            if ((fd1.Kind == FdDestKind.File && fd1.File == i) || (fd2.Kind == FdDestKind.File && fd2.File == i))
                continue;
            (opened[i].Append || opened[i].ReadWrite ? touch : truncate).Add(opened[i].Target);
        }

        if (NeedsFdRoute(fd1, fd2))
        {
            AppendRoutedRedirectTail(sb, opened, fd1, fd2, truncate, touch, RedirectOpenPlan(opened, openDiag, checks, fd1, fd2));
            return true;
        }

        bool needsStage = fd1.Kind == FdDestKind.File || fd2.Kind == FdDestKind.File
            || truncate.Count > 0 || touch.Count > 0
            || (fd2.Kind == FdDestKind.StdoutDefault && fd1.Kind != FdDestKind.Default)
            || checks.Count > 0;

        if (!needsStage)
        {
            if (fd1.Kind == FdDestKind.Null) sb.Append(" >$null");
            // Both discarded: the familiar `>$null 2>&1` (stderr follows stdout into $null).
            if (fd2.Kind == FdDestKind.Null) sb.Append(fd1.Kind == FdDestKind.Null ? " 2>&1" : " 2>$null");
            else if (fd2.Kind == FdDestKind.StdoutDefault) sb.Append(PsBuild.MergeStderrIntoStdout);
            // After the command's own stderr handling: its stdout records become stderr records,
            // which that `2>…` (on the command, not on this stage) no longer touches.
            if (fd1.Kind == FdDestKind.StderrDefault) sb.Append(PsBuild.StdoutToStderrStage);
            return true;
        }

        // Error records enter the stage only when stderr is redirected somewhere other than its default.
        if (fd2.Kind == FdDestKind.Null) sb.Append(" 2>$null");
        else if (fd2.Kind != FdDestKind.Default) sb.Append(" 2>&1");

        string? stdoutPath = fd1.Kind switch
        {
            FdDestKind.File => opened[fd1.File].Target,
            FdDestKind.Null => "$null",
            _ => null,
        };
        string? errorPath = null;
        bool errorAppend = false;
        if (fd2.Kind == FdDestKind.File && !(fd1.Kind == FdDestKind.File && fd1.File == fd2.File))
        {
            errorPath = opened[fd2.File].Target;
            errorAppend = opened[fd2.File].Append;
        }
        sb.Append(PsBuild.RedirectStage(
            stdoutPath, fd1.Kind == FdDestKind.File && opened[fd1.File].Append,
            errorPath, errorAppend,
            passErrors: fd2.Kind == FdDestKind.StdoutDefault,
            truncate, touch,
            force: fd1.Kind == FdDestKind.File && opened[fd1.File].Force,
            errorForce: errorPath is not null && opened[fd2.File].Force,
            readWrite: fd1.Kind == FdDestKind.File && opened[fd1.File].ReadWrite,
            errorReadWrite: errorPath is not null && opened[fd2.File].ReadWrite,
            openPlan: RedirectOpenPlan(opened, openDiag, checks, fd1, fd2)));
        // `>f >&2`, `2>f >&2`-style lists: the stage (no -Path) passes stdout on to stderr.
        if (fd1.Kind == FdDestKind.StderrDefault) sb.Append(PsBuild.StdoutToStderrStage);
        return true;
    }

    /// <summary>
    /// The pre-model tail: every NON-stdout-file redirect inline via <see cref="EmitRedirect"/>, the
    /// FIRST stdout file redirect piped through <c>Invoke-BashRedirect</c>. Kept for the redirect
    /// lists <see cref="TryAppendModelledRedirectTail"/> does not cover.
    /// </summary>
    private static void AppendLegacyRedirectTail(StringBuilder sb, IReadOnlyList<Redirect> redirects)
    {
        Redirect? fileRedirect = null;
        // PowerShell rejects redirecting the same stream twice ("The error stream
        // for this command is already redirected"). bash tolerates it — the
        // redundant-but-legal `cmd &>/dev/null 2>&1` appears in real scripts, and
        // `&>` ALREADY emits the `2>&1` merge, so the explicit one made the whole
        // file unparseable. Emit the stderr merge at most once.
        bool stderrMerged = false;
        foreach (var redirect in redirects)
        {
            var target = EmitFileRedirectTarget(redirect.Target);
            bool isStdoutFile = redirect.Fd == 1
                && (redirect.Op == ">" || redirect.Op == ">>")
                && target != "$null";

            if (isStdoutFile && fileRedirect is null)
            {
                fileRedirect = redirect;
                continue;
            }

            var emitted = EmitRedirect(redirect);
            if (emitted.Length == 0) continue;
            bool mergesStderr = emitted.Contains("2>&1", StringComparison.Ordinal);
            if (mergesStderr && stderrMerged)
            {
                // Drop ONLY a redirect that is nothing but the duplicate merge; a
                // fragment that also redirects stdout (`>file 2>&1`) still carries
                // information and must not be lost.
                if (emitted == "2>&1")
                    continue;
            }
            stderrMerged |= mergesStderr;
            sb.Append(' ');
            sb.Append(emitted);
        }

        if (fileRedirect is not null)
        {
            var target = EmitFileRedirectTarget(fileRedirect.Target);
            sb.Append(" | Invoke-BashRedirect -Path ");
            sb.Append(target);
            if (fileRedirect.Op == ">>")
                sb.Append(" -Append");
            if (fileRedirect.Force)
                sb.Append(" -Force");
        }
    }

    /// <summary>
    /// Apply a COMPOUND command's trailing redirects (<c>while ...; done &lt; in &gt; out</c>,
    /// <c>{ ...; } &gt; out</c>, …) to its already-emitted body. Unlike a subshell this does
    /// NOT open a new location/variable scope — a loop / conditional / brace-group runs in the
    /// current shell — it only groups the statement list so a single redirect covers the whole
    /// construct. The emitted body is wrapped in <c>&amp; { ... }</c> (a valid pipeline segment),
    /// output/other redirects are appended via the shared <see cref="AppendRedirectTail"/>, and the
    /// LAST input redirect (bash: last wins) feeds the group via <c>Get-Content &lt;file&gt; | …</c>.
    /// Empty/absent redirects return the body untouched, so non-redirected compounds are unchanged.
    /// <para>
    /// STDIN: the input redirect (<c>&lt; file</c>, <c>&lt;&lt;&lt;</c>, <c>&lt;&lt;</c>) becomes the
    /// body's stdin SCOPE (<see cref="PsBuild.StdinScope"/>), so every stdin-reading command inside
    /// consumes it, not just <c>while read</c>. <paramref name="stdinScope"/> is false for that loop,
    /// which streams <c>$input</c> itself. See emitter-strategy.md "Compound-command stdin".
    /// </para>
    /// </summary>
    private static string ApplyCompoundRedirects(
        string body, ImmutableArray<Redirect> redirects, bool stdinScope = true) =>
        redirects.IsDefaultOrEmpty ? body : RedirectGroup(body, b => ApplyCompoundRedirectsCore(b, redirects, stdinScope));

    /// <summary>The construct of <see cref="ApplyCompoundRedirects"/> around <paramref name="body"/>.</summary>
    private static string ApplyCompoundRedirectsCore(string body, ImmutableArray<Redirect> redirects, bool stdinScope)
    {
        if (redirects.IsDefaultOrEmpty)
            return body;

        Redirect? inputRedirect = null;
        var tailRedirects = new List<Redirect>(redirects.Length);
        var highFds = new List<Redirect>();
        var namedFds = new List<string>();
        foreach (var redirect in redirects)
        {
            // `{ ...; } {abc}<<< w` / `{abc}>f`: bash opens a descriptor of its own (10 up), stores its number in abc and
            // leaves it open after the command; the body's stdin/stdout are not touched.
            if (redirect.FdVar is not null)
            {
                namedFds.Add(FdOpenStep(redirect, exec: false));
                continue;
            }
            // `<` file and `<<<` here-string both supply the group's stdin; the last
            // one wins (bash).
            if (redirect.Fd >= 3)
                highFds.Add(redirect);
            else if (redirect.Fd == 0 && redirect.Op is "<" or "<<" or "<<<" || IsDescriptorInput(redirect))
                inputRedirect = redirect;
            else
                tailRedirects.Add(redirect);
        }

        // With an input redirect the body is a stdin scope: the redirected data is drained into the
        // shared queue the body's stdin-reading commands consume (the body was emitted with
        // _inStdinScope set — see EmitCompoundBody). A `while read` loop streams `$input` itself.
        // Dot-sourced: the body runs in the caller's scope, so an array element it assigns (`{ a[1]=x; } 2>/dev/null`,
        // a PowerShell variable, unlike scalars in $env:) outlives the group.
        var sb = new StringBuilder(". { ");
        // `{ ...; } < "$f"`: f may be /dev/stdin, so the scope opens it itself (PsBuild.FileStdinScopeBody); piped in, the
        // enclosing stdin would be drained and what the body leaves unread lost.
        bool opensByName = stdinScope && inputRedirect is not null && MayRedirectFromStdin(inputRedirect);
        // `{ ...; } <&3`, `done <&$fd`: the descriptor is the scope's stdin, read as the body asks.
        sb.Append(inputRedirect is null || !stdinScope ? body
            : IsDescriptorInput(inputRedirect)
                ? PsBuild.DescriptorStdinScope(EmitArgWord(inputRedirect.Target), body, "__psbash_fdin_prev" + _unitNameSalt + (++_evalStdinSeq))
                : opensByName
                    ? PsBuild.FileStdinScopeBody(PsBuild.InputRedirectPath, body, "__psbash_fin_prev" + _unitNameSalt + (++_evalStdinSeq))
                    : PsBuild.StdinScope(body, "__psbash_stdin_prev" + _unitNameSalt + (++_evalStdinSeq)));
        sb.Append(" }");
        int tailStart = sb.Length;
        WithFdPrelude(redirects, null, () => AppendRedirectTail(sb, tailRedirects));
        string result = sb.ToString();
        // Invoke-BashRedirect in the tail sets or clears the open-failure flag itself when the body ends.
        bool tailReports = result.AsSpan(tailStart).Contains("Invoke-BashRedirect", StringComparison.Ordinal);

        if (inputRedirect is { Here: { } here })
        {
            result = $"{EmitHereDocLiteral(here)} | Emit-BashLine | {result}";
        }
        else if (inputRedirect is not null && IsDescriptorInput(inputRedirect, out int inFd))
        {
            // `while read l; do ...; done <&5`: the body's stdin is descriptor 5, which must be open
            // (PsBuild.DescriptorInputGuard). The body already reads the descriptor lazily via DescriptorStdinScope.
            result = PsBuild.DescriptorInputGuard(inFd, result, InputFailTail(redirects, inputRedirect),
                dotSourced: true, clearsNested: !tailReports);
        }
        else if (inputRedirect is not null && !IsDescriptorInput(inputRedirect))
        {
            var inTarget = EmitInputRedirectTarget(inputRedirect.Target);
            // /dev/null maps to $null; `Get-Content $null` errors. Its stdin is EMPTY (EOF), which
            // for a stdin scope must still replace any outer pipe, so feed it nothing explicitly.
            if (inTarget != "$null")
                result = PsBuild.SimpleInputRedirectGuard(inTarget, opensByName ? result : $"Invoke-BashCat {inTarget} -RawStdinBytes | {result}",
                    InputFailTail(redirects, inputRedirect), clearsNested: !tailReports);
            else if (stdinScope)
                result = $"@() | {result}";
        }

        if (inputRedirect is { ReadWrite: true, Here: null })
            result = ". { " + PsBuild.ReadWriteInputOpen(EmitFileRedirectTarget(inputRedirect.Target), result) + " }";

        bool innerReports = HasOpenableRedirect([.. redirects.Where(r => r.FdVar is null && r.Fd < 3)]);
        result = WithScopedHighFds(result, highFds, redirects, clearsNested: !innerReports);
        // One dot-sourced block, so the whole thing is still a single pipeline element.
        return namedFds.Count == 0 ? result
            : ". { " + PsBuild.FdOpensGated(namedFds, result, clearsNested: !innerReports && highFds.Count == 0) + " }";
    }

    /// <summary>A compound command's own redirects (none for a simple command, a list, a pipeline...).</summary>
    private static ImmutableArray<Redirect> CompoundRedirects(Command cmd) => cmd switch
    {
        Command.If c => c.Redirects,
        Command.ForIn c => c.Redirects,
        Command.ForArith c => c.Redirects,
        Command.While c => c.Redirects,
        Command.Case c => c.Redirects,
        Command.Subshell c => c.Redirects,
        Command.BraceGroup c => c.Redirects,
        _ => default,
    };

    /// <summary>
    /// True when, after <paramref name="redirects"/> are applied left to right as bash does, fd 2 is the SAME open
    /// description as fd 1 (a dup or <c>&amp;&gt;</c>), not two opens of anything: <c>2&gt;&amp;1</c>, <c>&gt;f 2&gt;&amp;1</c>,
    /// <c>&amp;&gt;f</c>, <c>&gt;&amp;f</c>. Not <c>2&gt;&amp;1 &gt;f</c> (stderr to the old stdout) nor <c>2&gt;f</c>.
    /// </summary>
    internal static bool RedirectsMergeStderr(ImmutableArray<Redirect> redirects)
    {
        if (redirects.IsDefaultOrEmpty) return false;
        // 0 = discarded (/dev/null): output nobody reads has no order to keep.
        int fd1 = 1, fd2 = 2, next = 3;
        foreach (var r in redirects)
        {
            var target = GetLiteralValue(r.Target);
            int file = target == DevicePath.Null ? 0 : next++;
            switch (r.Op)
            {
                case "&>" or "&>>":
                    fd1 = fd2 = file;
                    break;
                case ">" or ">>" or ">|" when r.Fd is 1 or 2:
                    if (r.Fd == 1) fd1 = file; else fd2 = file;
                    break;
                case ">&" when r.Fd == 2 && target == "1":
                    fd2 = fd1;
                    break;
                case ">&" when r.Fd == 1 && target == "2":
                    fd1 = fd2;
                    break;
                case ">&" when r.Fd == 1 && target is { Length: > 0 } && target != "-" && !IsAllDigits(target):
                    fd1 = fd2 = next++;
                    break;
                case ">&" when r.Fd is 1 or 2:
                    if (r.Fd == 1) fd1 = next++; else fd2 = next++;
                    break;
            }
        }
        // Both on the original stderr (`>&2`) is stdout redirected, not a merge PowerShell's 2>&1 carries.
        return fd1 == fd2 && fd1 != 2 && fd1 != 0;
    }

    /// <summary>
    /// How many PowerShell <c>return</c>s that leave a function, eval or source text, or a subshell have been emitted
    /// (each goes through <see cref="LeavingReturn"/>, or counts itself). Only ever grows.
    /// </summary>
    [ThreadStatic] private static int _leavingReturns;

    /// <summary><see cref="_leavingReturns"/> when the command being emitted began (<see cref="EmitCommand"/>).</summary>
    [ThreadStatic] private static int _groupReturnMark;

    /// <summary><paramref name="text"/>, which ends with a PowerShell <c>return</c> that leaves a function, eval text or a
    /// subshell: counted for <see cref="RedirectGroup(string, Func{string, string})"/>.</summary>
    private static string LeavingReturn(string text)
    {
        _leavingReturns++;
        return text;
    }

    /// <summary>
    /// THE way to put an emitted body in a script block for its redirects (<c>{ ...; } 2&gt;x</c>, <c>while ... done
    /// &lt;f</c>, <c>if ... fi &gt;x</c>, <c>eval '...' 3&gt;x</c>, ...): <paramref name="build"/> makes the whole construct
    /// around the body it is handed. A PowerShell <c>return</c> leaves only that block, so when the body has one (this
    /// command emitted a <see cref="LeavingReturn"/>) the construct is <see cref="PsBuild.GroupPassingReturn"/>: the
    /// return leaves the caller as well (bash: <c>f() { { return 6; } 2&gt;/dev/null; echo no; }</c> returns 6). A body
    /// with no return keeps the plain block. Not for <c>source</c>, whose <c>return</c> ends only the file (it emits
    /// none). Guard: <c>RedirectGroupGuardTests</c>.
    /// </summary>
    private static string RedirectGroup(string body, Func<string, string> build)
    {
        if (!BodyLeftByReturn(_groupReturnMark)) return build(body);
        return PsBuild.GroupPassingReturn(build(PsBuild.GroupBody(body)));
    }

    /// <summary>
    /// <see cref="RedirectGroup(string, Func{string, string})"/> for a block that is the LAST thing its statement runs
    /// (errexit's final and-or operand): <paramref name="mark"/> is <see cref="_leavingReturns"/> as the body began, and
    /// <paramref name="passesReturn"/> tells the statement to end with the check (<see cref="PsBuild.GroupPassingReturn"/>
    /// around the whole statement), so the block itself stays a chain operand whose output streams.
    /// </summary>
    private static string RedirectGroup(string body, Func<string, string> build, int mark, out bool passesReturn)
    {
        passesReturn = BodyLeftByReturn(mark);
        return build(passesReturn ? PsBuild.GroupBody(body) : body);
    }

    /// <summary>
    /// True when a return that leaves a function, eval text or a subshell was emitted since <paramref name="mark"/>; the
    /// check that then follows the block counts as one more, for an enclosing block.
    /// </summary>
    private static bool BodyLeftByReturn(int mark)
    {
        if (_leavingReturns == mark) return false;
        _leavingReturns++;
        return true;
    }
}
