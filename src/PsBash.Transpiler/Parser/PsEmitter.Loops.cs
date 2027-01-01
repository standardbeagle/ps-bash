using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// Loops: for, for ((;;)), while / until, select and the `while read` loop, with the labels `break N` and `continue N` leave by.
public static partial class PsEmitter
{
    /// <summary>
    /// Tracks nesting depth for generating unique loop iteration counter variable names.
    /// </summary>
    [ThreadStatic]
    private static int _loopDepth;

    // A `for x in` loop records that it ran a pass, for its zero-pass status (PsBuild.ZeroIterationStatus). No loop has
    // a pass limit: bash has none, and a `while read` over a long file or a server's `while true` must not stop.
    // REGRESSION: every loop threw "loop iteration limit exceeded" after 100000 passes (PSBASH_MAX_ITERATIONS).
    private static string IterVar(int depth) => depth == 0 ? "$__psbash_iter" : $"$__psbash_iter{depth}";

    private static string IterGuardPrefix(int depth) => IterVar(depth) + " = 0; ";

    private static string IterMark(int depth) => IterVar(depth) + " = 1; ";

    // ── Loop control: labels for break N / continue N ─────────────────────────────────────
    //
    // A PowerShell `break` / `continue` takes a LABEL, not a count, and is dynamically scoped:
    // `break 2` meant "the loop labelled 2", found none, and unwound the WHOLE script (bash: leave
    // two loops). Every emitted loop is labelled `:__psbash_l<depth>`, and `break N` / `continue N`
    // name the N-th enclosing one (clamped to the outermost, as bash does). The lexical stack is
    // reset for a function body, where a bare keyword keeps bash's dynamic behaviour (`break` in a
    // function called from a loop leaves the caller's loop). The `while read` loop is two PS loops
    // (records, then the lines of a record), so its entry has distinct break / continue labels.
    [ThreadStatic]
    private static List<(string Break, string Continue)>? _loopLabels;

    /// <summary>
    /// Set inside a subshell's body (outside any loop or function within it). A PowerShell `break`/`continue` is
    /// dynamically scoped, so without it the keyword reached the enclosing loop through the subshell's script block.
    /// <see cref="LoopBarrierKind.Warn"/>: bash starts `( ... )`, a background job and a compound pipe stage with no loop,
    /// so `( continue )` inside a loop warns and the subshell carries on. <see cref="LoopBarrierKind.EndsSubshell"/>:
    /// `$( ... )`, `&lt;( ... )` and a simple first pipe stage keep the loop level, so `v=$( break )` ends the substitution
    /// (status 0) and the loop goes on.
    /// </summary>
    [ThreadStatic]
    private static LoopBarrierKind _loopBarrier;

    private enum LoopBarrierKind : byte { None, Warn, EndsSubshell }

    /// <summary>Emit with no lexical loop in scope and <paramref name="kind"/> as the barrier (when <paramref name="apply"/>).</summary>
    private static T WithLoopBarrier<T>(bool apply, LoopBarrierKind kind, Func<T> emit)
    {
        if (!apply) return emit();
        var outerLabels = _loopLabels; var outerBarrier = _loopBarrier;
        _loopLabels = null; _loopBarrier = kind;
        try { return emit(); }
        finally { _loopLabels = outerLabels; _loopBarrier = outerBarrier; }
    }

    /// <summary>True when a `break` emitted here, with no loop of its own, would warn (bash: "only meaningful in a loop").</summary>
    private static bool LoopControlWarnsHere =>
        _loopLabels is not { Count: > 0 } && _loopBarrier != LoopBarrierKind.EndsSubshell
        && (_loopBarrier == LoopBarrierKind.Warn || _functionDepth > 0 || _context == TranspileContext.Default);

    /// <summary>
    /// The <see cref="PsBuild.LoopModeVar"/> assignment for a call site that runs eval/source text: what a `break` at the
    /// top of that text does here. Empty at the top of eval/source text itself, which passes its caller's mode on.
    /// </summary>
    private static string LoopModeForCallSite() => LoopModeAtCallSite() is var m and >= 0 ? PsBuild.LoopModeSet(m) : "";

    /// <summary>What a <c>break</c> run from here does (<see cref="PsBuild.RunTimeLoopControl(string, string)"/>): 0 the keyword, 1 warn, 2 end the subshell; -1 the caller's mode.</summary>
    private static int LoopModeAtCallSite() =>
        _loopLabels is { Count: > 0 } ? 0
        : _loopBarrier == LoopBarrierKind.EndsSubshell ? 2
        : LoopControlWarnsHere ? 1
        : -1;

    /// <summary>Push the label pair for a loop at <paramref name="depth"/>; returns the
    /// <c>:label </c> prefix to put directly before the (outer) loop keyword.</summary>
    private static string PushLoopLabel(int depth, string? continueLabel = null)
    {
        string label = "__psbash_l" + depth;
        (_loopLabels ??= new()).Add((label, continueLabel ?? label));
        return ":" + label + " ";
    }

    private static void PopLoopLabel() => _loopLabels!.RemoveAt(_loopLabels.Count - 1);

    /// <summary>A non-numeric loop-control count ends the script with status 128, as in bash.</summary>
    private static string NumericArgExit => InSubshellBody ? LeavingReturn("$global:LASTEXITCODE = 128; return") : ShellExit("128");

