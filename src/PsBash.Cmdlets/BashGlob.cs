using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// The text conventions of a glob pattern the transpiler hands to <c>ConvertTo-BashGlob</c>. Public because
/// emitted PowerShell reaches it as <c>[PsBash.Cmdlets.BashGlobText]::Escape(...)</c>.
/// </summary>
public static class BashGlobText
{
    /// <summary>
    /// Makes <paramref name="literal"/> inert inside a glob pattern: a quoted or escaped <c>* ? [ ] \ ( ) |</c> must
    /// match itself (<c>"*"</c>, <c>\*</c>, <c>"$x"</c> where x holds a star), and a quoted <c>]</c> cannot close a
    /// bracket (<c>[a"$x"</c> with x=<c>]</c> stays literal). The pattern dialect is bash's own:
    /// <c>\</c> escapes the next character and <c>/</c> separates components. The rule is
    /// <see cref="PsBash.Core.Parser.BashPattern.EscapeLiteral"/>, which the emitter uses for the text it knows.
    /// </summary>
    public static string Escape(string? literal) => PsBash.Core.Parser.BashPattern.EscapeLiteral(literal);

    /// <summary>
    /// Windows: <paramref name="word"/> (plain text, <c>\</c> an ordinary character) has a file name that begins with a
    /// backslash: at its start (<c>\*</c>, <c>\\server\share\*</c>) or after a <c>/</c> (<c>dir/\*</c>). In bash that is a
    /// name like any other, and no Windows file has it, so such a word matches nothing and stays text. It is never the root
    /// of the current drive or a server: with an empty variable in front (<c>$dir\\*</c>) the script never named one. A
    /// backslash after a name or a drive letter (<c>dir\*</c>, <c>C:\*</c>) is a separator. The one rule for everything that
    /// expands patterns: <see cref="BashGlob"/>, the commands' own operands, the module's <c>Resolve-BashGlob</c>.
    /// </summary>
    public static bool BeginsNameWithBackslash(string? word) => BeginsNameWithBackslash(word, OperatingSystem.IsWindows());

    internal static bool BeginsNameWithBackslash(string? word, bool windows)
        => windows && word is not null && (word.StartsWith('\\') || word.Contains("/\\", StringComparison.Ordinal));
}

/// <summary>bash <c>${v@Q}</c>. Emitted PowerShell reaches it as <c>[PsBash.Cmdlets.BashQuoteText]::ForReuse(...)</c>.</summary>
public static class BashQuoteText
{
    /// <summary>Scalar <c>${v@K}</c> / <c>${v@k}</c> (quoted value) and <c>${v@A}</c> (the assignment that recreates it); "" when unset.</summary>
    public static string Transform(char op, string name, object? psVar)
    {
        if (psVar is System.Collections.IDictionary or System.Collections.IList) return "";
        string? env = BashVariableStore.Get(name);
        if (env is null) return "";
        string q = ForReuse(env);
        if (op != 'A') return q;
        string attrs = Attributes(name, psVar);
        return (attrs.Length == 0 ? "" : "declare -" + attrs + " ") + name + "=" + q;
    }

    /// <summary>The <c>${v@a}</c> attribute letters: <c>a</c>/<c>A</c> for an array kind, then <c>i</c>, <c>r</c>, <c>x</c>.</summary>
    public static string Attributes(string name, object? value)
    {
        string kind = value is System.Collections.IDictionary ? "A" : value is System.Collections.IList ? "a" : "";
        return kind + BashShellState.AttributeLetters(name);
    }

    /// <summary>Single-quoted form (<c>'</c> written as <c>'\''</c>); a control character switches to <c>$'...'</c>.</summary>
    public static string ForReuse(string? value)
    {
        value ??= string.Empty;
        foreach (char c in value)
            if (c < ' ' || c == '\u007f') return InvokeBashPrintfCommand.ShellQuote(value);
        return "'" + value.Replace("'", "'\\''") + "'";
    }

    /// <summary>
    /// Quote removal on a word read at run time (an assoc subscript named through <c>${!ref}</c>: <c>"al"e</c> is
    /// <c>ale</c>). Single quotes keep everything; inside double quotes a backslash escapes only <c>$ ` " \</c>;
    /// outside quotes a backslash escapes the next character. No expansion is done.
    /// </summary>
    public static string RemoveQuotes(string? word) => PsBash.Core.BashQuoting.RemoveQuotes(word);
}

