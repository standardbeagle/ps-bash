using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// Word splitting + pathname expansion of an UNQUOTED expansion result (<c>$(cmd)</c>, <c>`cmd`</c>,
/// <c>$x</c> in a <c>for</c> list), emitted by the transpiler as
/// <c>@(ConvertTo-BashWords -Text &lt;value&gt;)</c>.
///
/// <para>bash expands an unquoted substitution to TEXT, then splits that text into words on
/// <c>$IFS</c>, then expands every word that contains a glob character against the filesystem
/// (nullglob off: a pattern with no match stays as the literal word). The emitter used to hand the
/// capture array straight to PowerShell, which splits on LINES only, so
/// <c>for f in $(echo a b c)</c> iterated once over <c>a b c</c>.</para>
///
/// <para>Output is the list of words (an empty/whitespace-only value yields NO word, so the loop runs
/// zero times and a command operand is elided).</para>
/// </summary>
[Cmdlet(VerbsData.ConvertTo, "BashWords")]
[OutputType(typeof(string))]
public sealed class ConvertToBashWordsCommand : BashCmdlet
{
    [Parameter(Position = 0, ValueFromPipeline = true)]
    [AllowNull]
    [AllowEmptyString]
    public string? Text { get; set; }

    /// <summary>With <see cref="Fields"/>: what is glued before the expansion (<c>=$*=</c>, <c>"$d"/$x</c>), as PATTERN text:
    /// the emitter escapes its quoted parts with a backslash (<c>PsEmitter.AffixPatternExpr</c>, the rule of every pattern
    /// word), so <c>"a[b]"$e</c> arrives as <c>a\[b\]</c> and names <c>a[b]</c>. It is never split.</summary>
    [Parameter] [AllowNull] [AllowEmptyString] public string? Prefix { get; set; }

    /// <summary>With <see cref="Fields"/>: what is glued after the expansion, as pattern text like <see cref="Prefix"/>.</summary>
    [Parameter] [AllowNull] [AllowEmptyString] public string? Suffix { get; set; }

    /// <summary>The expansion's values, one field source each (every positional parameter, or the one variable).</summary>
    [Parameter] [AllowNull] [AllowEmptyCollection] public object?[]? Fields { get; set; }

    /// <summary>The prefix has quoted text, so it anchors a field even when empty (<c>""$x</c>).</summary>
    [Parameter] public SwitchParameter PrefixQuoted { get; set; }

    /// <summary>The suffix has quoted text (<c>$x""</c>).</summary>
    [Parameter] public SwitchParameter SuffixQuoted { get; set; }

    protected override void ProcessRecord()
    {
        var ifs = BashVariableStore.Get("IFS");
        var words = Fields is not null || Prefix is not null || Suffix is not null
            ? BashWordSplitter.AffixFields(Prefix ?? "", Suffix ?? "",
                (Fields ?? Array.Empty<object?>()).Select(f => f is null ? null : (f is PSObject p ? p.BaseObject : f).ToString()).ToList(), ifs,
                PrefixQuoted.IsPresent, SuffixQuoted.IsPresent)
            : BashWordSplitter.Split(Text, ifs).ConvertAll(w => BashField.OfValue(w));
        bool extglob = InvokeBashShoptCommand.IsEnabled("extglob");
        foreach (var word in words)
        {
            if (!BashWordSplitter.HasGlobChars(word.Pattern, extglob))
            {
                WriteObject(word.Text);
                continue;
            }

            foreach (var expanded in ExpandGlob(word))
                WriteObject(expanded);
        }
    }

    /// <summary>
    /// Pathname expansion of one split word (the shared <see cref="BashGlob"/> engine, so a word from a
    /// substitution globs exactly like a literal pattern: relative matches, hidden files only for a
    /// <c>.</c> pattern, sorted; no match keeps the word, <c>nullglob</c> / <c>failglob</c> honoured).
    /// </summary>
    private IEnumerable<string> ExpandGlob(BashField field)
    {
        string word = field.Text, pattern = field.Pattern;
        if (ConvertToBashGlobCommand.IsNoGlob(SessionState) || !BashGlob.HasPattern(pattern)) return new[] { word };

        string cwd = SessionDirectory.StartOf(SessionState);
        var matches = BashGlob.Expand(pattern, cwd, InvokeBashShoptCommand.IsEnabled("dotglob"),
            InvokeBashShoptCommand.IsEnabled("globstar"), InvokeBashShoptCommand.IsEnabled("nocaseglob"),
            skipDots: InvokeBashShoptCommand.IsEnabled("globskipdots"), extGlob: InvokeBashShoptCommand.IsEnabled("extglob"));
        if (matches.Count > 0) return matches;

        if (InvokeBashShoptCommand.IsEnabled("failglob")) ConvertToBashGlobCommand.FailGlob(this, word);
        return InvokeBashShoptCommand.IsEnabled("nullglob") ? Array.Empty<string>() : new[] { word };
    }
}

