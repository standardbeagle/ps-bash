using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// A word of several parts as ONE PowerShell string: when its parts must be joined, and how. A word that may become several
// fields: PsEmitter.Fields.cs.
public static partial class PsEmitter
{
    /// <summary>True for a word holding an expandable tilde (~, ~+, ~-) that can render as one string: no glob, brace or process-substitution part (those keep their dedicated emitters).</summary>
    private static bool NeedsTildeFlatten(ImmutableArray<WordPart> parts)
    {
        bool tilde = false;
        foreach (var p in parts)
        {
            if (p is WordPart.GlobPart or WordPart.ProcessSub or WordPart.BracedTuple or WordPart.BracedRange) return false;
            if (p is WordPart.TildeSub { User: null or "+" or "-" }) tilde = true;
        }
        return tilde;
    }

    /// <summary>
    /// True when naive part concatenation of a multi-part word would split it into
    /// multiple arguments or corrupt content: the leading part is a self-delimiting
    /// PowerShell token ('...', "...", or $(...)), or an expansion is followed by
    /// more text (member access / indexing — see below). Words containing glob,
    /// process-substitution, tilde, or brace parts are excluded — they require
    /// their own emission and do not lead with a self-delimiting quote in
    /// practice.
    /// </summary>
    private static bool NeedsAdjacencyFlatten(ImmutableArray<WordPart> parts)
    {
        if (parts.Length < 2)
            return false;
        foreach (var p in parts)
        {
            if (p is WordPart.GlobPart or WordPart.ProcessSub or WordPart.TildeSub
                  or WordPart.BracedTuple or WordPart.BracedRange)
                return false;
        }
        if (parts[0] is WordPart.SingleQuoted or WordPart.DoubleQuoted
                     or WordPart.AnsiCQuoted or WordPart.CommandSub)
            return true;
        // `-j$((n+1))`, `-x${a[0]}`: PowerShell reads `-j` as a parameter name, which ends at the first `(`, `.` or `[`.
        if (parts[0] is WordPart.Literal { Value: ['-', var letter, ..] } && char.IsLetter(letter))
            return true;
        // Two quoted parts in a row: `a"$x""$y"` holds a doubled quote, which is ONE quote mark inside a PowerShell string.
        for (int i = 0; i + 1 < parts.Length; i++)
            if (parts[i] is WordPart.SingleQuoted or WordPart.DoubleQuoted or WordPart.AnsiCQuoted
                && parts[i + 1] is WordPart.SingleQuoted or WordPart.DoubleQuoted or WordPart.AnsiCQuoted)
                return true;
        // An expansion followed by more text (`$f.txt`, `$f[0]`, `${f}:x`, `$f,x`, `$((n)).x`).
        // Glued in a PowerShell argument-mode bareword, the text folds into the variable token:
        // `.txt` is MEMBER ACCESS (even on `${env:f}`), `[0]` indexing, `,` an array — so
        // `echo $f.txt` printed "" and `touch $f.bak` got an empty operand. Inside one "…"
        // string none of these apply (FlattenPartsToDoubleQuotedString braces `${…}` itself).
        for (int i = 0; i < parts.Length - 1; i++)
        {
            // `$@x` / `${a[@]}x` expand to several words: not a single-string word.
            if (parts[i] is WordPart.SimpleVarSub { Name: not ("@" or "*") }
                or WordPart.BracedVarSub { Name: not ("@" or "*"), Suffix: not ("[@]" or "[*]") }
                or WordPart.ArithSub)
                return true;
        }
        // A trailing `${v:-x}` / `${v:+x}` (…) emits as a parenthesised expression, which PowerShell reads as a
        // SEPARATE argument after a bareword (`echo a${v:+foo}` printed "a foo").
        if (parts[^1] is WordPart.BracedVarSub { Name: not ("@" or "*"), Suffix: { Length: > 0 } sfx }
            && sfx[0] is ':' or '-' or '+' or '=' or '?' or '^' or ',' or '#' or '%' or '/' or '@')
            return true;
        return false;
    }