/// <summary>
/// Pathname expansion (bash "Filename Expansion") of ONE word: the pure engine behind
/// <c>ConvertTo-BashGlob</c> and <c>ConvertTo-BashWords</c>.
///
/// <para>Rules (bash 5.2, <c>nullglob</c>/<c>dotglob</c> off by default): the pattern is split into
/// <c>/</c>-separated components; a component with a glob character is matched against the entries of the
/// directory reached so far (<c>*</c> <c>?</c> <c>[set]</c> with <c>!</c>/<c>^</c> negation, ranges and
/// <c>[:class:]</c>), a plain component is just appended. A name that starts with <c>.</c> is matched only
/// by a pattern component that starts with a literal <c>.</c> (unless <c>dotglob</c>), and <c>.</c> /
/// <c>..</c> are never matched by a glob. Matches within a directory are sorted in ordinal (byte) order,
/// depth first, so the result equals the C / C.UTF-8 collation of the oracle. Results keep the form the
/// pattern was written in: a relative pattern gives relative paths, an absolute one absolute paths, a
/// trailing <c>/</c> keeps only directories and is kept. No match yields an empty list (the caller keeps
/// the literal word, or applies <c>nullglob</c> / <c>failglob</c>).</para>
///
/// <para><c>globstar</c>: a <c>**</c> component matches zero or more directory levels (dot-directories only under
/// <c>dotglob</c>, symlinked directories are not followed); as the last component it matches every file and
/// directory below, and as the last component before a trailing <c>/</c> every directory below. Its results are sorted as a
/// whole, like bash. Every component is matched by the one pattern compiler (<c>BashPattern</c>, through
/// <see cref="LsGlob"/>); <c>nocaseglob</c> folds characters, never a POSIX class (bash 5.2). Not implemented: collation order other than ordinal.</para>
/// </summary>
internal static class BashGlob
{
    /// <summary>True when <paramref name="pattern"/> has an unescaped <c>*</c>, <c>?</c> or a <c>[..]</c> class.</summary>
    public static bool HasPattern(string pattern)
    {
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\') { i++; continue; }
            if (c is '*' or '?') return true;
            if (c is '+' or '@' or '!' && i + 1 < pattern.Length && pattern[i + 1] == '(') return true;
            if (c == '[' && HasClosingBracket(pattern, i + 2))
                return true;
        }
        return false;
    }

    /// <summary>An unescaped <c>]</c> at or after <paramref name="from"/>: an escaped (quoted) <c>\]</c> cannot close a
    /// bracket, so <c>[hello\]</c> is a literal word, not a class.</summary>
    private static bool HasClosingBracket(string pattern, int from)
    {
        for (int j = from; j < pattern.Length; j++)
        {
            if (pattern[j] == '\\') { j++; continue; }
            if (pattern[j] == ']') return true;
        }
        return false;
    }

    /// <summary>The literal text of a pattern with its backslash escapes removed (what an unmatched pattern prints as).</summary>
    public static string Unescape(string pattern)
    {
        if (pattern.IndexOf('\\') < 0) return pattern;
        var sb = new StringBuilder(pattern.Length);
        for (int i = 0; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\' && i + 1 < pattern.Length) i++;
            sb.Append(pattern[i]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// A directory separator at <c>s[i]</c>: an unescaped <c>/</c>, or on Windows a LITERAL backslash (the escaped pair
    /// <c>\\</c>, from a quoted or escaped one: <c>'C:\dir\'*.txt</c>). No Windows file name can hold a backslash, so
    /// it can only mean a separator; it used to be matched as a name character and the pattern never expanded. One that
    /// begins a name is none (<see cref="BeginsNameWithBackslash"/>).
    /// </summary>
    private static bool IsSeparatorAt(string s, int i, bool windows, out int width)
    {
        if (s[i] == '/') { width = 1; return true; }
        if (windows && s[i] == '\\' && i + 1 < s.Length && s[i + 1] == '\\') { width = 2; return true; }
        width = 0;
        return false;
    }

    /// <summary><see cref="BashGlobText.BeginsNameWithBackslash(string)"/> for pattern text, where a literal backslash is the pair <c>\\</c>.</summary>
    private static bool BeginsNameWithBackslash(string pattern)
    {
        bool atName = true;
        for (int i = 0; i < pattern.Length; i++)
        {
            bool escaped = pattern[i] == '\\' && i + 1 < pattern.Length;
            if (atName && escaped && pattern[i + 1] == '\\') return true;
            atName = pattern[i] == '/';
            if (escaped) i++;
        }
        return false;
    }

    /// <summary>Splits on separators (<see cref="IsSeparatorAt"/>); each part keeps the separator that followed it, so a match prints as typed.</summary>
    private static List<(string Comp, char Sep)> SplitComponents(string rest, bool windows)
    {
        var parts = new List<(string, char)>();
        var cur = new StringBuilder();
        for (int i = 0; i < rest.Length; i++)
        {
            if (IsSeparatorAt(rest, i, windows, out int w)) { parts.Add((cur.ToString(), rest[i])); cur.Clear(); i += w - 1; continue; }
            char c = rest[i];
            if (c == '\\' && i + 1 < rest.Length) { cur.Append(c).Append(rest[++i]); continue; }
            cur.Append(c);
        }
        parts.Add((cur.ToString(), '/'));
        return parts;
    }

    /// <summary>The index just past the run of separators starting at <paramref name="i"/>.</summary>
    private static int SkipSeparators(string s, int i, bool windows)
    {
        while (i < s.Length && IsSeparatorAt(s, i, windows, out int w)) i += w;
        return i;
    }

    /// <summary>Matches of <paramref name="pattern"/>, resolved against <paramref name="cwd"/>; empty when nothing matches.</summary>
    /// <param name="skipDots"><c>globskipdots</c> (on by default): when off, a component that starts with a literal
    /// <c>.</c> also matches the entries <c>.</c> and <c>..</c> (<c>.*</c> lists <c>. ..</c> first).</param>
    /// <param name="windows">Read the pattern as on Windows, where a literal backslash separates; null: this system.</param>
    /// <param name="extGlob">The pattern's extglob operators are active: always for a word the script spelled
    /// (ps-bash accepts them with <c>shopt extglob</c> off), <c>shopt extglob</c> for a word that came from an expansion
    /// (bash's matcher reads <c>v='@(a|b)'; echo $v</c> literally while the option is off).</param>
    public static List<string> Expand(string pattern, string cwd, bool dotGlob, bool globStar = false, bool noCase = false, bool skipDots = true, bool? windows = null, bool extGlob = true)
    {
        bool win = windows ?? OperatingSystem.IsWindows();
        var ignore = GlobIgnorePatterns();
        if (ignore is null) return ExpandCore(pattern, cwd, dotGlob, globStar, noCase, skipDots, win, extGlob);
        // GLOBIGNORE set (non-empty): dotfiles become matchable, `.` / `..` never are, and matches equal to an ignore pattern drop out.
        var all = ExpandCore(pattern, cwd, dotGlob: true, globStar, noCase, skipDots, win, extGlob);
        all.RemoveAll(m => { var b = m.TrimEnd('/'); b = b[(b.LastIndexOf('/') + 1)..]; return b is "." or ".." || ignore.Exists(p => IsIgnored(m, p)); });
        return all;
    }

    private static List<string>? GlobIgnorePatterns()
    {
        var v = BashVariableStore.Get("GLOBIGNORE");
        if (string.IsNullOrEmpty(v)) return null;
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        void Flush() { if (cur.Length > 0) list.Add(cur.ToString()); cur.Clear(); }
        for (int i = 0; i < v.Length; i++)
        {
            if (v[i] == '\\' && i + 1 < v.Length) { cur.Append(v[i]).Append(v[++i]); continue; }
            // A `:` inside a bracket expression (`[[:alnum:]]*`) is part of the pattern, not a separator.
            if (v[i] == '[' && BracketEnd(v, i) is var end and > 0) { cur.Append(v, i, end - i + 1); i = end; continue; }
            if (v[i] == ':') { Flush(); continue; }
            cur.Append(v[i]);
        }
        Flush();
        return list;
    }

    /// <summary>
    /// Windows: the pattern's leading literal directory, when spelled <c>/c/...</c>, <c>/mnt/c/...</c> or <c>/tmp/...</c>,
    /// becomes the directory it names (<see cref="PsBash.Core.RuntimePath.Map"/>, which a redirect, <c>cd</c> and
    /// <c>cat</c> use), with <c>/</c> separators: the spelling the emitter gives the same LITERAL word. A prefix that
    /// arrives by expansion (<c>S=/c/x; ls $S/*.txt</c>) only meets the mapping here. Only the part before the first
    /// glob character or escape is mapped; a pattern without such a prefix is returned as is.
    /// </summary>
    private static string MapUnixRoot(string pattern)
    {
        if (pattern.Length < 2 || pattern[0] != '/') return pattern;
        int meta = pattern.AsSpan().IndexOfAny("*?[\\");
        int cut = pattern.LastIndexOf('/', meta < 0 ? pattern.Length - 1 : meta) + 1;   // the head ends with its `/`
        string head = pattern[..cut];
        string mapped = PsBash.Core.RuntimePath.Map(head);
        if (string.Equals(mapped, head, StringComparison.Ordinal)) return pattern;
        mapped = PsBash.Core.BashPath.ToShell(mapped);
        if (!mapped.EndsWith('/')) mapped += "/";
        return BashGlobText.Escape(mapped) + pattern[cut..];
    }

    // bash matches an ignore pattern against the whole result with FNM_PATHNAME: `*.txt` keeps `foo/two.txt`. The
    // pattern is a run-time value: its extglob operators count only while `shopt extglob` is on.
    private static bool IsIgnored(string match, string pattern)
        => BashPatternMatch.Matches(match, pattern, PsBash.Core.Parser.BashPatternOptions.Pathname
            | (InvokeBashShoptCommand.IsEnabled("extglob") ? 0 : PsBash.Core.Parser.BashPatternOptions.NoExtGlob));

    /// <summary>Index of the <c>]</c> closing the bracket expression opened at <paramref name="open"/>; -1 when unclosed.</summary>
    internal static int BracketEnd(string text, int open)
    {
        int i = open + 1;
        if (i < text.Length && text[i] is '!' or '^') i++;
        if (i < text.Length && text[i] == ']') i++; // a leading ] is a member
        for (; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length) { i++; continue; }
            if (text[i] == '[' && i + 1 < text.Length && text[i + 1] is ':' or '.' or '=')
            {
                int close = text.IndexOf(text[i + 1] + "]", i + 2, StringComparison.Ordinal);
                if (close > 0) { i = close + 1; continue; }
            }
            if (text[i] == ']') return i;
        }
        return -1;
    }

    private static List<string> ExpandCore(string pattern, string cwd, bool dotGlob, bool globStar, bool noCase, bool skipDots, bool windows, bool extGlob)
    {
        if (windows && BeginsNameWithBackslash(pattern)) return new List<string>();
        if (OperatingSystem.IsWindows()) pattern = MapUnixRoot(pattern);
        string prefix = "";
        string dir = cwd;
        string rest = pattern;

        if (pattern.StartsWith('/'))
        {
            prefix = "/";
            dir = Path.GetPathRoot(cwd) is { Length: > 0 } root ? root : "/";
            rest = pattern[SkipSeparators(pattern, 0, windows)..];
        }
        else if (windows && pattern.Length >= 3 && char.IsAsciiLetter(pattern[0])
                 && pattern[1] == ':' && IsSeparatorAt(pattern, 2, windows, out _))
        {
            prefix = pattern[..2] + (pattern[2] == '/' ? "/" : "\\");
            dir = pattern[..2] + "\\";
            rest = pattern[SkipSeparators(pattern, 2, windows)..];
        }

        var split = SplitComponents(rest, windows);
        bool dirOnly = false;
        char trailingSep = '/';
        if (split.Count > 1 && split[^1].Comp.Length == 0)
        {
            dirOnly = true;
            split.RemoveAt(split.Count - 1);
            trailingSep = split[^1].Sep;
        }
        // `a//b`: the empty part goes, with the separator after it (the one before it stays).
        split.RemoveAll(p => p.Comp.Length == 0);
        if (split.Count == 0) return new List<string>();
        var comps = new List<string>(split.Count);
        foreach (var p in split) comps.Add(p.Comp);

        var frontier = new List<(string Pfx, string Fs)> { (prefix, dir) };
        for (int i = 0; i < comps.Count && frontier.Count > 0; i++)
        {
            bool last = i == comps.Count - 1;
            string comp = comps[i];
            string sep = last ? "" : split[i].Sep == '/' ? "/" : "\\";
            var next = new List<(string, string)>();
            foreach (var (pfx, fsDir) in frontier)
            {
                if (globStar && comp == "**")
                {
                    if (last && dirOnly)
                    {
                        // `a/**/`: `a/` itself, then every directory below, each with the one trailing separator.
                        if (i > 0) next.Add((pfx[..^1], fsDir));
                        AddDescendants(pfx, fsDir, dotGlob, includeFiles: false, next, dirSlash: false);
                    }
                    else if (last)
                    {
                        if (i > 0) next.Add((pfx, fsDir)); // `a/**` lists `a/` itself first
                        AddDescendants(pfx, fsDir, dotGlob, includeFiles: true, next);
                    }
                    else { next.Add((pfx, fsDir)); AddDescendants(pfx, fsDir, dotGlob, includeFiles: false, next); }
                    continue;
                }
                if (!HasPattern(comp))
                {
                    string name = Unescape(comp);
                    string full = Path.Combine(fsDir, name);
                    bool isDir = SafeDirectoryExists(full);
                    if (!isDir && (!last || dirOnly || !File.Exists(full))) continue;
                    next.Add((pfx + name + sep, full));
                    continue;
                }

                foreach (var name in ListNames(fsDir, withDots: !skipDots && comp.StartsWith('.')))
                {
                    if (!LsGlob.Match(comp, name, dotGlob, noCase, extGlob)) continue;
                    string full = Path.Combine(fsDir, name);
                    if (!last || dirOnly)
                    {
                        if (!SafeDirectoryExists(full)) continue;
                    }
                    next.Add((pfx + name + sep, full));
                }
            }
            frontier = next;
        }

        var results = new List<string>(frontier.Count);
        foreach (var (pfx, _) in frontier) results.Add(dirOnly ? pfx + trailingSep : pfx);
        if (globStar)
        {
            results.Sort(StringComparer.Ordinal);
            // Two `**` components can reach the same path by several routes (`**/**/*.*`): list each once.
            for (int k = results.Count - 1; k > 0; k--)
                if (results[k] == results[k - 1]) results.RemoveAt(k);
        }
        return results;
    }

    /// <summary>Pre-order walk below <paramref name="fsDir"/> (sorted names): directories, plus files when asked.</summary>
    /// <param name="dirSlash">A directory is listed with a trailing <c>/</c> (by default when only directories are).</param>
    private static void AddDescendants(string pfx, string fsDir, bool dotGlob, bool includeFiles, List<(string, string)> sink, bool? dirSlash = null)
    {
        bool slash = dirSlash ?? !includeFiles;
        foreach (var name in ListNames(fsDir))
        {
            if (!dotGlob && name.StartsWith('.')) continue;
            string full = Path.Combine(fsDir, name);
            bool isDir = SafeDirectoryExists(full) && !IsLink(full);
            if (!isDir && !includeFiles) continue;
            sink.Add((pfx + name + (slash ? "/" : ""), full));
            if (isDir) AddDescendants(pfx + name + "/", full, dotGlob, includeFiles, sink, dirSlash);
        }
    }

    private static bool IsLink(string path)
    {
        try { return new DirectoryInfo(path).LinkTarget is not null; } catch { return false; }
    }

    private static bool SafeDirectoryExists(string path)
    {
        try { return Directory.Exists(path); } catch { return false; }
    }

    /// <summary>Entry names of a directory in ordinal order; empty when it cannot be read.</summary>
    private static List<string> ListNames(string dir, bool withDots = false)
    {
        var names = new List<string>();
        if (withDots) { names.Add("."); names.Add(".."); }
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                names.Add(Path.GetFileName(entry));
        }
        catch
        {
            // unreadable / vanished: no matches, like bash
        }
        names.Sort(StringComparer.Ordinal);
        return names;
    }
}
