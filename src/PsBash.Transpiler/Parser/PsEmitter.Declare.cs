using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// The declaration builtins: local, declare / typeset, readonly and export, with operands known now or only at run time. The
// assignment itself: PsEmitter.Assignments.cs.
public static partial class PsEmitter
{
    /// <summary>While the in-function form of a run-time array declaration is emitted (<see cref="EmitRunTimeArrayLocals"/>):
    /// the array is the running function's (`$name`), not the shell's global.</summary>
    [ThreadStatic] private static bool _evalLocalArrays;

    /// <summary>A run-time array declaration is being split into its two forms (<see cref="EmitRunTimeArrayLocals"/>).</summary>
    [ThreadStatic] private static bool _runTimeLocalSplit;

    [ThreadStatic] private static bool _inArrayKindGuard;

    /// <summary>
    /// `declare -A a=(...)` / `declare -a a=(...)` refuses to change the kind of an existing array (run-time check). Not
    /// in a function: there `declare` makes a new local.
    /// </summary>
    private static bool NeedsArrayKindGuard(Command.ShAssignment cmd) =>
        !_inArrayKindGuard && !_evalLocalArrays && cmd.IsDeclare && !cmd.IsLocal && (cmd.IsAssoc || cmd.IsIndexed) && _functionDepth == 0;

    /// <summary>
    /// The arrays a declaration in eval or sourced text at its top declares (<c>local -a a=(1 2)</c>, <c>local -A m</c>,
    /// <c>declare -A m=(...)</c>; not <c>-g</c>, not <c>readonly</c>): the text cannot know whether a function runs it, and
    /// while one does each is that function's local, as in bash. Null when there is none.
    /// </summary>
    private static List<string>? RunTimeArrayLocals(Command.ShAssignment cmd)
    {
        if (!EvalTextAtTop || _dynLocals is not null || cmd.IsNameref || cmd.IsGlobal || !(cmd.IsLocal || cmd.IsDeclare)) return null;
        List<string>? names = null;
        foreach (var p in cmd.Pairs)
            if (!p.Name.Contains('[') && IsValidVarName(p.Name) && !PowerShellOwnedVariables.Contains(p.Name)
                && (p.ArrayValue is not null || p.Value is null && (cmd.IsAssoc || cmd.IsIndexed)))
                (names ??= new List<string>()).Add(p.Name);
        return names;
    }

    /// <summary>
    /// <see cref="RunTimeArrayLocals"/>: both forms, the one that runs chosen then (<see cref="PsBuild.WhenInFunction"/>). In
    /// a function each array is a PowerShell variable of the scope the text runs in (the function's: eval text runs
    /// there), listed as its local array (a callee's write reaches it, VarFrameStack.ArraySlot), its attributes put aside
    /// until the function returns. At the top level it is the shell's global, as before.
    /// REGRESSION: <c>f() { local -a "$1"; }; f 'a=(1 2)'</c> left a global a after f returned.
    /// </summary>
    private static string EmitRunTimeArrayLocals(Command.ShAssignment cmd, List<string> names)
    {
        _runTimeLocalSplit = true;
        try
        {
            _globalArrayWrites = true;
            string atTop;
            try { atTop = EmitShAssignment(cmd); }
            finally { _globalArrayWrites = false; }
            var inFunction = new StringBuilder(PsBuild.SetStatus(0)).Append("; ").Append(PsBuild.LocalArrays(names));
            foreach (var n in names)
                inFunction.Append("[PsBash.Cmdlets.VarFrameStack]::LocalAttributes(").Append(PsBuild.SingleQuote(n)).Append("); ");
            _evalLocalArrays = true;
            try { inFunction.Append(EmitShAssignment(cmd)); }
            finally { _evalLocalArrays = false; }
            return PsBuild.WhenInFunction(inFunction.ToString(), atTop);
        }
        finally { _runTimeLocalSplit = false; }
    }

    /// <summary>
    /// The whole-array target of `declare -g a=(...)` in a function, or in eval / sourced text a function may run: the
    /// shell's global even when a running function holds a local array of the name (PsBuild.GlobalArraySlot). Null
    /// otherwise: `readonly` and a later write keep the array in sight, as in bash (`f() { local -a g=(l); declare -ga
    /// g=(x); g+=(y); }` leaves the local `l y` and the global `x`). REGRESSION: `declare -ga` wrote the local, statically
    /// and from run-time text.
    /// </summary>
    private static string? GlobalDeclarationTarget(Command.ShAssignment cmd, string name) =>
        cmd.RequestsGlobal && (_functionDepth > 0 || EvalTextAtTop) && ResolveNameref(name) is var target && IsValidVarName(target)
            ? PsBuild.GlobalArraySlot(target) : null;