    /// <summary><c>break [N]</c> / <c>continue [N]</c> → the labelled PowerShell keyword.</summary>
    private static string EmitLoopControl(string keyword, Command.Simple cmd)
    {
        if (_loopLabels is not { Count: > 0 } labels)
        {
            // At the top of a script or in a function body with no loop of its own (bash 5.2 resets the loop level
            // on a function call, so a caller's loop is not reached) bash warns and carries on with status 0. A bare
            // PowerShell `break`/`continue` there ends the whole pipeline instead, or left the caller's loop.
            // `$( break )` / `<( break )` / a simple pipe stage inside a loop: bash's subshell keeps the loop level, so the
            // keyword ends that subshell with status 0 (the caught throw: the text need not be lexically in its block).
            string warning = PsBuild.LoopControlWarning(keyword);
            if (_loopBarrier == LoopBarrierKind.EndsSubshell)
                return PsBuild.SubshellExitThrow("0");
            if (LoopControlWarnsHere)
                return warning;
            // Eval/source/trap text at its top: the loop is its caller's, and whether there is one in reach is known
            // only at the call site, which sets the mode (LoopModeForCallSite).
            return PsBuild.RunTimeLoopControl(keyword, warning);
        }
        int n = 1;
        string? check = null;
        if (cmd.Words.Length >= 2)
        {
            // A literal count is resolved here. A non-literal one (`break $n`) is checked at run time:
            // anything but a positive number is bash's "numeric argument required" (status 128) and still
            // leaves the innermost loop.
            if (TryGetPureLiteralText(cmd.Words[1].Parts, out var countText))
            {
                if (int.TryParse(countText, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    n = parsed;
                else
                    check = PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"{keyword}: {countText}: numeric argument required")) + "; " + NumericArgExit + "; ";
            }
            else
            {
                string argText = EmitWord(cmd.Words[1]);
                check = $"$__psb_n = [string]({argText}); if ($__psb_n -notmatch '^[1-9][0-9]*$') {{ {PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote(keyword + ": ") + " + $__psb_n + ': numeric argument required'")}; {NumericArgExit} }}; ";
            }
        }
        // `break 1 2 3`: bash reports "too many arguments", status 1, and drops the rest of the line, the loop with it
        // (PsBuild.UsageDiscard). Outside a line scope the innermost loop is left (a `continue` breaks too).
        if (cmd.Words.Length > 2)
        {
            check = PsBuild.UsageDiscard($"{keyword}: too many arguments") + "; ";
            keyword = "break";
        }
        var target = labels[Math.Max(0, labels.Count - n)];
        // bash: a `break`/`continue` that leaves is status 0 (`while true; do false; break; done` is 0); a bad count
        // set its own above.
        return (check ?? PsBuild.SetStatus(0) + "; ") + keyword + " " + (keyword == "break" ? target.Break : target.Continue);
    }

    /// <summary>
    /// Loop variables whose value may hold IFS whitespace or glob characters, so an unquoted <c>$v</c> must split
    /// like any other variable. Unquoted list words are already split, so only quoted items can introduce them
    /// (<c>for c in "a b" "c d"; do set -- $c</c>).
    /// </summary>
    [ThreadStatic]
    private static HashSet<string>? _splitLoopVars;

    private static bool ForListMaySplit(ImmutableArray<CompoundWord> list)
    {
        static bool Risky(string s) => s.AsSpan().IndexOfAny(" \t\n*?[\\") >= 0;
        static bool PartRisky(WordPart p) => p switch
        {
            WordPart.SingleQuoted sq => Risky(sq.Value),
            WordPart.AnsiCQuoted => true,
            WordPart.EscapedLiteral => true,
            WordPart.DoubleQuoted dq => dq.Parts.Any(i => i is not WordPart.Literal l || Risky(l.Value)),
            _ => false,
        };
        return list.Any(w => w.Parts.Any(PartRisky));
    }

    /// <summary>
    /// One pass of a loop binds its variable: the shell variable, or for a name the enclosing function holds as a
    /// lexical local, that PowerShell variable. Never a second, PowerShell copy beside the shell variable.
    /// </summary>
    private static string BindLoopVariable(string name, string valueExpr)
        => _lexicalLocals is not null && _lexicalLocals.Contains(name)
            ? $"${{{name}}} = [string]({valueExpr}); "
            : PsBuild.SetShellScalar(name, valueExpr) + "; ";