    /// <summary>
    /// Flatten a word's parts into one PowerShell double-quoted string. Mirrors
    /// the multi-part branch of <see cref="EmitAssignmentValue"/>: single-quoted
    /// and literal content is escaped so `$` / backtick / `"` stay literal, while
    /// double-quoted parts and command substitutions keep their expansion.
    /// </summary>
    private static string FlattenPartsToDoubleQuotedString(ImmutableArray<WordPart> parts)
    {
        if (TryEmitJoinedWord(parts, out var joined))
            return joined;

        // Same rule as EmitDoubleQuoted: a word whose value is fully known at
        // transpile time emits as a SINGLE-quoted PowerShell string when the
        // double-quoted form would need a backtick escape. The escape does not
        // survive nesting inside another double-quoted string — this is the path the
        // `'"'"'` single-quote idiom takes (`grep 'a'"'"'b'`), and it is what left
        // resolve-port.sh / backup.sh / stop-hook.sh unparseable.
        if (TryGetPureLiteralText(parts, out var literal)
            && NeedsSingleQuotedLiteral(literal))
        {
            return PsBuild.SingleQuote(literal);
        }

        var sb = new StringBuilder();
        sb.Append('"');
        AppendFlattenedParts(sb, parts);
        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// A word whose emitted PowerShell would put a command substitution INSIDE a double-quoted
    /// string (<c>"$(cmd)"</c>, <c>"a$(cmd)b"</c>, <c>"${x:+$(cmd)}"</c>) is emitted instead as one
    /// expression, <c>(-join @(seg, seg, …))</c>, so no command text ever sits in a PS string.
    /// <para>
    /// Why: PowerShell finds the end of a <c>$( … )</c> inside an expandable string by counting
    /// parens WITHOUT honouring the quotes or here-strings within it. <c>"$('a ) b')"</c> and
    /// <c>"$('a ( b')"</c> are parse errors, so bash's <c>echo "$(echo ')')"</c>, a <c>:)</c> in a
    /// <c>"$(cat &lt;&lt;'EOF' … EOF)"</c> commit message, or any odd paren in quoted command text
    /// made the WHOLE script fail to parse. Earlier fixes (<see cref="_dqNestDepth"/>, the
    /// <c>[char]10</c> join, single-quoting nested literals) each dodged one shape of this
    /// in-string scan; leaving the string removes the class. Segments: quoted/literal text →
    /// single-quoted; a nested run without command text → its ordinary <c>"…"</c> (variables
    /// are safe in a string); each command substitution → <see cref="EmitCommandSubString"/>
    /// as a bare value (<c>nested: false</c> — it is no longer inside a string).
    /// </para>
    /// Returns false (caller keeps the string form) when no command text would be embedded, or
    /// the word has a part with its own emission (glob, tilde, brace, process substitution).
    /// </summary>
    private static bool TryEmitJoinedWord(ImmutableArray<WordPart> parts, out string expr)
    {
        expr = "";
        return EmbedsCommandSubInString(parts, inDq: false) && TryJoin(parts, inDq: false, out expr);
    }

    /// <summary>
    /// <see cref="TryEmitJoinedWord"/> for a word that is string context as a whole even when
    /// unquoted: an assignment value (<c>y=$(cmd)</c> — no word splitting) or a
    /// <c>${x:-W}</c> argument W. Any command substitution in it would otherwise be flattened
    /// into the value's <c>"…"</c>.
    /// </summary>
    private static bool TryEmitJoinedValue(ImmutableArray<WordPart> parts, out string expr)
    {
        expr = "";
        return (ContainsCommandSub(parts) || HasStringHostileVar(parts)) && TryJoin(parts, inDq: true, out expr);
    }

    private static bool TryJoin(ImmutableArray<WordPart> parts, bool inDq, out string expr)
    {
        expr = "";
        var segs = new List<string>();
        if (!AppendJoinSegments(segs, parts, inDq)) return false;
        // A lone quoted $( ) is already a string-valued expression (`x="$(cmd)"`, `y=$(cmd)`):
        // emit it bare. Any other lone segment keeps the join, which also turns a $null
        // (`${x:+…}` unset) into "" rather than unsetting an assigned variable.
        expr = segs.Count == 1 && segs[0].StartsWith(CommandSubStringPrefix, StringComparison.Ordinal)
            ? segs[0]
            : "(-join @(" + string.Join(", ", segs) + "))";
        return true;
    }

    /// <summary>How every <see cref="EmitCommandSubString"/> value starts.</summary>
    private const string CommandSubStringPrefix = "$((@(";

    /// <summary>True when emitting <paramref name="parts"/> as a PS string would embed a command
    /// substitution's text in it: a <c>$( )</c> inside double quotes, or a <c>${x:-W}</c> in
    /// double quotes whose argument word holds one.</summary>
    private static bool EmbedsCommandSubInString(ImmutableArray<WordPart> parts, bool inDq)
    {
        foreach (var p in parts)
        {
            switch (p)
            {
                case WordPart.CommandSub when inDq: return true;
                // Glued to other text (`[$(cmd)]`), an unquoted $( ) is emitted inside a PS
                // argument-mode bareword, whose $( ) end is found by the same naive paren count.
                case WordPart.CommandSub when parts.Length > 1: return true;
                // `--rcfile=<(cmd)`: PowerShell would read the file name's parenthesised expression as another argument.
                case WordPart.ProcessSub when parts.Length > 1: return true;
                case WordPart.DoubleQuoted dq when EmbedsCommandSubInString(dq.Parts, inDq: true): return true;
                case WordPart.BracedVarSub bv when inDq && BracedVarLeavesString(bv): return true;
                case WordPart.ArithSub arith when inDq && ArithLeavesString(arith): return true;
            }
        }
        return false;
    }

    /// <summary>
    /// A <c>${.}</c> that must not be emitted inside a PS string's <c>$( )</c>: its argument word holds a command
    /// substitution, or its operator argument or subscript holds a character PowerShell's scan of an in-string
    /// <c>$( )</c> misreads (<see cref="PsBuild.HostileInStringSubexpression"/>): a paren (<c>"${u:-x)}"</c> nested
    /// <c>'x)'</c> there; a <c>)</c> or a single-quote mark in it ended the <c>$( )</c> early or left a string open, and
    /// the whole script failed to parse), a backtick, or a double-quote mark (<c>"</c>, U+201C-U+201E).
    /// PowerShell rewrites those marks even inside a literal nested in the <c>$( )</c> of an expandable string:
    /// <c>"$('a""b')"</c> is <c>a"b</c> (a pair becomes one, a backtick before one is consumed), so
    /// <c>echo "${u:-a\"\"b}"</c> printed <c>a"b</c> and <c>"${m[kU+201C U+201D]}"</c> read another key. Such a word is a join.
    /// </summary>
    private static bool BracedVarLeavesString(WordPart.BracedVarSub b)
        => (b.ArgWord is { } arg && ContainsCommandSub(arg)) || PsBuild.HostileInStringSubexpression(b.Suffix) || PsBuild.HostileInStringSubexpression(b.Name);

    /// <summary>
    /// A <c>$(( ))</c> that must not be emitted inside a PS string: a command in it has quoted text, which may hold the
    /// paren that ends the string's <c>$( )</c> early (<c>x=$(( $(grep -c '(' f) + 1 ))</c> failed the whole script).
    /// </summary>
    private static bool ArithLeavesString(WordPart.ArithSub arith)
        => (arith.Expr.Source.Contains("$(", StringComparison.Ordinal) || arith.Expr.Source.Contains('`'))
           && arith.Expr.Source.AsSpan().IndexOfAny('\'', '"', '\\') >= 0;

    // A ${...} or $(( )) anywhere in the word (also inside "...") that must leave the string.
    private static bool HasStringHostileVar(ImmutableArray<WordPart> parts)
    {
        foreach (var p in parts)
        {
            if (p is WordPart.BracedVarSub b && BracedVarLeavesString(b)) return true;
            if (p is WordPart.ArithSub arith && ArithLeavesString(arith)) return true;
            if (p is WordPart.DoubleQuoted dq && HasStringHostileVar(dq.Parts)) return true;
        }
        return false;
    }

    /// <summary>A word that expands <c>$(( ... ))</c> (which may fail with the shell's diagnostic).</summary>
    private static bool ContainsArithSub(ImmutableArray<WordPart> parts)
    {
        foreach (var p in parts)
        {
            if (p is WordPart.ArithSub) return true;
            if (p is WordPart.DoubleQuoted dq && ContainsArithSub(dq.Parts)) return true;
            if (p is WordPart.BracedVarSub { ArgWord: { } arg } && ContainsArithSub(arg)) return true;
            // `${a[1/0]}`: an indexed subscript is an arithmetic expression (`s.sh: line 6: 1/0: division by 0`).
            if (p is WordPart.BracedVarSub { Suffix: { } suffix } && IsArithmeticSubscript(suffix.StartsWith("#L[", StringComparison.Ordinal) ? suffix[2..] : suffix))
                return true;
        }
        return false;
    }

    private static bool ContainsCommandSub(ImmutableArray<WordPart> parts)
    {
        foreach (var p in parts)
        {
            if (p is WordPart.CommandSub) return true;
            if (p is WordPart.DoubleQuoted dq && ContainsCommandSub(dq.Parts)) return true;
            if (p is WordPart.BracedVarSub { ArgWord: { } arg } && ContainsCommandSub(arg)) return true;
        }
        return false;
    }

    /// <summary>Emit <paramref name="parts"/> as join segments (see <see cref="TryEmitJoinedWord"/>);
    /// false for a part this form does not model.</summary>
    private static bool AppendJoinSegments(List<string> segs, ImmutableArray<WordPart> parts, bool inDq)
    {
        // Consecutive string-safe parts inside double quotes collect into one "…" run.
        var run = ImmutableArray.CreateBuilder<WordPart>();
        void FlushRun()
        {
            if (run.Count == 0) return;
            segs.Add(EmitDoubleQuoted(new WordPart.DoubleQuoted(run.ToImmutable())));
            run.Clear();
        }
        foreach (var p in parts)
        {
            switch (p)
            {
                case WordPart.Literal or WordPart.EscapedLiteral when inDq:
                    run.Add(p);
                    break;
                case WordPart.Literal or WordPart.EscapedLiteral or WordPart.SingleQuoted or WordPart.AnsiCQuoted:
                    FlushRun();
                    TryGetPureLiteralText(ImmutableArray.Create(p), out var lit);
                    segs.Add(PsBuild.SingleQuote(lit));
                    break;
                case WordPart.DoubleQuoted dq:
                    FlushRun();
                    if (!AppendJoinSegments(segs, dq.Parts, inDq: true)) return false;
                    break;
                case WordPart.CommandSub cs:
                    FlushRun();
                    // Quoted: newline-preserving string value. Unquoted inside a mixed word: the
                    // lines space-joined, as the glued bareword's $OFS join gave before (its bash
                    // word-splitting is not modelled here).
                    segs.Add(inDq ? EmitCommandSubString(cs, nested: false) : $"(@{EmitCommandSub(cs)[1..]} -join ' ')");
                    break;
                case WordPart.ProcessSub ps:
                    FlushRun();
                    segs.Add(EmitProcessSub(ps));
                    break;
                // `*<(cmd)`: no file name matches a pattern that ends in a temp file's path, so bash passes the pattern as
                // text. PowerShell would read the glued parenthesised expression as another argument.
                case WordPart.GlobPart gp when !inDq && parts.Any(q => q is WordPart.ProcessSub):
                    segs.Add(PsBuild.SingleQuote(gp.Pattern));
                    break;
                case WordPart.TildeSub ts when !inDq && parts.Any(q => q is WordPart.ProcessSub):
                    segs.Add(ts.User is null or "+" or "-" ? EmitWordPart(ts) : PsBuild.SingleQuote("~" + ts.User));
                    if (ts.SlashConsumed) segs.Add("'/'");
                    break;
                case WordPart.BracedVarSub bvs when inDq && BracedVarLeavesString(bvs):
                    FlushRun();
                    segs.Add(EmitBracedVar(bvs, inDoubleQuote: false));
                    break;
                case WordPart.ArithSub arith when inDq && ArithLeavesString(arith):
                    FlushRun();
                    segs.Add(EmitArithSub(arith));
                    break;
                case WordPart.SimpleVarSub or WordPart.BracedVarSub or WordPart.ArithSub:
                    if (inDq) { run.Add(p); break; }
                    segs.Add(EmitWordPart(p));
                    break;
                default:
                    return false;
            }
        }
        FlushRun();
        return true;
    }

    /// <summary>
    /// The INNER text (no surrounding quotes) of <see cref="FlattenPartsToDoubleQuotedString"/>:
    /// each part rendered for placement inside one PowerShell double-quoted string. Shared with
    /// the <c>/tmp</c> word rewrite so it renders the rest of the word through these same part
    /// emitters instead of splicing already-emitted text.
    /// </summary>
    private static void AppendFlattenedParts(StringBuilder sb, ImmutableArray<WordPart> parts)
    {
        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            // The part after the closing quote decides whether a variable that ENDS the quotes needs braces:
            // `"$y"x` emitted "$env:yx" (another, unset variable) and printed nothing.
            if (part is WordPart.DoubleQuoted dq)
                AppendDoubleQuotedInner(sb, dq.Parts, i + 1 < parts.Length ? parts[i + 1] : null);
            else if (part is WordPart.SingleQuoted sq)
                sb.Append(EscapeForDoubleQuoteNested(sq.Value));
            else if (part is WordPart.AnsiCQuoted aq)
                sb.Append(EscapeForDoubleQuoteNested(ExpandAnsiCEscapes(aq.Value)));
            else if (part is WordPart.Literal lit)
                sb.Append(EscapeForDoubleQuoteNested(lit.Value));
            // `\x` in bash is the literal char x. A bare backtick+x is NOT that inside a PS
            // double-quoted string for every x (`` `n `` is a newline, `` `' `` a quote pair).
            else if (part is WordPart.EscapedLiteral esc)
                sb.Append(EscapeForDoubleQuoteNested(esc.Value));
            // A glob fragment in a string value is its text (no pathname expansion in a string or an assignment), escaped
            // like any literal. REGRESSION: its raw pattern went into the "..." (`"${u:-+(<U+201C>) + (cmd) + (<U+201C>)}"`
            // closed the PowerShell string and ran cmd). Guard BashDataNeverCodeGuardTests.
            else if (part is WordPart.GlobPart globText)
                sb.Append(EscapeForDoubleQuoteNested(globText.Pattern));
            // A NESTED expansion (e.g. ${x:-${y:-z}}) must be emitted in double-quote
            // context: its bare form `($env:y ?? "z")` carries raw `"`, which would
            // break out of this surrounding "...". The inDoubleQuote form uses `$(...)`
            // with single-quoted inner literals, which is safe nested here.
            // Same suffix-less-${name} drive-reference guard as AppendDoubleQuotedInner.
            else if (part is WordPart.BracedVarSub { Suffix: null } plainNbvs
                && i + 1 < parts.Length && NextPartNeedsBracing(parts[i + 1]))
                sb.Append(EmitSimpleVarBraced(plainNbvs.Name, strict: true));
            else if (part is WordPart.BracedVarSub nbvs)
                sb.Append(EmitBracedVar(nbvs, inDoubleQuote: true));
            else if (part is WordPart.SimpleVarSub nvs)
            {
                // Same drive-reference guard as AppendDoubleQuotedInner: a following literal
                // starting with ':' (or '.') would fold into the variable token (`$env:x:b`
                // misparses as a provider-qualified path), so brace it (${x}/${env:x}) — this
                // flatten path was missing the bracing its double-quoted sibling applies.
                bool needsBracing = i + 1 < parts.Length && NextPartNeedsBracing(parts[i + 1]);
                sb.Append(needsBracing
                    ? EmitSimpleVarBraced(nvs.Name, strict: true)
                    : EmitSimpleVar(nvs.Name, inDoubleQuote: true, strict: true));
            }
            else if (part is WordPart.CommandSub ncs)
                // Assignment/flatten context (x=$(cmd)) preserves internal newlines and
                // strips trailing ones, like bash — not the array $OFS-join a space.
                sb.Append(EmitCommandSubString(ncs));
            else if (part is WordPart.TildeSub { User: null, SlashConsumed: false }
                     && i + 1 < parts.Length && parts[i + 1] is WordPart.Literal { Value: [':' or '_' or (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'), ..] })
                sb.Append(PsBuild.Home == "$HOME" ? "${HOME}" : PsBuild.Home); // braced: "$HOME:x" would read `$HOME:` as a drive reference
            else
                sb.Append(EmitWordPart(part));

            // ParseTilde consumes the '/' after `~`, so the emitter owes the
            // separator back. EmitWord does this; this flatten path did not, so
            // `PATH=~/bin:~/x` emitted "$HOMEbin:$HOMEx" — and `$HOMEbin` is not a
            // valid PowerShell variable reference, so the whole file failed to parse.
            if (part is WordPart.TildeSub { SlashConsumed: true })
                sb.Append('/');
        }
    }

    private static bool NextPartNeedsBracing(WordPart part)
    {
        // Text that would FOLD INTO the preceding PowerShell variable token inside a "…" string:
        // ':' → drive/scope reference ($env:PATH: misparse), '.' → property access, and every char
        // PowerShell reads as part of a variable NAME — letters, digits, '_', '?'. bash ends the name
        // at the closing brace, so `"${f}x"` / `"${f}_bak"` / `x="${f}1"` emitted `$env:fx` (another,
        // unset variable) and printed "" silently. A `$f` (no braces) is never followed by a name
        // char — the parser takes it into the name — but `$f?` is.
        static bool Folds(char c) => c is ':' or '.' or '_' or '?' || char.IsLetterOrDigit(c);
        // Quoted text glued after the variable folds the same way once flattened into one string:
        // `$y'x'`, `$y"x"`, `"$y""x"`.
        return part switch
        {
            WordPart.Literal lit => lit.Value.Length > 0 && Folds(lit.Value[0]),
            WordPart.EscapedLiteral el => el.Value.Length > 0 && Folds(el.Value[0]),
            // An empty quoted part adds nothing, so what follows IT touches the name (`"$x"""b`): brace.
            WordPart.SingleQuoted sq => sq.Value.Length == 0 || Folds(sq.Value[0]),
            WordPart.AnsiCQuoted aq => ExpandAnsiCEscapes(aq.Value) is not { Length: > 0 } s || Folds(s[0]),
            WordPart.DoubleQuoted dq => dq.Parts.Length == 0 || NextPartNeedsBracing(dq.Parts[0]),
            _ => false,
        };
    }
}