/// <summary>
/// One field of a split word: its text (the word when nothing matches it) and the pattern it is matched with, in which the
/// characters that were quoted or escaped in the script match themselves.
/// </summary>
internal readonly record struct BashField(string Text, string Pattern)
{
    public override string ToString() => Text;

    /// <summary>A field made of an unquoted value alone: every character of it can be pattern syntax.</summary>
    public static BashField OfValue(string text, bool? windows = null) => Of(text, null, windows);

    /// <summary>
    /// The field of <paramref name="text"/>, where <paramref name="literal"/> marks the characters that match themselves
    /// (null: none). In an unquoted value a backslash escapes the character after it, as in bash; one that ends the value
    /// escapes nothing, and least of all the quoted text glued to it, so it is a backslash. On Windows, in a path that starts
    /// with a drive (<c>C:\dir\*</c>), every backslash is a separator.
    /// </summary>
    public static BashField Of(string text, IReadOnlyList<bool>? literal, bool? windows = null)
    {
        bool win = windows ?? OperatingSystem.IsWindows();
        bool drivePath = win && text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] == '\\'
            && !BashGlobText.BeginsNameWithBackslash(text, win);
        if (literal is null && !drivePath) return new BashField(text, text);
        var pattern = new System.Text.StringBuilder(text.Length + 4);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (drivePath && c == '\\') pattern.Append('/');
            else if (literal is not null && literal[i]) pattern.Append(BashGlobText.Escape(c.ToString()));
            else if (c != '\\') pattern.Append(c);
            else if (i + 1 < text.Length && !(literal is not null && literal[i + 1])) pattern.Append(c).Append(text[++i]);
            else pattern.Append("\\\\");
        }
        return new BashField(text, pattern.ToString());
    }
}

/// <summary>Pure word-splitting rules (bash "Word Splitting"), kept separate from the cmdlet for tests.</summary>
internal static class BashWordSplitter
{
    private static bool IsIfsWhitespace(char c) => c is ' ' or '\t' or '\n';

    /// <summary>
    /// Splits <paramref name="text"/> on <paramref name="ifs"/> (null = unset = space, tab, newline).
    /// IFS whitespace folds and is trimmed at both ends; every non-whitespace IFS character is its own
    /// delimiter and keeps empty fields between neighbours (<c>IFS=: ; a::b</c> = a, "", b) but a single
    /// trailing delimiter does not add a field. An empty IFS splits nothing.
    /// </summary>
    public static List<string> Split(string? text, string? ifs)
    {
        var words = new List<string>();
        if (string.IsNullOrEmpty(text)) return words;
        ifs ??= " \t\n";
        if (ifs.Length == 0)
        {
            words.Add(text);
            return words;
        }

        bool IsWs(char c) => ifs.IndexOf(c) >= 0 && IsIfsWhitespace(c);
        bool IsNonWs(char c) => ifs.IndexOf(c) >= 0 && !IsIfsWhitespace(c);

        int i = 0, n = text.Length;
        while (i < n && IsWs(text[i])) i++;
        while (i < n)
        {
            int start = i;
            while (i < n && ifs.IndexOf(text[i]) < 0) i++;
            words.Add(text.Substring(start, i - start));
            if (i >= n) break;

            if (IsWs(text[i]))
            {
                while (i < n && IsWs(text[i])) i++;
                if (i < n && IsNonWs(text[i]))
                {
                    i++;
                    while (i < n && IsWs(text[i])) i++;
                }
            }
            else
            {
                i++;
                while (i < n && IsWs(text[i])) i++;
            }
        }
        return words;
    }

    /// <summary>
    /// An unquoted <c>$*</c> / <c>$@</c> / <c>$x</c>, alone or with text glued on (<c>=$*=</c>, <c>a$x</c>). bash 5.2:
    /// the values (every positional parameter, or the one variable) are joined with the first IFS character (space
    /// when IFS is unset), the prefix and suffix glued on, and the result split on IFS. <c>IFS=x; set -- "" ""</c>:
    /// <c>$*</c> is one empty field, <c>=$*=</c> is <c>=</c> <c>=</c>; <c>set -- a "" b</c>: <c>$*</c> is a, "", b.
    /// An empty IFS splits nothing: each value is its own field (text glued to the first and last) and empty fields
    /// are dropped. No values at all is the prefix and suffix alone (<c>=$*=</c> is <c>==</c>).
    /// </summary>
    /// <para>The prefix and suffix are pattern text, in which a backslash makes the next character match itself (the script
    /// quoted it). They are never split (<c>IFS=:; x=c; a:b$x</c> is <c>a:bc</c>). A
    /// quoted affix (<paramref name="prefixQuoted"/> / <paramref name="suffixQuoted"/>) anchors a field even when it is
    /// empty, as bash's quoted null does: A='  abc  ', <c>""$A</c> is <c>""</c> <c>abc</c> and <c>$A""</c> is <c>abc</c> <c>""</c>.</para>
    public static List<BashField> AffixFields(string prefix, string suffix, IReadOnlyList<string?> values, string? ifs,
        bool prefixQuoted = false, bool suffixQuoted = false)
    {
        var units = new Units();
        var words = new List<BashField>();
        if (ifs is { Length: 0 })
        {
            int count = Math.Max(values.Count, 1);
            for (int i = 0; i < count; i++)
            {
                bool first = i == 0, last = i == count - 1;
                units.Clear();
                if (first) units.AddPattern(prefix);
                if (i < values.Count) units.AddValue(values[i]);
                if (last) units.AddPattern(suffix);
                bool anchored = first && (prefixQuoted || count == 1 && suffixQuoted) || last && suffixQuoted;
                if (units.Count > 0 || anchored) words.Add(units.Field(0, units.Count));
            }
            return words;
        }
        units.AddPattern(prefix);
        if (prefixQuoted) units.AddAnchor();
        for (int i = 0; i < values.Count; i++)
        {
            if (i > 0) units.AddValue((ifs is null ? ' ' : ifs[0]).ToString());
            units.AddValue(values[i]);
        }
        if (suffixQuoted) units.AddAnchor();
        units.AddPattern(suffix);
        return SplitTagged(units, ifs ?? " \t\n");
    }

