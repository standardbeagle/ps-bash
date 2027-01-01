using System.Collections.Immutable;
using System.Text;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Transpiler;

namespace PsBash.Core.Parser;

// Brace expansion, done while transpiling: {a,b}, {1..5}, and a brace word that also globs.
public static partial class PsEmitter
{
    private static bool HasBraceExpansion(ImmutableArray<WordPart> parts)
    {
        foreach (var part in parts)
        {
            if (part is WordPart.BracedTuple or WordPart.BracedRange)
                return true;
        }
        return false;
    }

    /// <summary>The text a prefix/suffix part contributes to every brace item: a quoted or escaped literal is
    /// its value (`\{`, `'x'` have no quote/backtick left to print), anything else is emitted as before.</summary>
    private static string BraceAffixText(WordPart part)
        => part is WordPart.Literal or WordPart.EscapedLiteral or WordPart.SingleQuoted
           && TryGetPureLiteralText(ImmutableArray.Create(part), out var text)
            ? text
            : EmitWordPart(part);

    // A brace item with an expansion (`{$a,b}`) is word text: decompose it; a plain item stays one literal.
    // A LEADING item that starts with ~ (`{~,~/x}`) is tilde-expanded once the braces are gone, as in bash.
    private static ImmutableArray<WordPart> BraceItemParts(string item, bool leading = false)
        => item.Contains('$') || item.Contains('`') || (leading && item.StartsWith('~'))
            ? BashParser.DecomposeWord(item)
            : ImmutableArray.Create<WordPart>(new WordPart.Literal(item));

    // One brace's alternatives as part lists. A quoted empty item (`{"",a}`) becomes an empty single-quoted part, so the
    // word it makes counts as quoted and stays (DropsEmptyBraceWord).
    private static List<ImmutableArray<WordPart>> BraceAlternatives(WordPart part, bool leading)
    {
        var items = ExpandBrace(part);
        var alts = new List<ImmutableArray<WordPart>>(items.Count);
        for (int i = 0; i < items.Count; i++)
            alts.Add(part is WordPart.BracedTuple tuple && tuple.IsQuotedEmpty(i)
                ? ImmutableArray.Create<WordPart>(new WordPart.SingleQuoted(""))
                : BraceItemParts(items[i], leading));
        return alts;
    }

    /// <summary>
    /// True when a word brace expansion produced is dropped if it comes out empty: bash removes an unquoted word that
    /// expands to nothing (<c>{a,}</c> is one word, <c>{,}</c> none, <c>$e{a,}</c> none with <c>e</c> unset), and keeps
    /// one with any quoted part (<c>{"",a}</c>, <c>''{a,}</c>, <c>{"$e",b}</c>). A tilde or glob part is never empty.
    /// </summary>
    internal static bool DropsEmptyBraceWord(ImmutableArray<WordPart> word)
    {
        foreach (var p in word)
            if (p is WordPart.SingleQuoted or WordPart.AnsiCQuoted or WordPart.DoubleQuoted or WordPart.EscapedLiteral
                or WordPart.TildeSub or WordPart.GlobPart)
                return false;
        return true;
    }
    // Joining text after an item that ends in a variable name continues that NAME, as in bash's textual
    // expansion (`{$a,b}_c` reads `$a_c`).
    private static ImmutableArray<WordPart> AppendBraceParts(ImmutableArray<WordPart> head, ImmutableArray<WordPart> tail)
    {
        if (head.Length > 0 && head[^1] is WordPart.SimpleVarSub v && tail.Length > 0 && tail[0] is WordPart.Literal lit)
        {
            int n = 0;
            while (n < lit.Value.Length && (char.IsAsciiLetterOrDigit(lit.Value[n]) || lit.Value[n] == '_')) n++;
            if (n > 0)
            {
                var merged = head.RemoveAt(head.Length - 1).Add(new WordPart.SimpleVarSub(v.Name + lit.Value[..n]));
                if (n < lit.Value.Length) merged = merged.Add(new WordPart.Literal(lit.Value[n..]));
                return merged.AddRange(tail.RemoveAt(0));
            }
        }
        return head.AddRange(tail);
    }

    /// <summary><c>~{/src,root}</c>: the parser left the leading ~ as text (brace expansion comes first); each resulting
    /// word's tilde prefix is expanded afterwards (<c>~/src ~root</c>).</summary>
    private static bool HasTildeBeforeBrace(ImmutableArray<WordPart> parts)
        => parts.Length > 1 && parts[0] is WordPart.Literal { Value: "~" } && parts[1] is WordPart.BracedTuple or WordPart.BracedRange;

