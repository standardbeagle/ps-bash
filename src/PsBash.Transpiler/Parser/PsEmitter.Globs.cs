using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// Pathname expansion: which words glob, and the pattern text handed to the one glob engine. Every other use of a pattern:
// PsEmitter.Patterns.cs.
public static partial class PsEmitter
{
    /// <summary>An extglob (<c>@(a|$b)</c>) whose arms hold an expansion or a backtick substitution.</summary>
    private static bool IsDynamicExtglob(string pattern) =>
        pattern.Length > 1 && pattern[1] == '(' && pattern.AsSpan().IndexOfAny('$', '`') >= 0;

    /// <summary>
    /// An extglob's text cut into its operators (<c>@(</c>, <c>|</c>, <c>)</c>, nested <c>!(</c> ...) and the
    /// arm text between them. Quotes, backslash escapes, <c>$( )</c>, <c>${ }</c>, backticks and bracket
    /// expressions are kept whole inside an arm.
    /// </summary>
    internal static List<(string Text, bool IsOperator)> SplitExtglob(string pattern)
    {
        var result = new List<(string, bool)>();
        var arm = new StringBuilder();
        int depth = 0;
        void FlushArm()
        {
            if (arm.Length == 0) return;
            result.Add((arm.ToString(), false));
            arm.Clear();
        }
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c is '?' or '*' or '+' or '@' or '!' && i + 1 < pattern.Length && pattern[i + 1] == '(')
            {
                FlushArm();
                result.Add((pattern.Substring(i, 2), true));
                depth++;
                i++;
                continue;
            }
            if (depth > 0 && c is '|' or ')')
            {
                FlushArm();
                result.Add((c.ToString(), true));
                if (c == ')') depth--;
                continue;
            }
            int end = i;
            switch (c)
            {
                case '\\':
                    end = Math.Min(i + 1, pattern.Length - 1);
                    break;
                case '\'':
                    end = pattern.IndexOf('\'', i + 1);
                    break;
                case '`':
                    end = pattern.IndexOf('`', i + 1);
                    break;
                case '"':
                    for (end = i + 1; end < pattern.Length && pattern[end] != '"'; end++)
                        if (pattern[end] == '\\') end++;
                    break;
                case '$' when i + 1 < pattern.Length && pattern[i + 1] is '(' or '{':
                {
                    char open = pattern[i + 1], close = open == '(' ? ')' : '}';
                    int nest = 0;
                    for (end = i + 1; end < pattern.Length; end++)
                    {
                        if (pattern[end] == open) nest++;
                        else if (pattern[end] == close && --nest == 0) break;
                    }
                    break;
                }
                case '[':
                {
                    int close = pattern.IndexOf(']', i + 2 < pattern.Length ? i + 2 : i + 1);
                    end = close > 0 ? close : i;
                    break;
                }
            }
            if (end < i || end >= pattern.Length) end = pattern.Length - 1;
            arm.Append(pattern, i, end - i + 1);
            i = end;
        }
        FlushArm();
        return result;
    }

    private static string NormalizePosixGlobClasses(string pattern)
    {
        if (!pattern.Contains("[:", StringComparison.Ordinal) ||
            pattern.Length < 2 || pattern[0] != '[' || pattern[^1] != ']')
            return pattern;

        var result = new StringBuilder(pattern.Length);
        result.Append('[');
        for (int pos = 1; pos < pattern.Length - 1;)
        {
            if (pattern[pos] == '[' && pos + 1 < pattern.Length - 1 &&
                pattern[pos + 1] is '.' or '=')
            {
                char marker = pattern[pos + 1];
                int close = pattern.IndexOf($"{marker}]", pos + 2, StringComparison.Ordinal);
                if (close < 0) return pattern;
                result.Append(pattern, pos, close + 2 - pos);
                pos = close + 2;
                continue;
            }

            if (pattern[pos] == '[' && pos + 1 < pattern.Length - 1 && pattern[pos + 1] == ':')
            {
                int close = pattern.IndexOf(":]", pos + 2, StringComparison.Ordinal);
                if (close < 0) return pattern;
                string name = pattern[(pos + 2)..close];
                string? replacement = name switch
                {
                    "alnum" => "A-Za-z0-9",
                    "alpha" => "A-Za-z",
                    // Backticks keep whitespace inside the unquoted PowerShell token.
                    "blank" => "` `t",
                    "digit" => "0-9",
                    "lower" => "a-z",
                    "space" => "` `t`r`n`f`v",
                    "upper" => "A-Z",
                    "word" => "A-Za-z0-9_",
                    "xdigit" => "A-Fa-f0-9",
                    _ => null,
                };
                if (replacement is null) return pattern;
                result.Append(replacement);
                pos = close + 2;
                continue;
            }

            result.Append(pattern[pos++]);
        }
        result.Append(']');
        return result.ToString();
    }

    /// <summary>
    /// <c>ab+($ABC)</c> / <c>+($v)</c>: an extglob whose one expansion is a bare unquoted variable arm is split like
    /// <c>ab$ABC</c>, because bash expands and IFS-splits the word before it is a pattern (IFS=c ABC='c?d' gives the
    /// fields <c>ab+(</c> and <c>?d)</c>, each then globbed). <paramref name="flat"/> is the word with the extglob's
    /// operators and static arms, all unquoted and so all pattern text, around the variable at <paramref name="at"/>.
    /// False for any other shape (quotes, escapes, a second expansion), which keeps the run-time pattern form.
    /// </summary>
    private static bool TryFlattenSplitExtglob(CompoundWord word, out CompoundWord flat, out int at)
    {
        flat = word;
        at = 0;
        var parts = ImmutableArray.CreateBuilder<WordPart>();
        var text = new StringBuilder();
        bool found = false, sawExtglob = false;
        foreach (var p in word.Parts)
        {
            switch (p)
            {
                case WordPart.Literal l:
                    text.Append(l.Value);
                    break;
                case WordPart.GlobPart g when !IsDynamicExtglob(g.Pattern):
                    if (g.Pattern.AsSpan().IndexOfAny('\'', '"', '\\') >= 0) return false;
                    text.Append(g.Pattern);
                    break;
                case WordPart.GlobPart g:
                    if (sawExtglob) return false;
                    sawExtglob = true;
                    foreach (var (t, isOperator) in SplitExtglob(g.Pattern))
                    {
                        if (isOperator) { text.Append(t); continue; }
                        var arm = BashParser.DecomposeWord(t);
                        bool bareVar = arm is [WordPart.SimpleVarSub { Name: var n }] && IsOrdinaryVarName(n)
                            || arm is [WordPart.BracedVarSub { Suffix: null, Name: var bn }] && IsOrdinaryVarName(bn);
                        if (bareVar && !found)
                        {
                            found = true;
                            if (text.Length > 0) parts.Add(new WordPart.GlobPart(text.ToString()));
                            text.Clear();
                            at = parts.Count;
                            parts.Add(arm[0]);
                        }
                        else if (t.AsSpan().IndexOfAny("$`'\"\\") >= 0) return false;
                        else text.Append(t);
                    }
                    break;
                default:
                    return false;
            }
        }
        if (!found) return false;
        if (text.Length > 0) parts.Add(new WordPart.GlobPart(text.ToString()));
        flat = new CompoundWord(parts.ToImmutable());
        return true;
    }

    // ───────────────────────────── Pathname expansion (globbing) ─────────────────────────────
    //
    // bash's expansion order ends  … word splitting -> PATHNAME EXPANSION -> quote removal, and the
    // SHELL does it: `echo *` prints file names because echo is handed names. The mapped cmdlets used to
    // get the literal pattern (and some expanded it themselves, with their own dialect: hidden files
    // included, absolute paths), while echo / printf / functions / natives / for lists / arrays never
    // expanded at all. A glob word is therefore expanded HERE, by ConvertTo-BashGlob, and the command
    // receives the names. See docs/specs/emitter-strategy.md "Pathname expansion".

    /// <summary>
    /// A word with an UNQUOTED glob part (<c>*</c>, <c>?</c>, <c>[set]</c>) the shell expands: every other
    /// part must be one the pattern builder can render (literals, quotes, expansions, tilde). Words with an
    /// extglob (<c>+(a|b)</c>, not implemented), process substitution or brace expansion (<c>*.{c,h}</c>: its
    /// own array form) keep their old emission.
    /// </summary>
    private static bool IsGlobWord(CompoundWord word)
    {
        bool glob = false;
        foreach (var part in word.Parts)
        {
            switch (part)
            {
                case WordPart.GlobPart gp:
                    glob = true;
                    break;
                case WordPart.Literal or WordPart.EscapedLiteral or WordPart.SingleQuoted or WordPart.AnsiCQuoted
                    or WordPart.DoubleQuoted or WordPart.SimpleVarSub or WordPart.BracedVarSub
                    or WordPart.CommandSub or WordPart.ArithSub or WordPart.TildeSub:
                    break;
                default:
                    return false;
            }
        }
        return glob;
    }

    /// <summary>
    /// The pattern text of one static extglob arm: quoted and escaped text is literal (backslash-escaped, with the
    /// extglob operators <c>| ( )</c> too), unquoted text and glob parts stay pattern syntax. An arm holding
    /// anything else keeps its source spelling.
    /// </summary>
    private static string StaticExtglobArm(string arm)
    {
        var sb = new StringBuilder(arm.Length + 4);
        void Quoted(string text) => sb.Append(BashPattern.EscapeLiteral(text));
        foreach (var part in BashParser.DecomposeWord(arm))
        {
            switch (part)
            {
                case WordPart.Literal l: sb.Append(l.Value); break;
                case WordPart.GlobPart g: sb.Append(g.Pattern); break;
                case WordPart.EscapedLiteral e: Quoted(e.Value); break;
                case WordPart.SingleQuoted q: Quoted(q.Value); break;
                case WordPart.AnsiCQuoted a: Quoted(ExpandAnsiCEscapes(a.Value)); break;
                case WordPart.DoubleQuoted dq when TryGetStaticArgValue(new CompoundWord(ImmutableArray.Create<WordPart>(dq))) is { } t:
                    Quoted(t);
                    break;
                default: return arm;
            }
        }
        return sb.ToString();
    }

    private static string EscapeGlobLiteral(string text) => BashPattern.EscapeLiteral(text);

    /// <summary>
    /// A PowerShell expression for the glob pattern TEXT of <paramref name="word"/> (guard with
    /// <see cref="IsGlobWord"/>), in bash's dialect: glob parts verbatim, everything quoted or escaped
    /// backslash-escaped, unquoted expansions spliced in active (their glob characters match, as in bash),
    /// quoted expansions escaped at run time. A drive-style prefix (<c>/c/Users/</c>) and <c>/tmp/</c> are
    /// mapped like any other path word, with forward slashes (the pattern's only separator).
    /// </summary>
    /// <param name="word">The glob word.</param>
    /// <param name="mapPaths">False for a pattern that is not a path (<c>[[ $p == /tmp/$x ]]</c> compares
    /// text): no <c>/tmp/</c> or drive-prefix mapping.</param>
    /// <param name="parenSafe">The expression sits inside a PowerShell <c>"$( )"</c> string: no literal piece carries a raw paren.</param>
    /// <param name="valuesByShopt">A <c>case</c> arm: an unquoted expansion's extglob syntax counts only
    /// while <c>shopt extglob</c> is on (<c>PsBuild.PatternValue</c>). <c>[[ ]]</c> matches as if extglob were on, and
    /// the parameter-expansion operators apply the option to their whole pattern at run time.</param>
    private static string EmitGlobPatternExpr(CompoundWord word, bool mapPaths = true, bool parenSafe = false, bool valuesByShopt = false)
    {
        const string Escape = "[PsBash.Cmdlets.BashGlobText]::Escape(";
        var pieces = new List<string>();
        var lit = new StringBuilder();

        void Flush()
        {
            if (lit.Length == 0) return;
            string quoted = PsBuild.SingleQuote(lit.ToString());
            pieces.Add(parenSafe ? PsBuild.ParenSafeLiteral(quoted) : quoted);
            lit.Clear();
        }
        void Dynamic(string expr)
        {
            Flush();
            pieces.Add("(" + expr + ")");
        }
        // An unquoted expansion's value is pattern text; where the context says so, extglob in it follows the shopt.
        string Active(string expr) => valuesByShopt ? PsBuild.PatternValue(expr) : expr;

        for (int i = 0; i < word.Parts.Length; i++)
        {
            switch (word.Parts[i])
            {
                case WordPart.Literal l:
                {
                    string text = l.Value;
                    if (mapPaths && i == 0 && text.StartsWith("/tmp/", StringComparison.Ordinal))
                    {
                        Dynamic(Escape + PsBuild.RuntimeToShellPath(PsBuild.TempDirExpr) + ")");
                        text = text[4..];
                    }
                    else if (mapPaths && i == 0 && TryTranslateMsysDrivePath(text, out var drive))
                        text = BashPath.ToShell(drive, windows: true);
                    // Unquoted text: its `[ ] ! ^ -` stay pattern syntax, so a bracket built around an expansion
                    // (`[$c]`, `["$x"a]`) is a bracket, as in bash.
                    lit.Append(BashPattern.EscapeWordText(text));
                    break;
                }
                case WordPart.EscapedLiteral e:
                    lit.Append(BashPattern.EscapeLiteral(e.Value));
                    break;
                case WordPart.SingleQuoted sq:
                    lit.Append(BashPattern.EscapeLiteral(sq.Value));
                    break;
                case WordPart.AnsiCQuoted aq:
                    lit.Append(BashPattern.EscapeLiteral(ExpandAnsiCEscapes(aq.Value)));
                    break;
                case WordPart.GlobPart gp when IsDynamicExtglob(gp.Pattern):
                    // `@($a|$b)`, `!($str)`: the extglob operators stay pattern syntax, each arm is a word of
                    // its own (expansions spliced, quoted text escaped). Its `$a` matched the text "$a".
                    foreach (var (text, isOperator) in SplitExtglob(gp.Pattern))
                    {
                        if (isOperator) lit.Append(text);
                        else Dynamic(EmitGlobPatternExpr(new CompoundWord(BashParser.DecomposeWord(text)), mapPaths: false, parenSafe: parenSafe, valuesByShopt: valuesByShopt));
                    }
                    break;
                case WordPart.GlobPart gp when gp.Pattern.Length > 1 && gp.Pattern[1] == '(' && gp.Pattern.AsSpan().IndexOfAny('\'', '"') >= 0:
                    // `@(x|'*'|'|')`: a quoted arm is literal text with its quotes removed, so an unmatched word
                    // prints `@(x|*||)` (it kept the quote characters).
                    foreach (var (text, isOperator) in SplitExtglob(gp.Pattern))
                        lit.Append(isOperator ? text : StaticExtglobArm(text));
                    break;
                case WordPart.GlobPart gp:
                    // A class's quoted members are literal and its quotes drop: [a"]"b] is {a, ], b}.
                    lit.Append(gp.Pattern.StartsWith('[') ? BashParser.UnquoteClass(gp.Pattern) : gp.Pattern);
                    break;
                case WordPart.DoubleQuoted dq:
                    if (dq.Parts.All(p => p is WordPart.Literal or WordPart.EscapedLiteral)
                        && TryGetStaticArgValue(new CompoundWord(ImmutableArray.Create<WordPart>(dq))) is { } dqText)
                        lit.Append(BashPattern.EscapeLiteral(dqText));
                    else
                        Dynamic(Escape + EmitDoubleQuoted(dq) + ")");
                    break;
                // The parser consumes the `/` after a tilde; EmitWord re-adds it when parts follow.
                case WordPart.TildeSub { User: null or "+" or "-" } ts:
                    Dynamic(Escape + PsBuild.RuntimeToShellPath(EmitWordPart(ts)) + ")");
                    if (ts.SlashConsumed) lit.Append('/');
                    break;
                case WordPart.TildeSub ts:
                    lit.Append(BashPattern.EscapeLiteral("~" + ts.User));
                    if (ts.SlashConsumed) lit.Append('/');
                    break;
                case WordPart.CommandSub cs:
                    Dynamic(Active(EmitCommandSubString(cs, nested: false)));
                    break;
                default: // SimpleVarSub, BracedVarSub, ArithSub: unquoted, so glob-active
                    Dynamic(Active(EmitWordPart(word.Parts[i])));
                    break;
            }
        }
        Flush();

        if (pieces.Count == 0)
            return "''"; // an empty pattern (`case x in "")`)
        if (pieces.Count == 1)
            return pieces[0];
        // A leading '' forces string concatenation when the first piece is an expression.
        return "('' + " + string.Join(" + ", pieces) + ")";
    }
}