    private enum UnitKind : byte
    {
        /// <summary>A character of the expansion: split on IFS, pattern syntax.</summary>
        Value,
        /// <summary>Unquoted text beside it: not split, pattern syntax.</summary>
        Text,
        /// <summary>Quoted or escaped text beside it: not split, matches itself.</summary>
        Quoted,
        /// <summary>A quoted null: no character, but it makes the field it sits in exist.</summary>
        Anchor,
    }

    /// <summary>The characters of a word before it is split, each with where it came from.</summary>
    private sealed class Units
    {
        private readonly System.Text.StringBuilder _text = new();
        private readonly List<UnitKind> _kinds = new();

        public int Count => _kinds.Count;
        public UnitKind Kind(int i) => _kinds[i];
        public char Char(int i) => _text[i];

        public void Clear() { _text.Clear(); _kinds.Clear(); }

        private void Add(char c, UnitKind kind) { _text.Append(c); _kinds.Add(kind); }

        public void AddValue(string? value) { foreach (char c in value ?? "") Add(c, UnitKind.Value); }

        public void AddAnchor() => Add('\0', UnitKind.Anchor);

        public void AddPattern(string pattern)
        {
            for (int i = 0; i < pattern.Length; i++)
                if (pattern[i] == '\\' && i + 1 < pattern.Length) Add(pattern[++i], UnitKind.Quoted);
                else Add(pattern[i], UnitKind.Text);
        }

        public BashField Field(int from, int to)
        {
            var text = new System.Text.StringBuilder(to - from);
            var literal = new List<bool>(to - from);
            for (int i = from; i < to; i++)
            {
                if (_kinds[i] == UnitKind.Anchor) continue;
                text.Append(_text[i]);
                literal.Add(_kinds[i] == UnitKind.Quoted);
            }
            return BashField.Of(text.ToString(), literal);
        }
    }

    /// <summary><see cref="Split"/> where only the expansion's characters can delimit and anchors are dropped from the
    /// fields they make exist (see <see cref="AffixFields"/>).</summary>
    private static List<BashField> SplitTagged(Units units, string ifs)
    {
        var words = new List<BashField>();
        bool IsIfs(int k) => units.Kind(k) == UnitKind.Value && ifs.IndexOf(units.Char(k)) >= 0;
        bool IsWs(int k) => IsIfs(k) && IsIfsWhitespace(units.Char(k));
        bool IsNonWs(int k) => IsIfs(k) && !IsIfsWhitespace(units.Char(k));
        int i = 0, n = units.Count;
        while (i < n && IsWs(i)) i++;
        while (i < n)
        {
            int start = i;
            while (i < n && !IsIfs(i)) i++;
            words.Add(units.Field(start, i));
            if (i >= n) break;

            if (IsWs(i))
            {
                while (i < n && IsWs(i)) i++;
                if (i < n && IsNonWs(i))
                {
                    i++;
                    while (i < n && IsWs(i)) i++;
                }
            }
            else
            {
                i++;
                while (i < n && IsWs(i)) i++;
            }
        }
        return words;
    }

    /// <summary>An unescaped pattern character, or with <paramref name="extglob"/> an extglob group (<c>${undef:-@(foo|bar).py}</c> globs).</summary>
    public static bool HasGlobChars(string pattern, bool extglob = false)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\') { i++; continue; }
            if (pattern[i] is '*' or '?' or '[') return true;
            if (extglob && pattern[i] is '@' or '+' or '!' && i + 1 < pattern.Length && pattern[i + 1] == '(') return true;
        }
        return false;
    }

    /// <summary>
    /// A match as bash prints it: for a relative pattern, the path relative to the working directory
    /// with forward slashes; an absolute pattern keeps its absolute form.
    /// </summary>
    public static string RelativizeMatch(string pattern, string match, string cwd)
    {
        bool rooted = pattern.StartsWith('/') || pattern.StartsWith('\\') || pattern.StartsWith('~')
            || (pattern.Length >= 2 && pattern[1] == ':');
        if (rooted) return match;

        string prefix = cwd.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        return match.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? BashPath.ToShell(match.Substring(prefix.Length))
            : match;
    }
}