    /// <summary>The words a brace word expands to, each as its parts. <paramref name="alternatives"/> gives one brace's items
    /// (the flag: nothing stands before it).</summary>
    private static List<ImmutableArray<WordPart>> BraceWords(ImmutableArray<WordPart> parts,
        Func<WordPart, bool, List<ImmutableArray<WordPart>>> alternatives)
    {
        var combos = new List<ImmutableArray<WordPart>> { ImmutableArray<WordPart>.Empty };
        foreach (var part in parts)
        {
            var alts = part is WordPart.BracedTuple or WordPart.BracedRange
                ? alternatives(part, combos.Count == 1 && combos[0].IsEmpty)
                : new List<ImmutableArray<WordPart>> { ImmutableArray.Create(part) };
            CheckBraceWords((long)combos.Count * alts.Count);
            var next = new List<ImmutableArray<WordPart>>(combos.Count * alts.Count);
            foreach (var head in combos)
                foreach (var alt in alts)
                    next.Add(AppendBraceParts(head, alt));
            combos = next;
        }
        return HasTildeBeforeBrace(parts) ? combos.ConvertAll(RetildeBraceWord) : combos;
    }

    /// <summary>Adds one word of a brace expansion to a list, unless it is empty and dropped; true when only the run can tell
    /// (<see cref="DropsEmptyBraceWord"/>), which needs the <c>;</c> form of the list.</summary>
    private static bool AddBraceElement(List<string> elements, ImmutableArray<WordPart> combo)
    {
        string word = FlattenPartsToDoubleQuotedString(combo);
        if (!DropsEmptyBraceWord(combo)) { elements.Add(word); return false; }
        if (TryGetPureLiteralText(combo, out var text))
        {
            if (text.Length > 0) elements.Add(word);
            return false;
        }
        elements.Add($"({word} | Where-Object {{ $_ -ne '' }})");
        return true;
    }

    /// <summary>One brace's items as the parts the script wrote, so a quoted pattern character stays quoted.</summary>
    private static List<ImmutableArray<WordPart>> BraceAlternativesAsWritten(WordPart part, bool leading)
    {
        if (part is not WordPart.BracedTuple tuple) return BraceAlternatives(part, leading);
        var alts = new List<ImmutableArray<WordPart>>(tuple.Items.Length);
        for (int i = 0; i < tuple.Items.Length; i++)
        {
            string item = tuple.ItemAsWritten(i);
            alts.Add(item.Length == 0 ? ImmutableArray<WordPart>.Empty
                : BashParser.DecomposeWord(!leading && item.StartsWith('~') ? "\\" + item : item, braceExpansion: false));
        }
        return alts;
    }

    /// <summary>
    /// A brace word with a pattern (<see cref="IsBraceGlobWord"/>): bash expands the braces first, then each resulting word
    /// on its own. A word that still has an unquoted pattern goes the way of every pattern word
    /// (<see cref="EmitGlobPatternExpr"/>), any other is its text: <c>{*.txt,'*.txt'}</c> is the matches and the name
    /// <c>*.txt</c>.
    /// </summary>
    private static string EmitBraceGlobArray(CompoundWord word)
    {
        // Plain text around and inside the braces: the words' text is the pattern, one list and one expansion.
        if (word.Parts.All(p => p is WordPart.Literal { Value: var v } && v.AsSpan().IndexOfAny("*?\\") < 0
                || p is WordPart.GlobPart { Pattern: var g } && g.AsSpan().IndexOfAny("'\"\\$`") < 0 || p is WordPart.BracedRange
                || p is WordPart.BracedTuple t && Enumerable.Range(0, t.Items.Length).All(i => t.ItemAsWritten(i).AsSpan().IndexOfAny("'\"\\$`~") < 0))
            && !HasTildeBeforeBrace(word.Parts))
            return "@(" + EmitBraceExpandedWord(word.Parts) + " | ConvertTo-BashGlob)";

        var elements = new List<string>();
        foreach (var combo in BraceWords(word.Parts, BraceAlternativesAsWritten))
        {
            var one = new CompoundWord(combo);
            if (IsGlobWord(one)) elements.Add(PsBuild.GlobWordArray(EmitGlobPatternExpr(one)));
            else AddBraceElement(elements, combo);
        }
        return "@(" + string.Join("; ", elements) + ")";
    }