    /// <summary>Notes <paramref name="name"/> as bound by the loop being emitted; <see cref="LeaveLoopVariable"/> undoes it.</summary>
    private static (bool Added, string? Captured) EnterLoopVariable(string name)
    {
        bool added = (_storeLoopVars ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
        // In a background job's body, a loop that binds a captured name binds the job's own variable from then on.
        string? captured = _jobCapture is not null && _jobCapture.Remove(name, out var expr) ? expr : null;
        return (added, captured);
    }

    private static void LeaveLoopVariable(string name, (bool Added, string? Captured) entered)
    {
        if (entered.Added) _storeLoopVars!.Remove(name);
        if (entered.Captured is not null && _jobCapture is not null) _jobCapture[name] = entered.Captured;
    }

    private static string EmitForIn(Command.ForIn forIn)
    {
        int depth = _loopDepth++;
        string label = PushLoopLabel(depth);
        try
        {
            var sb = new StringBuilder();
            sb.Append(IterGuardPrefix(depth));
            sb.Append(label);

            // The iteration variable is private to the loop. The loop variable's one storage is the shell variable,
            // which each pass sets (BindLoopVariable): a PowerShell variable of the same name was a second storage that
            // a function called from the body read in place of its own `local` (environment-model.md section 8).
            string psVar = "__psbash_lv" + depth;
            string listPrelude = "";

            // `for i; do` (no `in`) iterates $@; `for i in ; do` has an explicit, empty list and runs zero times.
            if (forIn.List.IsEmpty && forIn.ExplicitIn)
            {
                sb.Append($"foreach (${psVar} in @()) {{ ");
            }
            else if (forIn.List.IsEmpty)
            {
                sb.Append($"foreach (${psVar} in {PsBuild.BuildPositionalExpansion("@")}) {{ ");
            }
            else
            {
                string list = FormatForInList(forIn.List);
                // `for k in "${(@k)a}"`: a word that fails to expand abandons the whole loop (status 1, no
                // iteration); the loop ran once over the empty word. Expand the list first, then test the mark.
                if (list.Contains(PsBuild.ExpansionErrorFunction, StringComparison.Ordinal)
                    || list.Contains("Invoke-BashArith", StringComparison.Ordinal)
                    || list.Contains("Get-BashIndirectValue", StringComparison.Ordinal))
                {
                    // Emptied first: a failglob error ends the assignment and would leave an earlier loop's list.
                    listPrelude = "$__psbash_fl = $null; " + PsBuild.ClearExpansionFailed + "; $__psbash_fl = " + list + "; ";
                    list = "$__psbash_fl";
                }
                sb.Append($"foreach (${psVar} in ");
                sb.Append(list);
                sb.Append(") { ");
            }

            sb.Append(IterMark(depth));
            sb.Append(DebugAt(forIn.Line)); // trap DEBUG: before each iteration, with the `for` line
            // The loop variable is an ordinary shell variable: the body's functions see it and it keeps its last value after the loop.
            // `for r in a b` where r is a nameref: each word becomes its target (bash), so from here on the body and what
            // follows read and write r through the run-time table. REGRESSION: the loop stored each word in r.
            if (IsAnyNameref(forIn.Var))
            {
                _namerefs?.Remove(forIn.Var); _pendingNamerefs?.Remove(forIn.Var);
                (_runtimeNamerefs ??= new HashSet<string>(VarNameKeys)).Add(forIn.Var);
                sb.Append(PsBuild.BindLoopNameref(forIn.Var, "$" + psVar));
            }
            else sb.Append(BindLoopVariable(forIn.Var, "$" + psVar));

            var entered = EnterLoopVariable(forIn.Var);
            // `for i; do` (no list) iterates "$@": arbitrary strings.
            bool addedSplit = (forIn.List.IsEmpty || ForListMaySplit(forIn.List)) && (_splitLoopVars ??= new HashSet<string>()).Add(forIn.Var);
            try
            {
                sb.Append(EmitBody(forIn.Body));
            }
            finally
            {
                if (addedSplit) _splitLoopVars!.Remove(forIn.Var);
                LeaveLoopVariable(forIn.Var, entered);
            }

            sb.Append(" }");
            string body = sb.ToString();
            // A list that globs can fail (failglob): then the loop's status is 1, not the zero-iteration 0.
            bool globs = (listPrelude + body).Contains("ConvertTo-BashGlob", StringComparison.Ordinal) || PsBuild.ExpandsWords(listPrelude + body);
            body = body + "; " + (globs ? PsBuild.ZeroIterationStatusAfterGlob(IterVar(depth)) : PsBuild.ZeroIterationStatus(IterVar(depth)));
            // A list expanded ahead of the loop (it can fail) runs the loop only when it did not.
            if (listPrelude.Length > 0) body = listPrelude + PsBuild.UnlessExpansionFailed(body);
            return ApplyCompoundRedirects((globs ? PsBuild.FailGlobReset : "") + body, forIn.Redirects);
        }
        finally
        {
            PopLoopLabel();
            _loopDepth--;
        }
    }

    /// <summary>
    /// True when a word expands to one element per positional parameter in a
    /// for-in list: bare <c>$@</c> / <c>$*</c> (both word-split) and quoted
    /// <c>"$@"</c> (each positional preserved). Quoted <c>"$*"</c> is excluded —
    /// it joins all positionals into a single word (IFS first char), so it must
    /// fall through to the normal stringified emission and iterate once.
    /// </summary>
    private static bool IsPositionalAllWord(CompoundWord w)
    {
        if (w.Parts.Length != 1)
            return false;
        return w.Parts[0] switch
        {
            WordPart.SimpleVarSub sv => sv.Name is "@" or "*",
            WordPart.DoubleQuoted dq when dq.Parts.Length == 1
                && dq.Parts[0] is WordPart.SimpleVarSub dsv => dsv.Name is "@",
            _ => false,
        };
    }

    private static readonly System.Text.RegularExpressions.Regex BarePrefixDoubleQuotedItem = new(@"^([A-Za-z0-9_.+/:@%^~=-]+)(""(?:[^""`]|`.)*"")$", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static string FormatForInList(ImmutableArray<CompoundWord> list)
    {
        if (list.Length == 1)
        {
            // `for x in "$@"` (or $@ / "$*" / $*) iterates once per positional
            // parameter, preserving spaces within each. EmitWord would render
            // "$@" as a double-quoted string that $OFS-joins the array into a
            // single space-separated word, so the loop would run once over the
            // whole join. Emit the positional array directly instead.
            // Unquoted $@ / $* splits each parameter again on IFS, so it takes the split path below.
            if (IsPositionalAllWord(list[0]) && !IsUnquotedPositionalListWord(list[0]))
                return PsBuild.BuildPositionalExpansion("@");

            // `for x in "${arr[@]}"` (and bare ${arr[@]}/${arr[*]}) iterates per
            // element. Quoted "${arr[@]}" would otherwise stringify the array into
            // one space-joined word and run once. Emit the array variable directly.
            if (list[0].Parts is [WordPart.DoubleQuoted { Parts: [WordPart.BracedVarSub { Suffix: { } opSuffix } opVar] }]
                && (IsArrayElementOperator(opSuffix) || IsArraySliceSuffix(opSuffix) || (opVar.Name == "@" && IsPositionalSliceSuffix(opSuffix))))
                return EmitBracedVar(opVar);
            if (IsArrayAllWord(list[0], out var arrName) && list[0].Parts[0] is WordPart.DoubleQuoted)
                return $"$(if (${arrName} -is [System.Collections.IDictionary]) {{ ${arrName}.Values }} else {{ ${arrName} }})";
            // `for k in "${!m[@]}"`: the KEYS (or indices), one iteration each.
            var keysWord = list[0].Parts switch
            {
                [WordPart.BracedVarSub { Suffix: "![@]" or "![*]" } k] => k,
                [WordPart.DoubleQuoted { Parts: [WordPart.BracedVarSub { Suffix: "![@]" } qk] }] => qk,
                _ => null,
            };
            if (keysWord is not null)
                return EmitBracedVar(keysWord);

            // `for w in $x` — an UNQUOTED ordinary variable is word-split on IFS,
            // so `x="a b c"` runs the loop THREE times. RC-7 applied this splitting
            // to command arguments but not to a for-in list, so the loop ran ONCE
            // over the whole string — a silent wrong result, not a parse error.
            // (The quoted form `for w in "$x"` correctly stays one iteration.)
            // Every expansion, glob or brace word: its fields (IsUnquotedSplitWord, the one predicate).
            if (IsUnquotedSplitWord(list[0]))
                return EmitUnquotedSplitWordArray(list[0]);

            var single = EmitWord(list[0]);
            // Quote a BARE literal exactly like the multi-item path does. Without this
            // `for x in one` emitted `foreach ($x in one)`, where PowerShell treats the
            // bare word as a COMMAND to invoke — "one: command not found" — while the
            // two-item form `for x in one two` was correctly quoted. FormatForItem
            // leaves anything EmitWord already rendered as a PS value ($x, "a", (…),
            // @(…), a number) untouched.
            return ForListItem(list[0], single);
        }

        // Multiple items. An unquoted ordinary variable or command substitution word-splits
        // (`for w in $a $(cmd) z`), and each split array must FLATTEN into the list. PowerShell's comma
        // operator does not splice (`'a',@('b','c')` is two elements, the second an array), so a list with
        // any split word is emitted as `@( item; item; … )`, where every statement's output is enumerated
        // into one flat array.
        bool anySplit = false;
        foreach (var word in list)
            anySplit |= IsUnquotedSplitWord(word);

        if (anySplit)
        {
            var flat = new List<string>();
            foreach (var word in list)
            {
                if (IsUnquotedSplitWord(word))
                {
                    flat.Add(EmitUnquotedSplitWordArray(word));
                    continue;
                }
                flat.Add(ForListItem(word, EmitWord(word)));
            }
            return "@(" + string.Join("; ", flat) + ")";
        }

        // Plain items: join with commas, quoting bare literals.
        var items = new List<string>();
        foreach (var word in list)
            items.Add(ForListItem(word, EmitWord(word)));
        return string.Join(",", items);
    }

    private static readonly System.Text.RegularExpressions.Regex TildeBarewordItem =
        new(@"^(\$HOME)([/\\][^$`""'()@{}]*)$");

    /// <summary>
    /// One <c>for</c>-list item. A word that glues text, quotes, variables and command substitutions together
    /// (<c>a"$y"b</c>) is one string value: flatten it. EmitWord renders it as command-mode text (<c>a"$env:y"b</c>),
    /// which <see cref="FormatForItem"/> single-quoted, so the loop saw the PowerShell code instead of the value.
    /// </summary>
    private static string ForListItem(CompoundWord word, string emitted)
    {
        // A static word (literals, `\x` escapes, '.', "." without expansions) is its VALUE, single-quoted. Never
        // re-quote EmitWord's command-mode text: `a\ b` renders as the bareword a` b, and '.' around it kept the
        // backtick (`for c in grep\ x` ran `grep` x`; `e\"f` became e`"f). Oracle: PsQuotingDifferentialTests.
        if (TryGetStaticArgValue(word) is { } value)
            return PsBuild.SingleQuote(value);
        if (word.Parts.Any(p => p is WordPart.AnsiCQuoted) && TryGetPureLiteralText(word.Parts, out var ansi))
            return PsBuild.SingleQuote(ansi);   // `a$'b'c`
        if (word.Parts.Length > 1 && word.Parts.All(p => p is WordPart.Literal or WordPart.EscapedLiteral or WordPart.SingleQuoted
                or WordPart.AnsiCQuoted or WordPart.DoubleQuoted or WordPart.SimpleVarSub or WordPart.BracedVarSub or WordPart.CommandSub)
            && word.Parts.Any(p => p is not (WordPart.Literal or WordPart.EscapedLiteral or WordPart.SingleQuoted or WordPart.AnsiCQuoted)))
            return FlattenPartsToDoubleQuotedString(word.Parts);
        return FormatForItem(emitted);
    }

    private static string FormatForItem(string item)
    {
        if (item.Length == 0) return "''";
        // Only a BARE literal needs quoting. An item EmitWord already rendered as a PS value —
        // a single/double-quoted string ('a\t1'), a variable ($x), a subexpression ($(…)/(…)),
        // or a brace-expansion array (@('a','')) — must pass through untouched; re-wrapping it
        // in '…' produced ''a\t1'' and '@('a','')', neither of which parses (grammar-fuzz find).
        char c = item[0];
        // A tilde word (`~/src`) renders as the bareword `$HOME/src`, valid as a command argument but not as a
        // list element (`$HOME/src,$HOME/git` parses as a division): make it a string concatenation.
        var tildeWord = TildeBarewordItem.Match(item);
        if (tildeWord.Success)
            return "(" + tildeWord.Groups[1].Value + " + " + PsBuild.SingleQuote(tildeWord.Groups[2].Value) + ")";
        // A bare prefix glued to a double-quoted part (`y="$x"`, `--opt="a b"`) is command-mode text: the quoted tail must still expand.
        var gluedQuote = BarePrefixDoubleQuotedItem.Match(item);
        if (gluedQuote.Success)
            return "(" + PsBuild.SingleQuote(gluedQuote.Groups[1].Value) + " + " + gluedQuote.Groups[2].Value + ")";
        if (c is '$' or '"' or '\'' or '(' or '@') return item;
        // Bare command-mode text with an expansion (`a$(...)`, `x$env:y`): single-quoted, the code was the value.
        if (item.IndexOf('$') >= 0 && item.IndexOfAny(['\'', '"']) < 0)
            return "\"" + item + "\"";
        // Only a canonical integer keeps its text bare in expression mode (`08`, `+5`, `1e5` are other numbers).
        if (PsBuild.IsBareIntegerValue(item))
            return item;
        return PsBuild.SingleQuote(item);
    }

    /// <summary>
    /// <c>select</c> (the interactive menu loop) is not supported by ps-bash. It used to be dropped silently (a block
    /// comment), so the loop body never ran and nothing said why; it now says so on stderr and the status is 2, as for
    /// any other construct the shell cannot run. The rest of the script still transpiles and runs.
    /// Spec: bash-feature-coverage.md (select, coproc).
    /// </summary>
    private static string EmitSelect(Command.Select sel)
        => PsBuild.NotSupported("select");

    private static string EmitForArith(Command.ForArith forArith)
    {
        int depth = _loopDepth++;
        string label = PushLoopLabel(depth);
        try
        {
            // The loop variable lives in the shell variable store, which Invoke-BashArith reads and writes in the init,
            // the condition and the step alike; the name is only noted as a loop variable (_storeLoopVars).
            string? loopVar = ExtractArithVar(forArith.Init);
            var entered = loopVar is null ? default : EnterLoopVariable(loopVar);
            try
            {
                if (forArith.Line > 0 && DebugActive)
                    return ApplyCompoundRedirects(EmitDebugForArith(forArith, depth, label), forArith.Redirects);
                // bash's loop status is the last body command's (0 when it never ran, or after `continue`/`break`), not
                // the step's or the failed condition's: saved per pass and restored after the loop.
                string st = "$__psbash_fst" + depth;
                // A failed clause (`for ((i=1/0;;))`, `for ((;1/0;))`) ends the loop with status 1.
                string failed = ForArithFailedVar(forArith, depth);
                var sb = new StringBuilder();
                sb.Append(st).Append(" = 0; ");
                if (failed.Length > 0) sb.Append(failed).Append(" = $false; ");
                sb.Append(label).Append("for (");
                sb.Append(EmitForArithClause(forArith.Init, forArith.Line, failed));
                sb.Append("; ");
                string cond = EmitForArithCondition(forArith.Cond, forArith.Line, failed);
                sb.Append(failed.Length == 0 ? cond : cond.Length == 0 ? "-not " + failed : "-not " + failed + " -and (" + cond + ")");
                sb.Append("; ");
                sb.Append(EmitForArithClause(forArith.Step, forArith.Line, failed));
                sb.Append(") { ");
                sb.Append(st).Append(" = 0; ");
                sb.Append(EmitBody(forArith.Body));
                sb.Append("; ").Append(st).Append(" = $global:LASTEXITCODE }; ").Append(PsBuild.SetStatusTo(st));
                if (failed.Length > 0) sb.Append("; if (").Append(failed).Append(") { $global:LASTEXITCODE = 1 }");
                return ApplyCompoundRedirects(sb.ToString(), forArith.Redirects);
        }
        finally
        {
            if (loopVar is not null) LeaveLoopVariable(loopVar, entered);
        }
        }
        finally
        {
            PopLoopLabel();
            _loopDepth--;
        }
    }

    /// <summary>
    /// <c>for ((init; cond; step))</c> while DEBUG is on: bash runs the action before each clause it evaluates (init
    /// once; cond before every pass, the failing one included; step after every pass), and a PowerShell <c>for</c>
    /// header cannot hold it. A <c>while</c> whose first pass skips the step; <c>continue</c> still reaches the step.
    /// </summary>
    private static string EmitDebugForArith(Command.ForArith forArith, int depth, string label)
    {
        int line = forArith.Line;
        string first = "$__psbash_af" + depth;
        string failed = ForArithFailedVar(forArith, depth);
        // The loop's status is the last body command's, as in EmitForArith (the DEBUG form left the step's).
        string st = "$__psbash_fst" + depth;
        var sb = new StringBuilder();
        sb.Append(st).Append(" = 0; ");
        if (failed.Length > 0) sb.Append(failed).Append(" = $false; ");
        string init = EmitForArithClause(forArith.Init, line, failed);
        if (forArith.Init is not null) sb.Append(DebugAt(line));
        if (init.Length > 0) sb.Append(init).Append("; ");
        sb.Append(first).Append(" = $true; ");
        sb.Append(label).Append("while ($true) { ");
        sb.Append("if (-not ").Append(first).Append(") { ");
        if (forArith.Step is not null)
            sb.Append(DebugAt(line)).Append(EmitForArithClause(forArith.Step, line, failed)).Append("; ");
        sb.Append("}; ").Append(first).Append(" = $false; ");
        if (failed.Length > 0) sb.Append("if (").Append(failed).Append(") { break }; ");
        // An empty condition is true (`for ((;;))`): nothing to test (`if (-not ())` did not parse).
        if (forArith.Cond is not null)
            sb.Append(DebugAt(line)).Append("if (-not (").Append(EmitForArithCondition(forArith.Cond, line, failed)).Append(")) { break }; ");
        sb.Append(st).Append(" = 0; ");
        sb.Append(EmitBody(forArith.Body));
        sb.Append("; ").Append(st).Append(" = $global:LASTEXITCODE }; ").Append(PsBuild.SetStatusTo(st));
        if (failed.Length > 0) sb.Append("; if (").Append(failed).Append(") { $global:LASTEXITCODE = 1 }");
        return sb.ToString();
    }

    private static string EmitWhile(Command.While whileCmd)
    {
        // Special case: while read VAR -> a labelled PowerShell loop over the lines (EmitWhileRead). It reads the shared
        // stdin cursor line by line (emitter-strategy.md "Stage stdin"), the same cursor `read`, `cat` and the other
        // readers in its body consume; only its own `< file` with a body that reads nothing iterates the records directly.
        if (IsWhileRead(whileCmd.Cond, out var readVar, out var readOptions))
        {
            // Its ONLY redirect is its own input (`done < f`, `<<< "$s"`, a heredoc): read the source
            // straight into the loop header. bash runs this loop in the CURRENT shell (only a pipe makes
            // a subshell), but the general `Get-Content f | & { … }` form put it in a script block, so a
            // `return` in a function's read loop left only that block (`echo never` still ran).
            // With its own input, a body that reads stdin too (`while read a; do read b; ...; done < f`, a `cat` or a nested
            // read loop in the body) takes from the SAME input as the loop, line by line: the input becomes a stdin scope
            // and the loop reads its lines through the shared cursor. A body that reads nothing keeps iterating the records.
            if (!whileCmd.Redirects.IsDefaultOrEmpty
                && whileCmd.Redirects is [{ Fd: 0, Op: "<" or "<<" or "<<<", ReadWrite: false } only])
            {
                bool byName = MayRedirectFromStdin(only);
                string source = byName ? "" : ReadLoopSource(only);
                bool bodyReads = false;
                string readLoop = EmitWhileRead(readVar, readOptions,
                    () => { var b = EmitReadLoopBody(whileCmd.Body); bodyReads = b.Reads; return b.Text; },
                    () => bodyReads || byName ? ReadLoopFeed.Shared : new ReadLoopFeed(ReadLoopFeedKind.Records, source));
                // `done < "${1:-/dev/stdin}"`: the file, or the stdin around the loop, read line by line as the loop asks.
                // The scope is the loop's own (sealed): only a target that names stdin reads the enclosing one.
                if (byName)
                {
                    _stdinByName = true;
                    return SealedFromStdinProbe(() => PsBuild.InputRedirectGuardInline(
                        EmitInputRedirectTarget(only.Target, asText: true),
                        PsBuild.FileStdinScopeBody(PsBuild.InputRedirectPath, readLoop, "__psbash_rlin_prev" + _loopDepth), RedirectFailExit()));
                }
                // Inline (not a script block), so a `return` in a function's read loop still leaves the function.
                if (bodyReads)
                    readLoop = PsBuild.StdinScope(readLoop, "__psbash_rlin_prev" + _loopDepth, source);
                // `done < missing`: the redirect fails the loop (status 1, body never runs, and under set -e the script ends).
                if (only is { Op: "<" } && EmitInputRedirectTarget(only.Target, asText: true) is var readTarget && readTarget != "$null")
                    readLoop = PsBuild.InputRedirectGuardInline(readTarget, readLoop, RedirectFailExit());
                return readLoop;
            }

            // Otherwise as any compound: its own input (`done < in > out`) becomes the stdin scope its lines come from.
            string loop = EmitCompoundBody(whileCmd.Redirects, () => EmitWhileRead(readVar, readOptions, whileCmd.Body));
            return WithProcessSubAsText(true, () => ApplyCompoundRedirects(loop, whileCmd.Redirects));
        }

        return EmitCompoundBody(whileCmd.Redirects, () => EmitWhileLoop(whileCmd));
    }

    private static string EmitWhileLoop(Command.While whileCmd)
    {
        int depth = _loopDepth++;
        string label = PushLoopLabel(depth);
        try
        {
            var sb = new StringBuilder();

            // `while true` / `until false`: the condition never ends the loop; it only sets the status the body starts with.
            if (!IsHoistedCondition(whileCmd.Cond) && whileCmd.Cond is Command.Simple { Words.Length: 1 } constant
                && constant.EnvPairs.IsEmpty && constant.Redirects.IsEmpty
                && IsConstantStatusBuiltin(constant, out var succeeds) && succeeds != whileCmd.IsUntil)
            {
                sb.Append(label).Append("while ($true) { ");
                sb.Append(PsBuild.SetStatus(succeeds ? 0 : 1)).Append("; ").Append(EmitBody(whileCmd.Body)).Append(" }");
                return ApplyCompoundRedirects(sb.ToString(), whileCmd.Redirects);
            }

            // The condition is tested at the top of each pass (a hoisted one runs as a statement, so its output streams;
            // `continue` re-runs it, as bash does) and sets the status the body starts with. bash's loop status is the
            // last body command's, or 0 when the body never ran, never the failed condition's: the body's status is
            // saved per pass (0 before it, so a `continue` leaves 0) and restored when the condition ends the loop.
            string st = "$__psbash_wst" + depth;
            sb.Append(st).Append(" = 0; ").Append(label).Append("while ($true) { ");
            if (IsHoistedCondition(whileCmd.Cond))
            {
                sb.Append(EmitHoistedCondition(whileCmd.Cond));
                sb.Append("if (").Append(PsBuild.LastStatusTest(negate: !whileCmd.IsUntil)).Append(") { ");
            }
            else
            {
                string cond = EmitExpressionCondition(whileCmd.Cond);
                sb.Append(whileCmd.IsUntil ? "if (" + cond + ") { " : "if (-not (" + cond + ")) { ");
            }
            sb.Append(PsBuild.SetStatusTo(st)).Append("; break }; ");
            sb.Append(st).Append(" = 0; ");
            sb.Append(EmitBody(whileCmd.Body));
            sb.Append("; ").Append(st).Append(" = $global:LASTEXITCODE }");
            return ApplyCompoundRedirects(sb.ToString(), whileCmd.Redirects);
        }
        finally
        {
            PopLoopLabel();
            _loopDepth--;
        }
    }

    private static bool IsWhileRead(Command cond, out List<string> varNames, out ReadLoopOptions options)
    {
        varNames = new List<string>();
        options = default;
        string? ifs = null;
        bool raw = false;
        if (cond is not Command.Simple simple)
            return false;
        if (simple.Words.Length < 2)
            return false;
        if (GetLiteralValue(simple.Words[0]) != "read")
            return false;
        // The `while IFS=: read ...` idiom carries its field separator as an
        // EnvPair prefix on the read command, not as a word. Capture it so the
        // loop's field splitter uses the caller's IFS instead of whitespace.
        foreach (var pair in simple.EnvPairs)
        {
            if (pair.Name == "IFS")
                ifs = EmitAssignmentValue(pair.Value);
        }
        // Accept: read VAR  or  read -r VAR  or  read -r a b c.
        // EVERY non-flag word is a target variable — `read a b` splits the line
        // across both. Keeping only the last one (the old behavior) left `$a`
        // unset and dumped the whole line into `$b`.
        for (int i = 1; i < simple.Words.Length; i++)
        {
            var val = GetLiteralValue(simple.Words[i]);
            // `read -d DELIM` reads records, not lines, and every other flag that takes a value (`-u FD`, `-n N`, `-N N`,
            // `-t SECS`, `-p PROMPT`, `-a ARR`, `-i TEXT`) changes where or what is read: the generic loop
            // (Invoke-BashRead) handles them. Taken for a plain line loop, the flag's VALUE became a variable name
            // (`while read -u 3 a` read stdin into `$3`).
            if (val is not null && val.Length > 1 && val[0] == '-' && val[1] != '-' && val.AsSpan(1).IndexOfAny("adinNptu") >= 0)
                return false;
            if (val is not null && !val.StartsWith('-'))
                varNames.Add(val);
            else if (val is not null && val.Contains('r') && !val.StartsWith("--"))
                raw = true;
        }
        options = new ReadLoopOptions(ifs, raw);
        return varNames.Count > 0;
    }

    /// <summary>What a read loop's <c>read</c> asks for.</summary>
    /// <param name="Ifs">The PowerShell expression of its <c>IFS=</c> prefix, or null for the shell's own <c>$IFS</c>.</param>
    /// <param name="Raw"><c>-r</c>: a backslash is an ordinary character.</param>
    private readonly record struct ReadLoopOptions(string? Ifs, bool Raw)
    {
        public bool KeepsWholeLine => Raw && Ifs is "''" or "\"\"";
    }

    /// <summary>The records of a read loop's own input redirect, as an array expression: the file's
    /// lines (`/dev/null` = none) or the here-string / heredoc body — the same feeds
    /// <see cref="ApplyCompoundRedirects"/> pipes in.</summary>
    /// <summary>
    /// Stage that turns each input record into its plain text BEFORE the loop collects them with <c>@(.)</c>. A record is
    /// a PSObject carrying BashText/NoTrailingNewline note properties (several KB each on a PowerShell object); holding
    /// 100k of them for a <c>while read</c> over a file cost ~520 MB for 5 MB of text. The loop reads each record as
    /// <c>BashText</c> else its string, so a plain string is the same input at ~100 bytes per line. An unterminated record
    /// (a file's last line without a newline) stays an object: as a string it would be a whole line.
    /// </summary>
    private const string RecordText =
        "ForEach-Object { if ($null -ne $_ -and $_.PSObject.Properties['BashText']) { if ([PsBash.Cmdlets.BashRuntime]::IsUnterminated($_)) { $_ } else { \"$($_.BashText)\" } } else { \"$_\" } }";
    private static string ReadLoopSource(Redirect input)
    {
        if (input.Here is { } here)
            return $"@({EmitHereDocLiteral(here)} | Emit-BashLine | {RecordText})";
        var target = EmitInputRedirectTarget(input.Target, asText: true);
        return target == "$null" ? "@()" : $"@(Invoke-BashCat {target} -RawStdinBytes | {RecordText})";
    }

    /// <param name="varNames">The <c>read</c> variables, bound per line as loop variables.</param>
    /// <param name="options">The <c>read</c>'s <c>IFS=</c> prefix and <c>-r</c>.</param>
    /// <param name="body">The loop body.</param>
    /// <param name="sourceExpr">The records to iterate when the loop has its own input redirect
    /// (<see cref="ReadLoopSource"/>); null = the shared stdin cursor.</param>
    /// <param name="recordTail">With <paramref name="sourceExpr"/>: a statement run after each record's lines are all done
    /// (skipped by a <c>break</c> or <c>return</c> out of the record).</param>
    private static string EmitWhileRead(List<string> varNames, ReadLoopOptions options, Command body, string? sourceExpr = null, string? recordTail = null) =>
        EmitWhileRead(varNames, options, () => EmitBody(body),
            () => sourceExpr is not null ? new ReadLoopFeed(ReadLoopFeedKind.Records, sourceExpr, recordTail) : ReadLoopFeed.Shared);

    /// <summary>Where a read loop takes its input from.</summary>
    private enum ReadLoopFeedKind
    {
        /// <summary>The shared stdin (<c>$global:__BashStdIn</c>), one line per pass (<see cref="PsBuild.SharedStdinNextLine"/>).</summary>
        Shared,
        /// <summary>An array expression of records (<see cref="ReadLoopSource"/>, or the one record of a streamed stage).</summary>
        Records,
    }

    /// <summary>A read loop's input; <paramref name="RecordTail"/> runs after each record of <see cref="ReadLoopFeedKind.Records"/>.</summary>
    private readonly record struct ReadLoopFeed(ReadLoopFeedKind Kind, string? Records = null, string? RecordTail = null)
    {
        public static ReadLoopFeed Shared => new(ReadLoopFeedKind.Shared);
    }

    /// <summary>
    /// A read loop's body, emitted as inside a stdin scope first (as a function body is): unless it is PROVEN to read
    /// nothing (<see cref="ProbeStdinScope"/>: a <c>read</c>, a fed <c>cat</c>/<c>head</c>, a nested read loop, but also
    /// anything the emitter cannot see into -- a function, a program, eval / source text, a background job) it keeps that
    /// text and the loop must read the same stdin, line by line. A body proven to read nothing is emitted again outside
    /// any scope, as it always was (inside a scope no fused pipeline is formed, so the scoped text is not reused).
    /// </summary>
    private static (string Text, bool Reads) EmitReadLoopBody(Command body)
    {
        var probe = ProbeStdinScope(() => EmitBody(body));
        if (probe.Reads) return probe;
        return (WithStdinScope(false, () => EmitBody(body)), false);
    }

    /// <param name="varNames">The <c>read</c> variables, bound per line as loop variables.</param>
    /// <param name="options">The <c>read</c>'s <c>IFS=</c> prefix and <c>-r</c>.</param>
    /// <param name="emitBody">Emits the loop body (run inside the loop's labels and bindings).</param>
    /// <param name="feedFor">The loop's input, decided once the body has been emitted.</param>
    private static string EmitWhileRead(List<string> varNames, ReadLoopOptions options, Func<string> emitBody, Func<ReadLoopFeed> feedFor)
    {
        // The `read` variables are this loop's bindings. Like every shell variable they live in the store, where the
        // body and the functions it calls read them; noted as loop variables, RC-7 word-splitting does not splat them
        // (a `read` var holds a single bound field, exactly like a for-loop variable).
        var entered = new List<(string Name, (bool Added, string? Captured) Entered)>(varNames.Count);
        foreach (var name in varNames)
            entered.Add((name, EnterLoopVariable(name)));

        // A real (labelled) loop, not a `ForEach-Object` pipeline: inside a ForEach-Object script
        // block `break` does not stop the pipeline — it unwinds to the nearest ENCLOSING loop, and
        // with none it ended the whole script (`while read …; do break; done < f; echo after`
        // printed nothing after the loop); `continue` acted like break and `return` only ended the
        // current line. Two PS loops — records, then the lines of a record (one record can carry
        // several) — so `break` names the outer label and `continue` the inner one.
        int depth = _loopDepth++;
        string recLabel = "__psbash_l" + depth, lineLabel = "__psbash_lc" + depth;
        (_loopLabels ??= new()).Add((recLabel, lineLabel));
        string bodyText;
        try
        {
            bodyText = emitBody();
        }
        finally
        {
            PopLoopLabel();
            _loopDepth--;
            for (int i = entered.Count - 1; i >= 0; i--)
                LeaveLoopVariable(entered[i].Name, entered[i].Entered);
        }

        // Bind the read variable to the current line at the top of the loop body: the shell variable
        // (BindLoopVariable), which the body reads like any other. The
        // old approach text-rewrote every `$VAR` in the emitted body to `$_`, which
        // clobbered occurrences of the name inside single-quoted PS literals (e.g. a
        // bash `'has $line literal'` that must stay literal), corrupting output.
        // The fields are cut at run time by the splitter the `read` builtin uses (ReadFields): the shell's $IFS is known only then.
        string Bind(string line) => options.KeepsWholeLine && varNames.Count == 1
            ? BindLoopVariable(varNames[0], line)
            : varNames.Count == 1
                ? BindLoopVariable(varNames[0], PsBuild.ReadFields(line, 1, escaped: !options.Raw, options.Ifs))
                : "$__psbash_readf = " + PsBuild.ReadFields(line, varNames.Count, escaped: !options.Raw, options.Ifs) + "; "
                    + string.Concat(varNames.Select((v, i) => BindLoopVariable(v, $"$__psbash_readf[{i}]")));
        string bind = Bind("$_");

        // The lines of one record (ReadLoopJoiner, BashRuntime.ReadLoopLines): its text, the trailing newline dropped, split,
        // and the CR of a CRLF ending dropped (PsBash.Core.CrLf: `while read -r l; do …; done < f` of a Windows file kept a
        // CR per line). A line no newline ends waits in the joiner for the next record.
        string rec = "$__psbash_rec" + depth;
        string joiner = ReadLoopJoinerVar(depth);
        // Each pass starts after `read` succeeded: the body's `$?` is 0 (not the previous pass's last status).
        string inner = $":{lineLabel} foreach ($_ in {joiner}.Lines({rec})) {{ {PsBuild.SetStatus(0)}; {bind}{bodyText} }}";

        var feed = feedFor();
        // Reading a shared stdin (a `read` or `cat` before the loop may already have advanced it), each pass takes ONE
        // line through the cursor every reader in the body advances too, so `read a` in the condition and `read b` in the
        // body pair the lines as in bash. A pass that took a whole record (one can carry several lines) left a body
        // reader only the records after it. The cursor is pulled per line: nothing is drained up front.
        // The `read` that finds no more input assigns the unterminated last line, cut as any line, or "" to its variables
        // (`while read q; do :; done <<< x; echo "[$q]"` prints []), and a `break` leaves them as they were: the assignment
        // ends a one-pass block that `break` leaves. A streamed stage gets here after every record, not at the end of its
        // input, and is a subshell whose variables nothing reads afterwards: it only clears them.
        string atEof;
        string loop;
        if (feed.Kind == ReadLoopFeedKind.Shared)
        {
            atEof = Bind(PsBuild.ReadLoopRest);
            loop = $"{PsBuild.ReadLoopRest} = ''; :{recLabel}r while ($null -ne ({rec} = {(options.Raw ? PsBuild.SharedStdinNextLine : PsBuild.SharedStdinNextEscapedLine)})) {{ :{lineLabel} foreach ($_ in @({rec})) {{ {PsBuild.SetStatus(0)}; {bind}{bodyText} }} }}";
        }
        else if (feed.RecordTail is null)
        {
            atEof = Bind(joiner + ".Rest");
            loop = $"{joiner} = {PsBuild.NewReadLoopJoiner(options.Raw)}; :{recLabel}r foreach ({rec} in {feed.Records}) {{ {inner} }}";
        }
        else
        {
            atEof = string.Concat(varNames.Select(v => BindLoopVariable(v, "''")));
            loop = $":{recLabel}r foreach ({rec} in {feed.Records}) {{ {inner}; {feed.RecordTail} }}";
        }
        return $":{recLabel} do {{ {loop}; {atEof}}} while ($false)";
    }

    /// <summary>The variable that holds a read loop's line joiner; a streamed stage makes it before the first record.</summary>
    private static string ReadLoopJoinerVar(int depth) => "$__psbash_rj" + depth;

    private static string? ExtractArithVar(ArithmeticSyntax? init) =>
        init?.Root is ArithmeticExpr.Assignment assignment ? assignment.Name : null;

    /// <summary>
    /// The init or step clause of <c>for ((init; cond; step))</c> on line <paramref name="line"/>: a diagnostic in it
    /// names the <c>for</c>'s line (<c>s.sh: line 6: ((: i&lt;1/0: division by 0</c>) -- recorded in the clause, which
    /// runs again after the body recorded later lines.
    /// </summary>
    /// With <paramref name="failed"/>, the clause sets that variable to whether it failed: a failed evaluation yields no
    /// value (the condition's test, <see cref="EmitArithConditionExpr"/>), and bash then ends the loop with status 1.
    private static string EmitForArithClause(ArithmeticSyntax? syntax, int line, string failed = "")
    {
        if (syntax is null) return "";
        string evaluation = WithConditionLine(new Command.ArithCommand(syntax, line), EmitArithmeticInvocation(syntax, ArithCommandLabel));
        return failed.Length == 0 ? "$null = " + evaluation : failed + " = @(" + evaluation + ").Count -eq 0";
    }

    /// <summary>The variable that records a failed clause of a <c>for ((;;))</c> (none when all three are empty).</summary>
    private static string ForArithFailedVar(Command.ForArith forArith, int depth)
        => forArith.Init is null && forArith.Cond is null && forArith.Step is null ? "" : "$__psbash_afe" + depth;

    /// <summary>
    /// Condition clause of a C-style <c>for ((init; cond; step))</c> header.
    /// An empty clause is bash's infinite-true loop, and PowerShell treats an
    /// empty <c>for</c> condition the same, so it emits nothing. A non-empty
    /// clause is evaluated through <see cref="EmitArithConditionExpr"/> so the
    /// FULL C operator set is honored by <c>Invoke-BashArith</c> — in
    /// particular the <c>&lt;&lt;</c>/<c>&gt;&gt;</c> shift operators that the
    /// old naive <c>&lt;</c>/<c>&gt;</c> string-replace shredded (e.g.
    /// <c>i &lt; (n&lt;&lt;1)</c> became <c>[int]$env:n -lt -lt 1</c>, an
    /// invalid PowerShell parse). Mirrors how a standalone/if/while
    /// <c>(( … ))</c> condition is emitted.
    /// </summary>
    /// With <paramref name="failed"/>, a failed evaluation (no value: `for ((;1/0;))`) also sets that variable, so the
    /// loop ends with status 1 rather than the last body command's.
    private static string EmitForArithCondition(ArithmeticSyntax? syntax, int line, string failed = "")
    {
        if (syntax is null) return "";
        var cmd = new Command.ArithCommand(syntax, line);
        if (failed.Length == 0) return WithConditionLine(cmd, EmitArithConditionExpr(syntax));
        string values = failed + "v";
        return WithConditionLine(cmd, "(@(" + values + " = @(" + EmitArithmeticInvocation(syntax, ArithCommandLabel) + "); "
            + failed + " = " + values + ".Count -eq 0; " + values + ") -ne 0)");
    }
}