    /// <summary>
    /// <c>local -p [NAME...]</c> in a function: its locals as <c>declare</c> lines. A named variable that is not one of
    /// the function's locals is "local: NAME: not found", status 1 (it printed the global, as <c>declare -p</c> does).
    /// </summary>
    private static string EmitLocalListing(Command.Simple cmd, HashSet<string> fnLocals)
    {
        static CompoundWord Lit(string s) => new(ImmutableArray.Create<WordPart>(new WordPart.Literal(s)));
        var named = cmd.Words.Skip(1).Select(GetLiteralValue).Where(s => s != "-p").Select(s => s!).ToList();
        var listed = named.Count == 0 ? fnLocals.ToList() : named.Where(fnLocals.Contains).ToList();
        var missing = named.Where(n => !fnLocals.Contains(n)).ToList();
        var parts = new List<string>();
        if (listed.Count > 0)
            parts.Add(EmitPassthrough("Invoke-BashDeclare", ImmutableArray.Create(Lit("-p")).AddRange(listed.Select(Lit))));
        foreach (var n in missing)
            parts.Add(PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote("local: " + n + ": not found")));
        if (missing.Count > 0)
            parts.Add(PsBuild.SetStatus(1));
        // The redirects (`local -p a b 2>/dev/null`) apply to the "not found" lines too, so they wrap the whole list.
        return EmitMappedStandalone(cmd, parts.Count == 1 ? parts[0] : "& { " + string.Join("; ", parts) + " }");
    }

    // `local`, `local -p`, `local -p a b`: a listing (no assignments, no other flags).
    private static bool IsLocalListing(Command.Simple cmd)
    {
        for (int k = 1; k < cmd.Words.Length; k++)
            if (GetLiteralValue(cmd.Words[k]) is not { } s || s.Contains('=') || (s.StartsWith('-') && s != "-p") || s.Length == 0) return false;
        return true;
    }

    // `declare $var="x"`, `export "$k=$v"`, `readonly $n=1`: the variable NAME is only known at run time, so the
    // static declaration machinery cannot see it. Assign the named scalar directly (the value is data, never re-parsed).
    /// <summary>
    /// `local "$1"` / `local $1` / `readonly $two $one`: the names (and any `=value`) exist only at run time, so the
    /// declaration runs through the run-time eval, which declares a calling function's locals. A quoted word stays one
    /// word (`printf %q`: `local "$1"` with `x=y a=b` makes x='y a=b'); an unquoted one is split by the eval, as bash
    /// splits it. Without this the builtin fell to command lookup: "local: command not found".
    /// </summary>
    private static bool TryEmitRuntimeNamedDeclaration(string name, Command.Simple cmd, out string result, bool operandsAreOrdinaryWords = false)
    {
        result = "";
        static bool IsExpansion(WordPart p) => p is WordPart.SimpleVarSub or WordPart.BracedVarSub or WordPart.CommandSub;
        bool anyDynamic = false;
        var evalWords = ImmutableArray.CreateBuilder<CompoundWord>();
        evalWords.Add(new CompoundWord([new WordPart.Literal(name)]));
        foreach (var w in cmd.Words.Skip(1))
        {
            if (w.Parts.IsDefaultOrEmpty) return false;
            if (GetLiteralValue(w) is { Length: > 1 } opt && opt[0] is '-' or '+' && opt.Skip(1).All(char.IsAsciiLetter))
            {
                evalWords.Add(w);
                continue;
            }
            // A literal operand (`x`, `k=~/x`, `-a`) is passed on as written; one with other characters is quoted.
            if (w.Parts.All(p => p is WordPart.Literal) && GetLiteralValue(w) is { Length: > 0 } lit)
            {
                evalWords.Add(lit.All(c => char.IsAsciiLetterOrDigit(c) || "_=+-./:,@%~".Contains(c))
                    ? w : new CompoundWord([new WordPart.SingleQuoted(PsBuild.BashSingleQuote(lit))]));
                continue;
            }
            // Behind `builtin`/`command` every operand expands like a command argument (split, globbed). A quoted array
            // (`typeset -"${a[@]}"`, a=(x foo=F)) is one operand per element: `typeset -x foo=F`.
            if (w.Parts.All(IsExpansion) || operandsAreOrdinaryWords || IsQuotedArrayAllWord(w) || IsQuotedListWord(w))
            {
                // The FIELDS of `$names` are names, never code: eval gets each one single-quoted
                // ("$(for w in $names; do printf '%s ' "${w@Q}"; done)"), so `a;echo x` stays one word.
                anyDynamic = true;
                evalWords.Add(QuotedFieldsForEval(w, "%s "));
                continue;
            }
            if (w.Parts.Length == 1 && w.Parts[0] is WordPart.DoubleQuoted dq && !dq.Parts.IsDefaultOrEmpty && dq.Parts.All(IsExpansion))
            {
                anyDynamic = true;
                evalWords.Add(QuotedFieldsForEval(w, "%s"));
                continue;
            }
            // `export NIX_LDFLAGS${role_post}+=" -L$1/lib64"`: a name glued to an expansion is not an assignment word, so
            // bash expands it like an ordinary operand (split, globbed) and the builtin reads NAME+=VALUE from the result.
            // Each field reaches the eval quoted (${w@Q}), as above. It fell to command lookup: "export: command not found".
            // `local "m=$1"` / `local m"$s"=1` too: the eval's `local 'm=a b*'` is the declaration with its local frame
            // (TryEmitQuotedStaticDeclaration). It was assigned straight to the variable and outlived the function.
            // (`export "X=$v"` keeps the direct assignment below, which sets the attribute; a local needs its frame.)
            bool local = name == "local";
            if (name is "export" or "local"
                && w.Parts.Any(p => IsExpansion(p) || local && p is WordPart.DoubleQuoted { Parts: var inner } && inner.Any(IsExpansion))
                && w.Parts.Any(p => p is WordPart.Literal { Value: var l } && l.Contains('=')
                    || local && p is WordPart.DoubleQuoted { Parts: var dqParts } && dqParts.Any(q => q is WordPart.Literal { Value: var dl } && dl.Contains('='))))
            {
                anyDynamic = true;
                evalWords.Add(QuotedFieldsForEval(w, "%s "));
                continue;
            }
            return false;
        }
        if (!anyDynamic) return false;
        if (name == "readonly") _runtimeReadonly = true; // `readonly $names`: the names are known only at run time
        result = EmitEval(evalWords.ToImmutable(), out _);
        // `readonly $names 2>/dev/null`: the redirect belongs to the declaration the eval runs.
        var redirects = cmd.Redirects;
        if (!redirects.IsDefaultOrEmpty)
            result = RedirectGroup(result, body => PsBuild.WithRedirectTail(body, tail => AppendRedirectTail(tail, redirects)));
        return true;
    }

    /// <summary>
    /// Whether an operand of a wrapped declaration builtin (an ordinary word) expands unlike the declaration's own: an
    /// unquoted expansion is split and globbed, and one before the first <c>=</c> makes the name a run-time one. The
    /// emitter's side of <c>BashParser.OperandExpandsAsAWord</c>.
    /// </summary>
    private static bool ExpandsAsAWord(CompoundWord w)
    {
        bool sawEquals = false;
        foreach (var p in w.Parts)
        {
            switch (p)
            {
                case WordPart.Literal { Value: var l }:
                    sawEquals |= l.Contains('=');
                    break;
                case WordPart.EscapedLiteral or WordPart.SingleQuoted:
                    break;
                case WordPart.DoubleQuoted { Parts: var dq }:
                    if (!sawEquals && dq.Any(q => q is not (WordPart.Literal or WordPart.EscapedLiteral))) return true;
                    break;
                default:
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// <c>local 'm=a b*'</c>: a quoted NAME=VALUE operand with nothing left to expand is the declaration
    /// <c>local m='a b*'</c> (the builtin reads the assignment from the expanded word, as bash does), so it gets the
    /// function's local frame like a written one. Every run-time <c>local</c> arrives in this form: the eval of
    /// <c>local "$x"</c>, <c>local "m=$1"</c>, <c>builtin local m=$1</c>, <c>\local m=$x</c> hands each field over
    /// single-quoted (<see cref="QuotedFieldsForEval"/>). REGRESSION: it was assigned straight to the variable and
    /// outlived the function (<c>f() { \local m="$1"; }; f "a b*"; echo "${m-unset}"</c> printed a b*; bash: unset).
    /// Only a valid NAME (and plain flags); anything else keeps its path and its diagnostics.
    /// <para>The same for <c>declare</c>/<c>typeset</c> in text built at run time (<c>declare "$2"</c>, <c>$dc v=1</c>,
    /// <c>command declare v=$1</c> hand <c>declare 'v=1'</c> over): the written declaration
    /// <c>declare v='1'</c> is the running function's local (<see cref="RunTimeDeclareScope"/>). REGRESSION: it was
    /// assigned straight to the variable, so <c>f(){ dc=declare; $dc wv=1; }; f</c> left wv set (bash: unset).</para>
    /// </summary>
    private static bool TryEmitQuotedStaticDeclaration(string name, Command.Simple cmd, out string result)
    {
        result = "";
        bool declares = name is "declare" or "typeset" && _context == TranspileContext.Eval;
        if (!(name == "local" || declares) || !cmd.EnvPairs.IsDefaultOrEmpty || !cmd.HereDocs.IsDefaultOrEmpty) return false;
        var text = new StringBuilder(name);
        bool anyQuotedPair = false, arrayFlag = false, anyCompound = false;
        int pairWords = 0;
        foreach (var w in cmd.Words.Skip(1))
        {
            if (TryGetStaticArgValue(w) is not { } s) return false;
            bool bare = w.Parts.All(p => p is WordPart.Literal);
            if (bare && s.Length > 1 && s[0] is '-' or '+' && s.Skip(1).All(char.IsAsciiLetter))
            {
                if (s[0] == '-') arrayFlag |= s.Contains('a') || s.Contains('A');
                text.Append(' ').Append(s);
                continue;
            }
            int eq = s.IndexOf('=');
            string varName = eq < 0 ? s : eq > 0 && s[eq - 1] == '+' ? s[..(eq - 1)] : s[..eq];
            if (!IsValidVarName(varName)) return false;
            pairWords++;
            // `local -a 'a=(1 2)'` / `declare -A "$1"` holding m=([k]=v): with -a or -A the expanded word is an array
            // assignment, whose value bash parses as the compound (expanding inside it), not the scalar "(1 2)".
            string value = eq < 0 ? "" : s[(eq + 1)..];
            bool compound = arrayFlag && eq >= 0 && value.Length >= 2 && value[0] == '(' && value[^1] == ')';
            anyCompound |= compound;
            text.Append(' ').Append(eq < 0 ? s : s[..(eq + 1)] + (compound ? value : PsBuild.BashSingleQuote(value)));
            // The rebuilt `declare v='1'` keeps NAME= bare, so it is not taken for a quoted pair again.
            anyQuotedPair |= eq >= 0 && !bare && !(declares && w.Parts[0] is WordPart.Literal first && first.Value.Contains('='));
        }
        if (!anyQuotedPair) return false;
        Command? parsed;
        try { parsed = BashParser.Parse(text.ToString()); }
        catch (ParseException) when (anyCompound) { return false; }
        // A compound value is the declaration's own words only: one that closes the list early (`(1); cmd)`) or adds a
        // pair is not rebuilt (bash reads it as words of the array, never as commands).
        if (anyCompound && !(parsed is Command.ShAssignment { } whole && whole.Pairs.Length == pairWords)) return false;
        if (parsed is Command.ShAssignment declaration)
            result = EmitCommand(cmd.Redirects.IsDefaultOrEmpty ? declaration : declaration with { Redirects = cmd.Redirects });
        else if (declares && parsed is Command.Simple written)
            result = EmitCommand(cmd.Redirects.IsDefaultOrEmpty ? written : written with { Redirects = cmd.Redirects });
        else return false;
        return true;
    }

    /// <summary>
    /// "$(for __psbash_declw in WORD; do printf FORMAT "${__psbash_declw@Q}"; done)": each field of WORD single-quoted for
    /// the eval. `%q` would leave a `~` after `=` bare, and the eval then tilde-expands the assignment (bash keeps
    /// `const=~/src` from `readonly "$binding"` as written).
    /// </summary>
    private static CompoundWord QuotedFieldsForEval(CompoundWord w, string format)
    {
        const string fieldVar = "__psbash_declw";
        // Only a field that needs it is quoted: the declaration builtins read a plain name or flag (`m`, `-x`, `k=v`) as
        // text, and `'-x'` / `'1a=3'` would reach them as quoted words. Empty, blank, `~`, `;`, `$`, quote and glob
        // characters are quoted, so the eval sees them as data.
        var quoteField = BashParser.Parse(
            "case $" + fieldVar + " in ''|*[!A-Za-z0-9_=+./:,@%-]*) printf '" + format + "' \"${" + fieldVar + "@Q}\";; "
            + "*) printf '" + format + "' \"$" + fieldVar + "\";; esac")
            ?? throw new InvalidOperationException("QuotedFieldsForEval: the field quoting snippet did not parse");
        var fields = new Command.ForIn(fieldVar, [w], quoteField, ExplicitIn: true);
        return new CompoundWord([new WordPart.DoubleQuoted([new WordPart.CommandSub(fields)])]);
    }

    /// <summary>
    /// `declare b[2]=y`, `local -a c[i+1]=$v`, `declare a[a[0]=1]=X`: an element initializer declares NAME (with the
    /// command's flags) and then assigns the element like `b[2]=y`. The word was globbed and handed to declare, which
    /// reported "b[2]=y: not found".
    /// </summary>
    private static bool TryEmitElementDeclaration(Command.Simple cmd, out string result)
    {
        result = "";
        if (cmd.Words.Length < 2 || GetLiteralValue(cmd.Words[0]) is not ("declare" or "typeset" or "local")) return false;
        // `declare a[ a[2]=3 ]=Y`: unlike an assignment statement, a declare operand is split at the blanks first
        // (`a[` and `]=Y` are then invalid identifiers).
        if (cmd.Words.Skip(1).Any(w => TrySplitElementInitializer(w, out var n, out _, out _) && n.Any(char.IsWhiteSpace)))
        {
            var resplit = new List<CompoundWord> { cmd.Words[0] };
            foreach (var w in cmd.Words.Skip(1))
            {
                if (!TrySplitElementInitializer(w, out var n, out _, out _) || !n.Any(char.IsWhiteSpace)) { resplit.Add(w); continue; }
                int run = 0;
                var lead = new StringBuilder();
                while (run < w.Parts.Length && w.Parts[run] is WordPart.Literal or WordPart.GlobPart)
                    lead.Append(w.Parts[run++] switch { WordPart.Literal l => l.Value, WordPart.GlobPart g => g.Pattern, _ => "" });
                var fields = lead.ToString().Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries);
                for (int k = 0; k < fields.Length; k++)
                    resplit.Add(new CompoundWord(k < fields.Length - 1
                        ? [new WordPart.Literal(fields[k])]
                        : [new WordPart.Literal(fields[k]), .. w.Parts.Skip(run)]));
            }
            result = EmitSimple(cmd with { Words = [.. resplit] });
            return true;
        }
        // `declare -r ro[0]=1` makes ro a readonly (empty) array and then refuses the element: an error (status 0), and
        // unlike an assignment statement the rest of the line still runs.
        bool readonlyFlag = cmd.Words.Skip(1).Any(w => GetLiteralValue(w) is { Length: > 1 } f && f[0] == '-' && f.Contains('r'));
        bool hasArrayFlag = cmd.Words.Skip(1).Any(w => GetLiteralValue(w) is { Length: > 1 } f && f[0] == '-' && (f.Contains('a') || f.Contains('A')));
        var flags = new List<CompoundWord>();
        var elements = new List<(string Name, AssignOp Op, CompoundWord Value)>();
        var others = new List<CompoundWord>();
        foreach (var w in cmd.Words.Skip(1))
        {
            if (TrySplitElementInitializer(w, out var elemName, out var op, out var value)) elements.Add((elemName, op, value));
            else if (GetLiteralValue(w) is { Length: > 1 } f && f[0] is '-' or '+') flags.Add(w);
            else others.Add(w);
        }
        if (elements.Count == 0) return false;
        var sbOut = new StringBuilder();
        if (others.Count > 0)
            sbOut.Append(EmitSimple(cmd with { Words = [cmd.Words[0], .. flags, .. others], Redirects = [] })).Append("; ");
        foreach (var (elemName, op, value) in elements)
        {
            string baseName = elemName[..elemName.IndexOf('[')];
            CompoundWord[] declFlags = readonlyFlag && !hasArrayFlag ? [new CompoundWord([new WordPart.Literal("-a")]), .. flags] : [.. flags];
            sbOut.Append(EmitSimple(cmd with { Words = [cmd.Words[0], .. declFlags, new CompoundWord([new WordPart.Literal(baseName)])], Redirects = [] }))
                 .Append("; ");
            if (readonlyFlag)
                sbOut.Append(PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"{baseName}: readonly variable"))).Append("; ");
            else
                sbOut.Append(EmitStatement(new Command.ShAssignment([new Assignment(elemName, op, value)]))).Append("; ");
        }
        sbOut.Append(PsBuild.SetStatus(0));
        result = ApplyCompoundRedirects(sbOut.ToString(), cmd.Redirects);
        return true;
    }

    /// <summary>`NAME[subscript]=value` / `NAME[subscript]+=value` as one word (the subscript may nest brackets):
    /// the element name `NAME[subscript]`, the operator, and the value word.</summary>
    private static bool TrySplitElementInitializer(CompoundWord word, out string elemName, out AssignOp op, out CompoundWord value)
    {
        elemName = ""; op = AssignOp.Equal; value = word;
        if (word.Parts.IsDefaultOrEmpty) return false;
        // The parser splits `b[2]=y` into literal and glob parts: join the leading unquoted run, remembering where
        // each part ends, so the value keeps the parts after the `=`.
        var text = new StringBuilder();
        var partEnds = new List<int>();
        foreach (var part in word.Parts)
        {
            if (part is WordPart.Literal lit) text.Append(lit.Value);
            else if (part is WordPart.GlobPart glob) text.Append(glob.Pattern);
            else break;
            partEnds.Add(text.Length);
        }
        string s = text.ToString();
        int i = 0;
        while (i < s.Length && (char.IsAsciiLetterOrDigit(s[i]) || s[i] == '_')) i++;
        if (i == 0 || char.IsAsciiDigit(s[0]) || i >= s.Length || s[i] != '[') return false;
        int close = BashLexer.SubscriptClose(s, i);
        if (close < 0 || close == i + 1) return false;
        int eq = close + 1;
        if (eq + 1 < s.Length && s[eq] == '+' && s[eq + 1] == '=') { op = AssignOp.PlusEqual; eq += 2; }
        else if (eq < s.Length && s[eq] == '=') eq += 1;
        else return false;
        elemName = s[..(close + 1)];
        int consumed = 0;
        while (partEnds[consumed] < eq) consumed++;
        var parts = word.Parts.RemoveRange(0, consumed + 1);
        if (eq < partEnds[consumed]) parts = parts.Insert(0, new WordPart.Literal(s[eq..partEnds[consumed]]));
        value = new CompoundWord(parts);
        return true;
    }

    private static bool TryEmitDynamicAssignmentBuiltin(Command.Simple cmd, out string result)
    {
        result = "";
        // `builtin export z=$x`, `command readonly c=$x`, `\builtin declare d=$x`: behind a wrapper the operands are
        // ORDINARY words (bash 5.2): with x='a b', `z=$x` splits into `z=a` and `b`. The parser leaves such a
        // declaration a plain command when an operand has an expansion; it runs through the run-time eval.
        int wrap = 0;
        while (wrap < cmd.Words.Length - 1 && TryGetStaticArgValue(cmd.Words[wrap]) is "builtin" or "command") wrap++;
        if (wrap > 0 && TryGetStaticArgValue(cmd.Words[wrap]) is { } wrapped && wrapped is "declare" or "typeset" or "local" or "export" or "readonly")
        {
            var inner = cmd with { Words = [NoAliasWord(wrapped), .. cmd.Words.Skip(wrap + 1)] };
            // An operand expanded only inside double quotes after NAME= (`builtin typeset t="$x"`) is neither split nor
            // globbed: the same as the declaration's, which needs no run-time transpile (BashParser.OperandExpandsAsAWord).
            if (inner.Words.Skip(1).Any(ExpandsAsAWord)
                && TryEmitRuntimeNamedDeclaration(wrapped, inner, out result, operandsAreOrdinaryWords: true))
                return true;
            result = EmitSimple(inner);
            return true;
        }
        var name = cmd.Words.Length < 2 ? null : GetLiteralValue(cmd.Words[0]);
        if (name is not ("declare" or "typeset" or "local" or "export" or "readonly"))
            return false;
        if (TryEmitQuotedStaticDeclaration(name, cmd, out result)) return true;
        static bool IsDynamicAssignment(CompoundWord w)
        {
            if (w.Parts.IsDefaultOrEmpty) return false;
            bool dynamicFirst = w.Parts[0] is WordPart.SimpleVarSub or WordPart.BracedVarSub or WordPart.DoubleQuoted or WordPart.SingleQuoted;
            if (!dynamicFirst) return false;
            static bool HasEquals(ImmutableArray<WordPart> ps) => ps.Any(p => p is WordPart.Literal l && l.Value.Contains('=')
                || p is WordPart.SingleQuoted sq && sq.Value.Contains('=')
                || p is WordPart.DoubleQuoted d && HasEquals(d.Parts));
            return HasEquals(w.Parts);
        }
        // `declare $y`, `export $y`, `local $y` (y='p=1 q=2'): the run-time eval declares each field. Known gap:
        // `typeset -a "$code"` with code='x=(1 2 3)' makes the scalar "(1 2 3)" (bash parses the array; ps-bash never
        // re-parses a variable's value as code).
        if (TryEmitRuntimeNamedDeclaration(name, cmd, out result)) return true;
        // `readonly 'c=$(echo'`: a quoted operand with no expansion is static text, which EmitReadonly checks as an
        // identifier like the bare word (`readonly '1a=3'` is status 1).
        bool readonlyKw = name == "readonly";
        bool IsRuntimeAssignment(CompoundWord w) => IsDynamicAssignment(w) && !(readonlyKw && TryGetStaticArgValue(w) is not null);
        if (!cmd.Words.Skip(1).Any(IsRuntimeAssignment)) return false;

        // Everything that is not a dynamic assignment keeps its normal path; each dynamic one assigns the scalar
        // named at run time (all scalars live in the environment store).
        bool IsAssignment(CompoundWord w) => IsRuntimeAssignment(w) || TrySplitInitializer(w, out _, out _);
        var plain = cmd.Words.Where((w, i) => i == 0 || !IsAssignment(w)).ToImmutableArray();
        var sbOut = new StringBuilder();
        if (plain.Skip(1).Any(w => !(GetLiteralValue(w) is { Length: > 1 } f && f[0] is '-' or '+')))
            sbOut.Append(EmitSimple(cmd with { Words = plain })).Append("; ");
        foreach (var w in cmd.Words.Skip(1).Where(IsAssignment))
        {
            if (!IsRuntimeAssignment(w) && TrySplitInitializer(w, out var staticName, out var staticValue))
            {
                // A name from word text, not from an AST record: map it here (`export path=x` is not PATH, BashNameCase).
                sbOut.Append("$env:").Append(BashNameCase.ToStore(staticName)).Append(" = ").Append(EmitAssignmentValue(staticValue)).Append("; ");
                if (staticName == "PATH") sbOut.Append(PsBuild.NormalizePathVariable).Append("; ");
                if (staticName == "SECONDS") sbOut.Append(PsBuild.SecondsAssigned).Append("; ");
                continue;
            }
            string expr = "[string](" + EmitWord(w) + ")";
            // `readonly "$n=1"`: the name is known only at run time, so it is marked there.
            string markReadonly = name == "readonly" ? "; [PsBash.Cmdlets.BashShellState]::MarkReadonly($__psbN)" : "";
            if (name == "readonly") _runtimeReadonly = true;
            // `export 'NAME+=VALUE'` (the run-time eval of `export NAME${x}+=v` quotes each field) appends.
            sbOut.Append($"$__psbD = {expr}; $__psbI = $__psbD.IndexOf('='); ")
                 .Append("if ($__psbI -gt 0) { $__psbN = $__psbD.Substring(0, $__psbI); $__psbV = $__psbD.Substring($__psbI + 1); ")
                 .Append("if ($__psbN.EndsWith('+')) { $__psbN = $__psbN.Substring(0, $__psbN.Length - 1); $__psbV = [string][PsBash.Cmdlets.BashVariableStore]::Get($__psbN) + $__psbV }; ")
                 // The bare name, operator stripped, is what maps (`path+` is no reserved spelling): `path` is not PATH (BashNameCase).
                 .Append("$__psbN = [PsBash.Core.BashNameCase]::ToStore($__psbN); ")
                 .Append("Set-Item -LiteralPath ('Env:' + $__psbN) -Value $__psbV" + markReadonly)
                 // `export "$k=$v"`: `declare -p` shows the x attribute, as for a literal `export X=1`.
                 .Append(name == "export" ? "; " + PsBuild.MarkExportedAtRunTime("$__psbN") : "")
                 .Append(" }; ");
        }
        sbOut.Append(PsBuild.SetStatus(0));
        result = sbOut.ToString();
        return true;
    }

    /// <summary>`declare foo/bar=1`, `export 1x=2`, `local a-b`: a literal operand whose NAME is not an identifier is
    /// reported (``NAME=v': not a valid identifier`, status 1) and dropped, instead of emitting `$env:foo/bar` (a PowerShell
    /// parse error that kills the whole script). Valid operands still run.</summary>
    private static bool TryEmitInvalidIdentifiers(ref Command.Simple cmd, out string result)
    {
        result = "";
        var cname = cmd.Words.Length < 2 ? null : GetLiteralValue(cmd.Words[0]);
        if (cname is not ("declare" or "typeset" or "local" or "export" or "readonly")) return false;
        // Function/print forms take names that are not variables.
        foreach (var w in cmd.Words.Skip(1))
            if (GetLiteralValue(w) is { Length: > 1 } f && f[0] == '-' && f.AsSpan(1).IndexOfAny('f', 'F', 'p') >= 0) return false;
        var keep = new List<CompoundWord> { cmd.Words[0] };
        var errs = new StringBuilder();
        foreach (var w in cmd.Words.Skip(1))
        {
            string? text = w.Parts.IsDefaultOrEmpty ? null : w.Parts[0] is WordPart.Literal l0 && w.Parts.All(p => p is WordPart.Literal) ? string.Concat(w.Parts.Select(p => ((WordPart.Literal)p).Value)) : null;
            if (text is null && !w.Parts.IsDefaultOrEmpty && w.Parts[0] is WordPart.Literal first && first.Value.Contains('='))
                text = first.Value;
            if (text is null || text.Length == 0 || text[0] is '-' or '+') { keep.Add(w); continue; }
            int eq = text.IndexOf('=');
            string nm = eq < 0 ? text : text[..eq];
            if (nm.EndsWith('+')) nm = nm[..^1];
            int br = nm.IndexOf('[');
            if (br > 0 && nm.EndsWith(']'))
            {
                // `export a[7]=8` / `readonly a[7]=8`: these take no subscript (`local`/`declare` do).
                if (cname is "export" or "readonly")
                {
                    errs.Append("Write-Error ").Append(PsBuild.SingleQuote(cname + ": `" + nm + "': not a valid identifier")).Append(" -ErrorAction Continue; ");
                    continue;
                }
                nm = nm[..br];
            }
            if (IsValidVarName(nm) || nm.IndexOfAny(['$', '`', '\'', '"']) >= 0) { keep.Add(w); continue; }
            errs.Append("Write-Error ").Append(PsBuild.SingleQuote(cname + ": `" + text + "': not a valid identifier")).Append(" -ErrorAction Continue; ");
        }
        if (errs.Length == 0) return false;
        // The reports are the command's own stderr: `readonly 1a=3 2>/dev/null` is silent.
        var redirects = cmd.Redirects;
        string reported = redirects.IsDefaultOrEmpty
            ? errs.ToString()
            : PsBuild.WithRedirectTail(errs.ToString().TrimEnd(' ', ';'), tail => AppendRedirectTail(tail, redirects)) + "; ";
        if (keep.Count == 1)
        {
            result = reported + PsBuild.SetStatus(1);
            return true;
        }
        var rest = EmitSimple(cmd with { Words = [.. keep] });
        result = reported + rest + "; " + PsBuild.SetStatus(1);
        return true;
    }

    /// <summary>
    /// <c>declare</c>/<c>typeset</c> in eval text (<c>eval "$c"</c>, <c>declare "$2"</c>, <c>builtin declare v=$1</c>, a
    /// sourced file): the text cannot know whether a function runs it, so each scalar it declares becomes the running
    /// function's local at run time (<see cref="PsBuild.LocalWhenInFunction"/>, the frame a run-time <c>local</c> takes),
    /// and the declaration stays global at the top level. <c>-g</c>, the print forms and anything but the attribute
    /// letters a local takes keep it global; arrays and namerefs stay global, as a run-time <c>local</c>'s do.
    /// REGRESSION: <c>f(){ declare "$1"; }; f e=b</c> left e set after f returned (bash: <c>declare: e: not found</c>).
    /// </summary>
    private static string RunTimeDeclareScope(Command.Simple cmd, string declaration)
    {
        if (_context != TranspileContext.Eval || _functionDepth != 0 || _dynLocals is not null) return declaration;
        if (GetLiteralValue(cmd.Words[0]) is not ("declare" or "typeset")) return declaration;
        var scope = new StringBuilder();
        bool assoc = false, indexed = false;
        foreach (var w in cmd.Words.Skip(1))
            if (GetLiteralValue(w) is { Length: > 1 } flag && flag[0] == '-' && flag != "--")
            {
                assoc |= flag.Contains('A');
                indexed |= flag.Contains('a');
            }
        // `declare -A m` / `declare -a e` (no value): while a function runs, its own array (PsBuild.DeclareLocalArray).
        var arrays = new StringBuilder();
        bool bareNames = true;
        string builtin = GetLiteralValue(cmd.Words[0]) ?? "declare";
        foreach (var w in cmd.Words.Skip(1))
        {
            string? lit = GetLiteralValue(w);
            if (lit == "--") continue;
            if (lit is { Length: > 1 } && lit[0] is '-' or '+')
            {
                if (lit.AsSpan(1).IndexOfAnyExcept(RunTimeLocalDeclareFlags) >= 0) return declaration;
                continue;
            }
            string name;
            bool keepsValue;
            if (lit is not null)
            {
                int eq = lit.IndexOf('=');
                name = eq < 0 ? lit : lit[..eq];
                // `declare s+=x`: a new local starts empty, as `local s+=x` does.
                bool append = name.EndsWith('+');
                if (append) name = name[..^1];
                keepsValue = eq > 0 && !append;
                bareNames &= eq < 0;
            }
            else if (TrySplitAppendInitializer(w, out var appendName, out _)) { name = appendName; keepsValue = false; bareNames = false; }
            else if (TrySplitInitializer(w, out var initName, out _)) { name = initName; keepsValue = true; bareNames = false; }
            else return declaration;
            if (!IsValidVarName(name) || !IsDynamicLocalName(name)) continue;
            scope.Append(PsBuild.LocalWhenInFunction(name, keepsValue)).Append("; ");
            if (!PowerShellOwnedVariables.Contains(name))
                arrays.Append(PsBuild.LocalArrays([name])).Append(PsBuild.DeclareLocalArray(builtin, name, assoc)).Append("; ");
        }
        if (assoc || indexed)
            return bareNames && arrays.Length > 0 ? PsBuild.WhenInFunction(arrays.ToString(0, arrays.Length - 2), declaration) : declaration;
        return scope.Length == 0 ? declaration : scope + declaration;
    }

    /// <summary>
    /// The attribute letters a run-time <c>declare</c> may carry and still declare the running function's local (no -g, no
    /// print form). With -a/-A the local is an array (<see cref="PsBuild.DeclareLocalArray"/>); with -n a reference, whose
    /// frame (<see cref="PsBuild.LocalWhenInFunction"/>) puts the caller's attributes and reference back at the return.
    /// </summary>
    private const string RunTimeLocalDeclareFlags = "aAilnrux";

    /// <summary>
    /// Whether <paramref name="root"/> runs declaration text built at run time, whose attributes the emitter cannot see: a
    /// command named at run time (<c>$d x=1</c>), an eval of text known only then (text known now is judged by itself),
    /// <c>source</c> / <c>.</c>, or a declaration builtin with an operand whose name is an expansion (<c>declare "$1"</c>,
    /// <c>local -i "$n"</c>). A command substitution is a subshell: what it declares does not reach this unit.
    /// </summary>
    private static bool RunsRunTimeDeclarations(Command? root)
    {
        bool found = false;
        VisitCommands(root, c =>
        {
            if (found || c is not Command.Simple { Words.Length: > 0 } s) return;
            switch (StaticCommandName(s, out int at))
            {
                case null:
                    found = true;
                    break;
                case "eval":
                    found = StaticEvalText(s, at) is not { } text || ParsedTextMatches(text, RunsRunTimeDeclarations);
                    break;
                case "source" or ".":
                    found = true;
                    break;
                case "declare" or "typeset" or "local":
                    for (int i = at + 1; i < s.Words.Length && !found; i++)
                        found = TryGetStaticArgValue(s.Words[i]) is null
                                && !TrySplitInitializer(s.Words[i], out _, out _) && !TrySplitAppendInitializer(s.Words[i], out _, out _);
                    break;
            }
        });
        return found;
    }

    // declare/typeset -A map -> $map = @{} (associative array / hashtable declaration)
    // declare/typeset -a arr -> $arr = @() (indexed array declaration)
    private static bool TryEmitDeclare(Command.Simple cmd, out string result)
    {
        if (cmd.Redirects.IsEmpty) return TryEmitDeclareUnredirected(cmd, out result);
        // `declare -A q 2>/dev/null`: a declaration can report an error (a refused kind change), which goes to its
        // redirects. The print forms (`declare -p x >f`) attach their own.
        if (!TryEmitDeclareUnredirected(cmd with { Redirects = [] }, out result)) return false;
        if (result.StartsWith("Invoke-BashDeclare", StringComparison.Ordinal)) return TryEmitDeclareUnredirected(cmd, out result);
        result = ApplyCompoundRedirects(result, cmd.Redirects);
        return true;
    }

    private static bool TryEmitDeclareUnredirected(Command.Simple cmd, out string result)
    {
        result = "";
        if (cmd.Words.Length < 2 || GetLiteralValue(cmd.Words[0]) is not ("declare" or "typeset"))
            return TryEmitDeclareCore(cmd, out result);

        // `declare -pr` / `-pa` / `-px`: a print form whose other letters SELECT variables; nothing is declared.
        if (cmd.Words.Skip(1).Any(w => GetLiteralValue(w) is { Length: > 1 } pf && pf[0] == '-' && pf[1] != '-' && pf.Contains('p')))
            return TryEmitDeclareCore(cmd, out result);

        // `declare -r X=1` is `readonly X=1`: emit the declaration without the r attribute, then mark each name.
        bool hasR = false;
        bool plusX = false;
        var attrs = new HashSet<char>();
        var kept = new List<CompoundWord> { cmd.Words[0] };
        var names = new List<string>();
        foreach (var w in cmd.Words.Skip(1))
        {
            var lit = GetLiteralValue(w);
            // `declare +x NAME`: the export attribute is taken away (the variable stays).
            if (lit is { Length: > 1 } && lit[0] == '+' && lit.AsSpan(1).IndexOf('x') >= 0) plusX = true;
            if (lit is { Length: > 1 } && lit[0] == '-' && lit.AsSpan(1).IndexOfAnyExcept("pfF") >= 0)
            {
                if (lit.Contains('x')) attrs.Add('x');
                if (lit.Contains('i') && _declarePrintMode) attrs.Add('i');
                // `declare -l s`: declare -p shows the case letter (none when -l and -u cancel).
                if (_declarePrintMode && DeclareCaseFlag(cmd) is not '\0' and var caseLetter) attrs.Add(caseLetter);
            }
            if (lit is { Length: > 1 } && lit[0] == '-' && lit.AsSpan(1).IndexOfAnyExcept("pfF") >= 0 && lit.Contains('r'))
            {
                hasR = true;
                var rest = lit.Replace("r", "");
                if (rest.Length > 1) kept.Add(new CompoundWord([new WordPart.Literal(rest)]));
                continue;
            }
            kept.Add(w);
            if (lit is null) { if (TrySplitInitializer(w, out var n0, out _)) names.Add(n0); }
            else if (!lit.StartsWith('-') && !lit.StartsWith('+')) names.Add(DeclaredName(lit));
        }
        // bash ignores -r on a nameref (`typeset -n -r ref=x` still lets `ref=v` assign through).
        bool isNameref = cmd.Words.Skip(1).Any(w => GetLiteralValue(w) is { Length: > 1 } f && f[0] == '-' && f.AsSpan(1).IndexOfAnyExcept("pfF") >= 0 && f.Contains('n'));
        if (!(hasR || plusX || attrs.Count > 0) || isNameref || names.Count == 0)
            return TryEmitDeclareCore(cmd, out result);
        if (!TryEmitDeclareCore(cmd with { Words = [.. kept] }, out var core))
            return false;
        var mark = new StringBuilder();
        foreach (var n in names)
        {
            foreach (var a in attrs)
                mark.Append("; [PsBash.Cmdlets.BashShellState]::MarkAttribute(").Append(PsBuild.SingleQuote(n)).Append(", '").Append(a).Append("')");
            if (!hasR) continue;
            mark.Append("; [PsBash.Cmdlets.BashShellState]::MarkReadonly(").Append(PsBuild.SingleQuote(n)).Append(")");
            _readonlyVars?.Add(BashNameCase.ToStore(n));
        }
        if (plusX) mark.Append("; ").Append(PsBuild.MarkUnexported(names.Where(IsValidVarName)));
        result = core + mark;
        return true;
    }

    /// <summary>The name a literal declaration operand declares: <c>s</c> for <c>s</c>, <c>s=1</c> and <c>s+=1</c>.</summary>
    private static string DeclaredName(string operand)
    {
        string name = operand.Split('=')[0];
        return name.EndsWith('+') ? name[..^1] : name;
    }

    /// <summary>
    /// A <c>declare</c> option word sets attribute <paramref name="letter"/>: alone (<c>-i</c>) or combined (<c>-gi</c>,
    /// <c>-ix</c>). REGRESSION: only the bare word counted, so <c>declare -gi n=2+2</c> stored "2+2".
    /// </summary>
    private static bool HasDeclareFlag(Command.Simple cmd, char letter)
    {
        foreach (var w in cmd.Words.Skip(1))
            if (GetLiteralValue(w) is { Length: > 1 } f && f[0] == '-' && f[1] != '-' && f.AsSpan(1).IndexOfAnyExcept("aAfFgilnprtux") < 0 && f.Contains(letter))
                return true;
        return false;
    }

    /// <summary>The case attribute a <c>declare</c> sets: 'l' or 'u', '\0' for none. Both in one declaration cancel (bash: <c>declare -lu v=Mx</c> keeps "Mx").</summary>
    private static char DeclareCaseFlag(Command.Simple cmd)
    {
        bool lower = false, upper = false;
        foreach (var w in cmd.Words.Skip(1))
            if (GetLiteralValue(w) is { Length: > 1 } f && f[0] == '-' && f[1] != '-' && f.AsSpan(1).IndexOfAnyExcept("aAfFgilnprtux") < 0)
            {
                lower |= f.Contains('l');
                upper |= f.Contains('u');
            }
        return lower == upper ? '\0' : lower ? 'l' : 'u';
    }

    /// <summary>
    /// The array a <c>declare -A NAME</c> / <c>declare -a NAME</c> that is no function's local writes: the shell's global, but
    /// through a slot where a subshell may run it, so the subshell's journal takes the array away when it ends.
    /// REGRESSION: <c>( declare -A m ); m=(k v)</c> found the subshell's m and stored the pair k -&gt; v.
    /// </summary>
    private static string DeclareArrayTarget(Command.Simple cmd, string name) =>
        HasDeclareFlag(cmd, 'g') && (_functionDepth > 0 || EvalTextAtTop) ? PsBuild.GlobalArraySlot(name)
        : _subshellDepth > 0 || EvalTextAtTop ? ArrayWriteTarget(name)
        : "$global:" + name;

    private static bool TryEmitDeclareCore(Command.Simple cmd, out string result)
    {
        result = "";
        if (cmd.Words.Length < 2)
            return false;

        var name = GetLiteralValue(cmd.Words[0]);
        if (name is not ("declare" or "typeset"))
            return false;

        // `declare a=1 b=2`: one declaration at a time (the single-name machinery below keeps only the last).
        // Not for the print forms, which take several names in one runtime call.
        {
            var flagWords = new List<CompoundWord>();
            var nameWords = new List<CompoundWord>();
            foreach (var w in cmd.Words.Skip(1))
            {
                var lit = GetLiteralValue(w);
                // `typeset +n ref`: a + word is an attribute flag too (a name merely containing n, `k=1 pwn`, is not).
                (lit is { Length: > 1 } && lit[0] is '-' or '+' ? flagWords : nameWords).Add(w);
            }
            bool printForm = flagWords.Any(w => GetLiteralValue(w) is { } f && f[0] == '-' && f.AsSpan(1).IndexOfAnyExcept("pfF") < 0);
            if (nameWords.Count > 1 && !printForm)
            {
                var parts = new List<string>();
                foreach (var nw in nameWords)
                {
                    var single = cmd with { Words = [cmd.Words[0], .. flagWords, nw] };
                    if (!TryEmitDeclare(single, out var one)) return false;
                    parts.Add(one);
                }
                result = string.Join("; ", parts);
                return true;
            }
        }

        bool isAssoc = false;
        bool isPrint = false;
        bool isNameref = false;
        string? varName = null;
        // `declare x=$(cmd)` / `declare x="$y"`: an initializer with expansions (not one literal).
        string? exprName = null;
        CompoundWord? exprValue = null;
        foreach (var word in cmd.Words.Skip(1))
        {
            var val = GetLiteralValue(word);
            // `declare 'b'` / `declare "-x" b`: quote removal comes first, so a quoted static name or flag is that text (it
            // went to the print cmdlet, which listed `declare -- b=...`; bash prints nothing without -p).
            if (val is null && TryGetStaticArgValue(word) is { Length: > 0 } quotedVal
                && (quotedVal[0] is '-' or '+' ? quotedVal.Length > 1 && quotedVal.AsSpan(1).IndexOfAnyExcept("aAfFgilnprtux") < 0
                    : IsValidVarName(quotedVal.Split('=')[0])))
                val = quotedVal;
            // `declare -gA m` (a function declaring a global associative array): the -g changes nothing here, every array
            // is global. It was a plain `declare m`, so `m[k]=v` wrote an indexed element. Any other attribute letter
            // with A is still associative: `declare -Ai c` (REGRESSION: an indexed array, so `c[$w]+=1` summed into c[0]).
            if (val is { Length: > 1 } && val[0] == '-' && val[1] != '-' && val.Contains('A') && val.AsSpan(1).IndexOfAnyExcept("Agilrtux") < 0) isAssoc = true;
            else if (val == "-n") isNameref = true;
            else if (val == "-i") { /* integer — handled below */ }
            else if (val is { Length: > 1 } && val[0] == '-' && (val.AsSpan(1).IndexOfAnyExcept("pfF") < 0 || (val[1] != '-' && val.Contains('p')))) isPrint = true;
            else if (val is { Length: > 1 } && val[0] == '+' && val.AsSpan(1).IndexOfAnyExcept("aAilnrtux") < 0) { /* `declare +a x`: drops an attribute; nothing to record */ }
            else if (val is not null && !val.StartsWith('-')) varName = val;
            else if (val is null && TrySplitInitializer(word, out var n, out var v)) { exprName = n; exprValue = v; }
        }
        // The names come from word text, not from AST records: the store name the records carry (`declare path=x` is not
        // PATH on Windows; BashNameCase). A message names it by its bash name (PsBuild.ShellDiagnosticLine).
        if (varName is not null) varName = StoreNameWord(varName);
        if (exprName is not null) exprName = BashNameCase.ToStore(exprName);
        // `readonly r=1; typeset +r r=2` / `declare r=2`: assigning a read-only name is refused, the value kept (the direct
        // `$env:r = ...` below overwrote it). Same report as a plain `r=2` (EmitAssignment), with the builtin's name.
        if (!isPrint && _readonlyVars is not null && (exprName ?? (varName is { } rv && rv.IndexOf('=') > 0 ? DeclaredName(rv) : null)) is { } assigned
            && _readonlyVars.Contains(assigned))
        {
            // A builtin's failure: unlike `r=2`, the rest of the line still runs (no _readonlyViolation).
            result = PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"{name}: {assigned}: readonly variable")) + "; " + PsBuild.SetStatus(1);
            return true;
        }
        // `declare -n r=r`: a nameref to itself; bash refuses it (status 1) and declares nothing. REGRESSION: it was declared
        // silently, status 0.
        if (isNameref && !isPrint
            && (exprName is not null && exprValue is not null ? (exprName, ExtractSingleQuotedOrLiteralValue(exprValue))
                : varName is not null && varName.IndexOf('=') is var selfEq and > 0 ? (varName[..selfEq], varName[(selfEq + 1)..]) : (null, null))
               is (string selfName, string selfTarget)
            && VarNameKeys.Equals(selfName, selfTarget) && IsValidVarName(selfName))
        {
            result = PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"{name}: {selfName}: nameref variable self references not allowed")) + "; " + PsBuild.SetStatus(1);
            return true;
        }
        // `typeset -n ref='@'` / `declare -n r=1`: the target is no variable name; bash refuses it (status 1) and declares nothing.
        if (isNameref && !isPrint
            && (exprName is not null && exprValue is not null ? (IsValidVarName(exprName) ? ExtractSingleQuotedOrLiteralValue(exprValue) : null)
                : varName is not null && varName.IndexOf('=') is var nrEq and > 0 && IsValidVarName(varName[..nrEq]) ? varName[(nrEq + 1)..] : null) is { } nrTarget
            && !IsValidVarName(nrTarget) && !IsNamerefElementTarget(nrTarget))
        {
            result = PsBuild.ShellDiagnosticLine(PsBuild.SingleQuote($"{name}: `{nrTarget}': invalid variable name for name reference")) + "; " + PsBuild.SetStatus(1);
            return true;
        }
        // `declare -p ref` for a nameref prints the attribute line; the reference itself is resolved at transpile time, so the
        // runtime has no variable to show.
        if (isPrint && varName is not null && IsValidVarName(varName) && _namerefs is not null && _namerefs.TryGetValue(varName, out var refTargetName)
            && cmd.Words.Skip(1).Count(w => GetLiteralValue(w) is { } x && !x.StartsWith('-')) == 1)
        {
            result = "Invoke-BashEcho " + PsBuild.SingleQuote("declare -n " + BashNameCase.ToBash(varName) + "=\"" + refTargetName + "\"") + "; " + PsBuild.SetStatus(0);
            return true;
        }
        if (isAssoc && !isPrint && _assocVars is not null)
        {
            string? assocName = exprName ?? (varName is null ? null : DeclaredName(varName));
            // `declare -A m; m[0]=x; echo $m`: a bare `$m` reads the element keyed 0.
            if (assocName is not null && IsValidVarName(assocName)) { _assocVars.Add(assocName); _assocVars.Add(ResolveNameref(assocName)); _arrayVars?.Add(assocName); NoteGlobalAttr(assocName, 'A'); NoteGlobalAttr(ResolveNameref(assocName), 'A'); }
        }
        if (!isPrint && _intVars is not null && HasDeclareFlag(cmd, 'i'))
        {
            string? intName = exprName ?? (varName is null ? null : DeclaredName(varName));
            if (intName is not null && IsValidVarName(intName)) { _intVars.Add(intName); NoteGlobalAttr(intName, 'i'); }
        }
        if (!isPrint && !isAssoc && _caseVars is not null
            && DeclareCaseFlag(cmd) != '\0')
        {
            string? caseName = exprName ?? (varName is null ? null : DeclaredName(varName));
            if (caseName is not null && IsValidVarName(caseName))
            {
                _caseVars[caseName] = DeclareCaseFlag(cmd) == 'u';
                NoteGlobalAttr(caseName, _caseVars[caseName] ? 'u' : 'l');
            }
        }
        // `typeset +n ref` drops the nameref attribute: `ref` is a plain variable again, holding the target name.
        if (!isPrint && varName is not null && IsValidVarName(varName) && _namerefs is not null
            && cmd.Words.Skip(1).Any(w => GetLiteralValue(w) is { Length: > 1 } f && f[0] == '+' && f.Contains('n')))
        {
            _namerefs.Remove(varName); _pendingNamerefs?.Remove(varName); _runtimeNamerefs?.Remove(varName);
            result = PsBuild.ClearNameref(varName) + "; " + PsBuild.SetStatus(0);
            return true;
        }
        // `typeset -n ref` with no target: a string assigned earlier (`ref=x`) becomes the target; otherwise the next literal
        // assignment names it, and until then the run-time table holds it with no target (`declare -p ref` prints
        // `declare -n ref`, as bash does; REGRESSION: it was "not found").
        if (isNameref && !isPrint && varName is not null && IsValidVarName(varName) && _namerefs is not null && !_namerefs.ContainsKey(varName)
            && _runtimeNamerefs?.Contains(varName) != true)   // `declare -n r` again keeps the target r has (bash)
        {
            string nrMark = "";
            if (_litAssigned is not null && _litAssigned.TryGetValue(varName, out var known) && IsValidVarName(known) && !VarNameKeys.Equals(known, varName))
            { _namerefs[varName] = known; nrMark = NamerefMark(varName, known) + "; "; }
            else if (_litAssigned is null || !_litAssigned.ContainsKey(varName))
            { _pendingNamerefs?.Add(varName); nrMark = NamerefMark(varName, "") + "; "; }
            result = nrMark + PsBuild.SetStatus(0);
            return true;
        }
        // `declare -n ref='a[2]'` (a quoted element target makes the word non-literal, so it arrives as name + value).
        if (isNameref && !isPrint && exprName is not null && IsValidVarName(exprName) && exprValue is not null && _namerefs is not null
            && ExtractSingleQuotedOrLiteralValue(exprValue) is { } elemRefTarget && IsNamerefElementTarget(elemRefTarget))
        {
            _namerefs[exprName] = elemRefTarget; _runtimeNamerefs?.Remove(exprName); _pendingNamerefs?.Remove(exprName);
            result = NamerefMark(exprName, elemRefTarget) + "; " + PsBuild.SetStatus(0);
            return true;
        }
        if (isNameref && varName is not null && varName.IndexOf('=') is var neq and > 0
            && IsValidVarName(varName[..neq]) && (IsValidVarName(varName[(neq + 1)..]) || IsNamerefElementTarget(varName[(neq + 1)..])) && _namerefs is not null)
        {
            _namerefs[varName[..neq]] = varName[(neq + 1)..]; _runtimeNamerefs?.Remove(varName[..neq]); _pendingNamerefs?.Remove(varName[..neq]);
            result = NamerefMark(varName[..neq], varName[(neq + 1)..]) + "; " + PsBuild.SetStatus(0);
            return true;
        }
        // `declare -n r=$v`: a target known only at run time (PsBuild.DeclareNameref); every expansion and write of r then
        // goes through the run time. REGRESSION: the attribute was dropped, so r held v's value.
        if (isNameref && !isPrint && exprName is not null && IsValidVarName(exprName) && exprValue is not null && _namerefs is not null
            && ExtractSingleQuotedOrLiteralValue(exprValue) is null)
        {
            _namerefs.Remove(exprName); _pendingNamerefs?.Remove(exprName); _litAssigned?.Remove(exprName);
            (_runtimeNamerefs ??= new HashSet<string>(VarNameKeys)).Add(exprName);
            result = PsBuild.DeclareNameref(name, exprName, EmitAssignmentValue(exprValue), inFunction: _functionDepth > 0);
            return true;
        }
        if (!isPrint && exprName is not null && !isAssoc)
        {
            // Value through the assignment machinery (TryEmitJoinedValue for a $( )); the status
            // is declare's own (0), not the substitution's.
            string value = EmitAssignmentValue(exprValue);
            bool intAttr = HasDeclareFlag(cmd, 'i');
            result = "$env:" + exprName + " = "
                + (intAttr ? PsBuild.IntegerScalar("([string](" + value + "))", _nounsetMode) : CaseAttr(exprName, value))
                + (exprName == "PATH" ? "; " + PsBuild.NormalizePathVariable : "")
                + (exprName == "SECONDS" ? "; " + PsBuild.SecondsAssigned : "")
                + "; " + PsBuild.SetStatus(0);
            return true;
        }
        if (isPrint)
        {
            // The print forms (`declare -f fn`, `-F`, `-p var`) are a runtime lookup. Through the mapped
            // path so the redirects stay attached — `declare -f fn >/dev/null 2>&1` is the stock
            // "is fn defined?" probe, and routing it to `type` both dropped them and rejected `-f`.
            result = EmitMappedStandalone(cmd, EmitPassthrough("Invoke-BashDeclare", cmd.Words.Skip(1).ToImmutableArray()));
            return true;
        }
        if (varName is null)
            return false;

        // An initializer (`declare -i n=5`, `declare x=hello`) arrives as a
        // single literal `name=value`; split it so we never emit the broken
        // `[int]$global:n=5 = 0`. No `=` → the bare-declaration defaults below.
        int eq = varName.IndexOf('=');
        bool isInt = HasDeclareFlag(cmd, 'i');
        // A scalar lives where every bash variable read looks: `$env:NAME` (`$x`, `[int]$env:x` in
        // arithmetic). `$global:NAME` was never read back — `declare x=hello; echo $x` printed "".
        if (eq >= 0)
        {
            string declName = varName[..eq];
            string rawVal = varName[(eq + 1)..];
            // `declare s+=x` / `declare -i n+=2` appends to (adds to) the current value, as `s+=x` does. REGRESSION: it
            // emitted `$env:s+ = 'x'`, which failed the parse of the whole script.
            bool appends = declName.EndsWith('+') && IsValidVarName(declName[..^1]);
            if (appends) declName = declName[..^1];
            // The integer attribute is the VARIABLE's: `declare -i n=5; declare n+=010` adds (13) and `declare n=010` is 8,
            // as `n+=010` is. REGRESSION: without -i on this declare, the value was appended as text (5010).
            if (!isInt && _intVars?.Contains(ResolveNameref(declName)) == true
                && !cmd.Words.Skip(1).Any(w => GetLiteralValue(w) is { Length: > 1 } f && f[0] == '+' && f.Contains('i')))
                isInt = true;
            if (isAssoc)
            {
                result = DeclareArrayTarget(cmd, declName) + " = [PsBash.Cmdlets.BashAssoc]::new()";
                return true;
            }
            if (isInt)
            {
                // Integer attribute: bash evaluates the RHS arithmetically
                // (`declare -i n=2+3` -> 5, `declare -i n=x*2` reads $x). A plain
                // integer literal is emitted directly; any expression routes through
                // the shared arithmetic evaluator instead of silently collapsing to 0.
                string intVal = appends ? PsBuild.IntegerScalar(PsBuild.SingleQuote(declName + "+(" + rawVal + ")"), _nounsetMode)
                    : BashArithmeticParser.TryPlainDecimal(rawVal, out _)
                    ? PsBuild.SingleQuote(rawVal)
                    : PsBuild.IntegerScalar(PsBuild.SingleQuote(rawVal), _nounsetMode);
                result = "$env:" + declName + " = " + intVal;
                return true;
            }
            result = "$env:" + declName + " = " + CaseAttr(declName, (appends ? "$env:" + declName + " + " : "") + PsBuild.SingleQuote(rawVal));
            return true;
        }
        bool indexedFlag = cmd.Words.Skip(1).Any(w => GetLiteralValue(w) is { Length: > 1 } fl && fl[0] == '-' && fl.Contains('a'));
        if (isAssoc)
        {
            // Through a nameref the array is the target's. REGRESSION: `declare -n r=m; declare -A r` made an array r, and a
            // later `r=(k v)` stored a plain list in m.
            if (ResolveNameref(varName) is var assocTarget && IsValidVarName(assocTarget)) varName = assocTarget;
            // Re-declaring an existing associative array keeps its entries (bash: `declare -A d` twice).
            // `x=1; declare -A x`: the scalar becomes the element keyed 0.
            string target = DeclareArrayTarget(cmd, varName);
            string bind = PsBuild.IsArraySlot(target) ? PsBuild.BindArraySlot(target) + "; " : "";
            if (bind.Length > 0) target = PsBuild.BoundArraySlot;
            result = bind + "if (" + target + " -isnot [System.Collections.IDictionary]) { " + target + " = [PsBash.Cmdlets.BashAssoc]::Unset()"
                + "; if ($null -ne $env:" + varName + ") { " + target + "['0'] = $env:" + varName + " } }";
            if (_functionDepth == 0) result = PsBuild.ArrayKindGuard(GetLiteralValue(cmd.Words[0]) ?? "declare", varName, toAssoc: true, result + "; " + PsBuild.SetStatus(0));
            return true;
        }
        // `declare -i x`: the attribute only (recorded above); x stays unset (it was set to 0) or keeps its value. An empty
        // array would shadow the scalar a later `x=3+4` writes (`${x[@]}`, `declare -p x`).
        // `declare -a e`: e is an array from here on, so `e=y` writes element 0.
        // `declare -ai b`: an integer ARRAY, declared as any array is (its writes evaluate: ElementValues).
        bool intScalar = isInt && !indexedFlag;
        if (indexedFlag && IsValidVarName(varName)) _arrayVars?.Add(varName);
        result = intScalar ? PsBuild.SetStatus(0)
            // `declare x` on an existing variable leaves it alone. A name with nothing yet is declared but unset: `declare -a e`
            // makes the empty array; a plain `declare x` only records the mark (declare -p: `declare -- x`). REGRESSION: it
            // made an empty array too, which then hid the scalar a later `x=v` wrote (`declare -p x` lost the value).
            : "if ($null -eq $env:" + varName + " -and $null -eq (Get-Variable -Name " + PsBuild.SingleQuote(varName) + " -Scope Global -ValueOnly -ErrorAction Ignore)) { "
              + (indexedFlag ? DeclareArrayTarget(cmd, varName) + " = @(); " : "")
              + "[PsBash.Cmdlets.BashShellState]::MarkAttribute(" + PsBuild.SingleQuote(varName) + ", '" + (indexedFlag ? "~" : "-") + "')" + " }";
        // `declare -a m` on an associative m is refused.
        if (indexedFlag && _functionDepth == 0) result = PsBuild.ArrayKindGuard(GetLiteralValue(cmd.Words[0]) ?? "declare", varName, toAssoc: false, result + "; " + PsBuild.SetStatus(0));
        return true;
    }

    /// <summary>
    /// Split a <c>NAME=value</c> word whose value has expansions (<c>x=$(cmd)</c>, <c>x="$y"</c>):
    /// its first part is a literal starting with a valid name and <c>=</c>. False otherwise.
    /// </summary>
    /// <summary>
    /// A builtin's literal operand (<c>path</c>, <c>path=v</c>, <c>path+=v</c>, <c>path[1]=v</c>) with its NAME part as the
    /// store name (<see cref="BashNameCase.ToStore(string)"/>): what the AST records give a name parsed as an assignment.
    /// </summary>
    private static string StoreNameWord(string word)
    {
        int eq = word.IndexOf('=');
        int end = eq < 0 ? word.Length : eq > 0 && word[eq - 1] == '+' ? eq - 1 : eq;
        string mapped = BashNameCase.ToStore(word[..end]);
        return ReferenceEquals(mapped, word) || mapped == word[..end] ? word : mapped + word[end..];
    }

    private static bool TrySplitInitializer(CompoundWord word, out string name, out CompoundWord value)
    {
        name = "";
        value = word;
        if (word.Parts.IsDefaultOrEmpty || word.Parts[0] is not WordPart.Literal first) return false;
        int eq = first.Value.IndexOf('=');
        if (eq <= 0 || !IsValidVarName(first.Value[..eq])) return false;
        name = first.Value[..eq];
        var rest = first.Value[(eq + 1)..];
        var parts = word.Parts.RemoveAt(0);
        if (rest.Length > 0) parts = parts.Insert(0, new WordPart.Literal(rest));
        value = new CompoundWord(parts);
        return true;
    }

    /// <summary><c>NAME+=value</c> as one word whose first part carries the name: splits off the name and the value.</summary>
    private static bool TrySplitAppendInitializer(CompoundWord word, out string name, out CompoundWord value)
    {
        name = "";
        value = word;
        if (word.Parts.IsDefaultOrEmpty || word.Parts[0] is not WordPart.Literal first) return false;
        int eq = first.Value.IndexOf("+=", StringComparison.Ordinal);
        if (eq <= 0 || !IsValidVarName(first.Value[..eq])) return false;
        name = first.Value[..eq];
        var rest = first.Value[(eq + 2)..];
        var parts = word.Parts.RemoveAt(0);
        if (rest.Length > 0) parts = parts.Insert(0, new WordPart.Literal(rest));
        value = new CompoundWord(parts);
        return true;
    }

    // readonly VAR=val -> Set-Variable -Name VAR -Value val -Option Constant
    /// <summary>
    /// <c>readonly NAME=value …</c>: assigns like any scalar (<c>$env:NAME</c>, where every read looks),
    /// then sets readonly's own status 0. It used to create a CONSTANT PowerShell global that no read
    /// ever reached (<c>readonly r=5; echo $r</c> printed "") and skipped any value with an expansion.
    /// Read-only-ness itself is not enforced (an env var cannot be a constant) — see
    /// intentional-differences.md.
    /// </summary>
    private static string EmitReadonly(Command.Simple cmd)
    {
        if (_functionDepth > 0) _runtimeReadonly = true; // the function's static readonly set ends with it
        var roSb = new StringBuilder();
        bool roBad = false, roGuarded = false;
        for (int i = 1; i < cmd.Words.Length; i++)
        {
            var word = cmd.Words[i];
            // `readonly 'q'` / `readonly "q=1"`: quote removal comes first (the run-time eval of `readonly $names` hands
            // every field over single-quoted).
            var val = GetLiteralValue(word) ?? TryGetStaticArgValue(word);
            if (val is not null && val.StartsWith('-')) continue; // flags like -p, -r
            // `readonly b[7]=8`: readonly takes no subscript. (`[7]` lexes as a glob part.)
            string? roRaw = val ?? TryGetVarOperandName(word); // static text, quotes and escapes removed (`"a b"`, `a\;b`)
            if (roRaw is not null && (roRaw.IndexOf('=') is var eqAt && eqAt < 0 ? roRaw : roRaw[..eqAt]) is var roNm
                && (roNm.Contains('[') || !IsValidVarName(eqAt >= 0 && roNm.EndsWith('+') ? roNm[..^1] : roNm)))
            {
                // bash names the subscripted NAME (`b[7]`), and otherwise the whole word (`1a=3`, `a;echo`, `=x`).
                string shown = roNm.Contains('[') ? roNm.TrimEnd('+') : roRaw;
                roSb.Append("Write-Error ").Append(PsBuild.SingleQuote("readonly: `" + shown + "': not a valid identifier")).Append(" -ErrorAction Continue; ");
                roBad = true;
                continue;
            }
            if (val is not null)
            {
                int eq = val.IndexOf('=');
                if (eq <= 0)
                {
                    roSb.Append("[PsBash.Cmdlets.BashShellState]::MarkReadonly(").Append(PsBuild.SingleQuote(val)).Append("); ");
                    _readonlyVars?.Add(BashNameCase.ToStore(val));
                    continue;
                }
                // `readonly NAME+=text` appends to the current value.
                bool append = val[eq - 1] == '+';
                string roName = BashNameCase.ToStore(append ? val[..(eq - 1)] : val[..eq]); // word text: the store name (BashNameCase)
                _readonlyVars?.Add(roName);
                // `readonly r=1; readonly r=2`: a value for a name already read-only is refused (status 1), decided at run
                // time (the name may have become read-only on one branch only).
                roSb.Append(PsBuild.ReadonlyValueGuard(roName, "[PsBash.Cmdlets.BashShellState]::MarkReadonly(" + PsBuild.SingleQuote(roName) + "); $env:"
                    + roName + " = " + (append ? "$env:" + roName + " + " : "") + PsBuild.SingleQuote(val[(eq + 1)..]))).Append("; ");
                roGuarded = true;
            }
            else if (TrySplitAppendInitializer(word, out var appName, out var appValue))
            {
                appName = BashNameCase.ToStore(appName);
                roSb.Append("$env:").Append(appName).Append(" = $env:").Append(appName).Append(" + ")
                    .Append(EmitAssignmentValue(appValue)).Append("; ");
                roSb.Append("[PsBash.Cmdlets.BashShellState]::MarkReadonly(").Append(PsBuild.SingleQuote(appName)).Append("); ");
            }
            else if (TrySplitInitializer(word, out var name, out var value))
            {
                name = BashNameCase.ToStore(name);
                roSb.Append(PsBuild.ReadonlyValueGuard(name, "$env:" + name + " = " + EmitAssignmentValue(value)
                    + "; [PsBash.Cmdlets.BashShellState]::MarkReadonly(" + PsBuild.SingleQuote(name) + ")")).Append("; ");
                roGuarded = true;
            }
        }
        if (roGuarded) return PsBuild.ReadonlyGuardStart + roSb.Append(PsBuild.ReadonlyGuardStatus(roBad)).ToString();
        return roSb.Append(PsBuild.SetStatus(roBad ? 1 : 0)).ToString();
    }

    /// <summary>A brace expansion (<c>{1..5}</c>, <c>x{a,b}</c>) with no glob part: an array of words at run time.</summary>
    /// <summary>
    /// <c>export -p test_var{0..5}</c>, <c>readonly -p</c>, <c>local -p</c>, <c>declare</c>: a brace word of plain
    /// text is expanded here, one operand per item, so the declaration paths see names. Left as a brace word,
    /// <c>export</c>/<c>local</c> fell to the general command path ("export: command not found") and <c>readonly</c>
    /// dropped it. A word with an <c>=</c>, an expansion, a quote or a glob character keeps its old form.
    /// </summary>
    private static Command.Simple ExpandDeclarationBraceWords(Command.Simple cmd)
    {
        if (cmd.Words.Length < 2 || GetLiteralValue(cmd.Words[0]) is not ("export" or "readonly" or "local" or "declare" or "typeset"))
            return cmd;
        ImmutableArray<CompoundWord>.Builder? expanded = null;
        for (int i = 1; i < cmd.Words.Length; i++)
        {
            var items = StaticBraceItems(cmd.Words[i]);
            if (items is null) { expanded?.Add(cmd.Words[i]); continue; }
            if (expanded is null)
            {
                expanded = ImmutableArray.CreateBuilder<CompoundWord>();
                for (int k = 0; k < i; k++) expanded.Add(cmd.Words[k]);
            }
            foreach (var item in items)
                expanded.Add(new CompoundWord(ImmutableArray.Create<WordPart>(new WordPart.Literal(item))));
        }
        return expanded is null ? cmd : cmd with { Words = expanded.ToImmutable() };
    }

    /// <summary>
    /// <c>readonly 'b' 'c'</c>, <c>export 'NAME'</c>: a quoted operand that is a plain name (or a flag) is that word
    /// unquoted. The run-time eval of <c>readonly $names</c> / <c>export "$v"</c> quotes each field (<c>${w@Q}</c>), so
    /// its text always has this shape; it ran nothing (readonly) or was "export: command not found".
    /// </summary>
    private static Command.Simple UnquotePlainDeclarationOperands(Command.Simple cmd)
    {
        if (cmd.Words.Length < 2 || GetLiteralValue(cmd.Words[0]) is not ("export" or "readonly" or "local" or "declare" or "typeset"))
            return cmd;
        ImmutableArray<CompoundWord>.Builder? words = null;
        for (int i = 1; i < cmd.Words.Length; i++)
        {
            var w = cmd.Words[i];
            if (GetLiteralValue(w) is null && TryGetStaticArgValue(w) is { } s
                && System.Text.RegularExpressions.Regex.IsMatch(s, "^(?:[A-Za-z_][A-Za-z0-9_]*|[-+][A-Za-z]+)$"))
            {
                if (words is null) { words = ImmutableArray.CreateBuilder<CompoundWord>(); words.AddRange(cmd.Words.Take(i)); }
                words.Add(new CompoundWord(ImmutableArray.Create<WordPart>(new WordPart.Literal(s))));
            }
            else words?.Add(w);
        }
        return words is null ? cmd : cmd with { Words = words.ToImmutable() };
    }

    /// <summary><c>export [-p] NAME...</c> with plain names and nothing else, as the parser's declaration node.</summary>
    private static Command.ShAssignment? AsPlainExport(Command.Simple cmd)
    {
        if (GetLiteralValue(cmd.Words[0]) != "export" || !cmd.EnvPairs.IsEmpty || !cmd.Redirects.IsDefaultOrEmpty
            || !cmd.HereDocs.IsDefaultOrEmpty)
            return null;
        var pairs = ImmutableArray.CreateBuilder<Assignment>();
        foreach (var w in cmd.Words.Skip(1))
        {
            if (GetLiteralValue(w) is not { } s) return null;
            if (s == "-p") continue;
            if (!System.Text.RegularExpressions.Regex.IsMatch(s, "^[A-Za-z_][A-Za-z0-9_]*$")) return null;
            pairs.Add(new Assignment(s, AssignOp.Equal, null));
        }
        return pairs.Count == 0 ? null : new Command.ShAssignment(pairs.ToImmutable(), IsExport: true);
    }

    /// <summary>The words a brace word of plain text expands to (cross-multiplied), or null when it is not one.</summary>
    private static List<string>? StaticBraceItems(CompoundWord word)
    {
        if (!HasBraceExpansion(word.Parts)) return null;
        var combos = new List<string> { "" };
        foreach (var part in word.Parts)
        {
            List<string> alts;
            switch (part)
            {
                case WordPart.Literal { Value: var v } when IsPlainNameText(v):
                    alts = [v]; break;
                case WordPart.BracedTuple t when t.Items.All(IsPlainNameText):
                case WordPart.BracedRange:
                    alts = ExpandBrace(part); break;
                default:
                    return null;
            }
            CheckBraceWords((long)combos.Count * alts.Count);
            var next = new List<string>(combos.Count * alts.Count);
            foreach (var c in combos) foreach (var a in alts) next.Add(c + a);
            combos = next;
        }
        return combos;
    }

    /// <summary>Letters, digits, <c>_</c> and <c>-</c>: text that means the same as a literal word anywhere.</summary>
    private static bool IsPlainNameText(string s)
    {
        foreach (char c in s)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-')) return false;
        return true;
    }

    private static bool IsPlainBraceWord(CompoundWord word)
    {
        foreach (var part in word.Parts)
            if (part is WordPart.BracedTuple or WordPart.BracedRange)
                return !IsBraceGlobWord(word);
        return false;
    }
}