    private static string EmitBraceExpandedWord(ImmutableArray<WordPart> parts)
    {
        // Adjacent brace expansions cross-multiply: bash `{a..c}{1..2}` -> a1 a2 b1 b2 c1 c2.
        // With 2+ brace parts, compute the full Cartesian product across all segments
        // (each brace contributes its item list; every other part is one literal segment).
        int braceCount = 0;
        foreach (var p in parts)
            if (p is WordPart.BracedTuple or WordPart.BracedRange) braceCount++;
        // `{a,b}$x`, `{1..3}"$y"`, `{a,b}$(cmd)`: a non-literal part cannot be spliced into a single-quoted
        // item (it emitted `a$env:x`). Each combination is a part list, emitted as one expansion-aware word.
        if (DynamicBraceCombos(parts) is { } dynCombos)
        {
            // A word with no quoted part that comes out empty is dropped (DropsEmptyBraceWord): known now when its text
            // is literal (`{a,}`), at run time when it holds an expansion (`{$a,b}_c` with `$a_c` unset). A quoted one
            // stays (`{"$a",b}`). A run-time drop needs the `;` form: in a comma list an empty pipeline is a $null item.
            var elements = new List<string>(dynCombos.Count);
            bool runtimeDrop = false;
            foreach (var combo in dynCombos)
            {
                string word = FlattenPartsToDoubleQuotedString(combo);
                if (!DropsEmptyBraceWord(combo)) elements.Add(word);
                else if (TryGetPureLiteralText(combo, out var text)) { if (text.Length > 0) elements.Add(word); }
                else { elements.Add($"({word} | Where-Object {{ $_ -ne '' }})"); runtimeDrop = true; }
            }
            return $"@({string.Join(runtimeDrop ? "; " : ",", elements)})";
        }
        if (braceCount >= 2)
        {
            // Each word carries whether any of its text was quoted: an empty one that was not is dropped (`{,a}{,b}`).
            var combos = new List<(string Text, bool Quoted)> { ("", false) };
            foreach (var part in parts)
            {
                var segment = new List<(string Text, bool Quoted)>();
                if (part is WordPart.BracedTuple or WordPart.BracedRange)
                {
                    var braceItems = ExpandBrace(part);
                    for (int i = 0; i < braceItems.Count; i++)
                        segment.Add((braceItems[i], part is WordPart.BracedTuple tuple && tuple.IsQuotedEmpty(i)));
                }
                else segment.Add((BraceAffixText(part), part is not WordPart.Literal));
                CheckBraceWords((long)combos.Count * segment.Count); // bound the product before building it
                var next = new List<(string Text, bool Quoted)>(combos.Count * segment.Count);
                foreach (var head in combos)
                    foreach (var s in segment)
                        next.Add((head.Text + s.Text, head.Quoted || s.Quoted));
                combos = next;
            }
            var crossItems = new List<string>(combos.Count);
            foreach (var c in combos)
                if (c.Text.Length > 0 || c.Quoted)
                    crossItems.Add(PsBuild.SingleQuote(c.Text));
            return $"@({string.Join(',', crossItems)})";
        }

        // Collect prefix (parts before brace), brace expansion, suffix (parts after brace).
        var prefix = new StringBuilder();
        var suffix = new StringBuilder();
        WordPart? bracePart = null;
        bool foundBrace = false;
        bool affixQuoted = false;   // `''{a,}`: a quoted affix keeps the empty word

        for (int i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (!foundBrace && part is WordPart.BracedTuple or WordPart.BracedRange)
            {
                bracePart = part;
                foundBrace = true;
                continue;
            }
            affixQuoted |= part is not WordPart.Literal;
            (foundBrace ? suffix : prefix).Append(BraceAffixText(part));
        }

        string pre = prefix.ToString();
        string suf = suffix.ToString();
        var all = ExpandBrace(bracePart!);
        // `{a,}`, `{,}`: a bare empty item makes an empty unquoted word, which bash drops; `{"",a}` keeps its "".
        var expanded = new List<string>(all.Count);
        for (int i = 0; i < all.Count; i++)
            if (all[i].Length > 0 || pre.Length > 0 || suf.Length > 0 || affixQuoted
                || (bracePart is WordPart.BracedTuple tuple && tuple.IsQuotedEmpty(i)))
                expanded.Add(all[i]);

        // If no prefix/suffix, emit the bare expansion.
        if (pre.Length == 0 && suf.Length == 0)
            return FormatBraceArray(expanded);

        // With prefix/suffix, generate explicit items. Route through PsBuild so an
        // item/prefix/suffix containing a quote is escaped (a hand-built `'{...}'`
        // emitted `@('a','b'c'd')` — a PowerShell parse error — for `{a,b'c'd}`).
        var items = new List<string>();
        foreach (string item in expanded)
            items.Add(PsBuild.SingleQuote(pre + item + suf));

        return $"@({string.Join(',', items)})";
    }

    /// <summary>One word of a brace-expanded <c>~{...}</c>: its leading literal text re-read up to the first <c>/</c> so the
    /// tilde prefix expands (<c>~/src</c> is the home directory's src, <c>~root</c> another user's home).</summary>
    private static ImmutableArray<WordPart> RetildeBraceWord(ImmutableArray<WordPart> word)
    {
        int n = 0;
        var text = new StringBuilder();
        while (n < word.Length && word[n] is WordPart.Literal l) { text.Append(l.Value); n++; }
        string s = text.ToString();
        int slash = s.IndexOf('/');
        string prefix = slash < 0 ? s : s[..(slash + 1)];
        var head = BashParser.DecomposeWord(prefix, braceExpansion: false);
        if (head.IsDefaultOrEmpty || head[0] is not (WordPart.TildeSub or WordPart.SingleQuoted { Tilde: not null })) return word;
        if (slash >= 0 && slash + 1 < s.Length) head = head.Add(new WordPart.Literal(s[(slash + 1)..]));
        return head.AddRange(word.RemoveRange(0, n));
    }

    private static List<string> ExpandBrace(WordPart part)
    {
        if (part is WordPart.BracedTuple tuple)
            return new List<string>(tuple.Items);

        // The ONE sequence expander (BraceSequence: step, direction, zero padding, the word cap), shared with a
        // nested `{x,{1..10..3}}`.
        var range = (WordPart.BracedRange)part;
        return new BraceSequence(false, range.Start, range.End, range.Step, range.ZeroPad).Words();
    }

    /// <summary>
    /// Most words one brace-expanded word may produce. Expansion happens at TRANSPILE time — in the
    /// launcher, or inside the shared host for eval/source — so an unbounded product
    /// (<c>{a,b}</c>×30 = 2^30 words) exhausted memory and killed the process. Past the cap the word is
    /// a clean parse error (bash would grind through it until malloc fails).
    /// </summary>
    internal const long MaxBraceWords = 1_000_000;

    internal static void CheckBraceWords(long count)
    {
        if (count > MaxBraceWords)
            throw new ParseException(
                $"brace expansion too large ({count} words; the limit is {MaxBraceWords})", 1, 1, "brace");
    }

    private static string FormatBraceArray(List<string> items)
    {
        // Check if all items are integers — use PS range operator if sequential.
        // Only a canonical integer (PsBuild.IsBareIntegerValue: no leading zero, no sign but `-`, at most 18
        // digits) may stay bare; `08`, `-0`, `1e5` are quoted items. long.TryParse cannot fail on one.
        if (items.Count >= 2 && items.All(PsBuild.IsBareIntegerValue)
            && long.TryParse(items[0], out long first)
            && long.TryParse(items[^1], out long last))
        {
            bool isSequential = true;
            long step = first <= last ? 1 : -1;
            for (int i = 0; i < items.Count; i++)
            {
                if (!long.TryParse(items[i], out long v) || v != first + i * step)
                {
                    isSequential = false;
                    break;
                }
            }
            if (isSequential)
                return $"@({first}..{last})";
        }

        // Otherwise emit as array literal.
        var formatted = new List<string>();
        foreach (string item in items)
        {
            if (PsBuild.IsBareIntegerValue(item))
                formatted.Add(item);
            else
                formatted.Add(PsBuild.SingleQuote(item));
        }
        return $"@({string.Join(',', formatted)})";
    }
    /// <summary>
    /// A word with a brace expansion AND an unquoted glob, beside the braces or in an item (<c>*.{c,h}</c>,
    /// <c>"$d"/{a,b}*</c>, <c>{*.c,'*.h'}</c>): see <see cref="EmitBraceGlobArray"/>. Every other part must be one a
    /// pattern word can hold (<see cref="IsGlobWord"/>).
    /// </summary>
    private static bool IsBraceGlobWord(CompoundWord word)
    {
        bool brace = false, glob = false;
        foreach (var part in word.Parts)
        {
            switch (part)
            {
                case WordPart.BracedTuple bt:
                    brace = true;
                    // `{**/*.*,}`: a glob inside an item is pathname-expanded once the braces are gone. A quoted one
                    // (`{'*',b}`) is text; that it is quoted is only in the item as written.
                    for (int i = 0; i < bt.Items.Length && !glob; i++)
                        glob = bt.ItemAsWritten(i).AsSpan().IndexOfAny('*', '?', '[') >= 0
                            && BashParser.DecomposeWord(bt.ItemAsWritten(i), braceExpansion: false).Any(p => p is WordPart.GlobPart);
                    break;
                case WordPart.BracedRange:
                    brace = true;
                    break;
                case WordPart.GlobPart:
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
        return brace && glob;
    }
}
