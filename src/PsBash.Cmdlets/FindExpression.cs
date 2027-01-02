using System.Globalization;
using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>The per-entry evaluation context shared by every predicate leaf and action.</summary>
internal sealed class FindCtx
{
    public FileSystemInfo Item = null!;     // the entry itself (lstat view)
    public FileSystemInfo Eff = null!;      // the entry find sees: the link target under -L/-H, else Item
    public bool Resolved;                   // Eff is a followed link target
    public bool IsDir;                      // a directory as find sees it
    public bool LinkLeaf;                   // a link that is not followed (-type l)
    public string Display = "";
    public string Start = "";
    public int Depth;
    public bool Prune;
    public Func<FindStat> StatFn = null!;
    private FindStat? _stat;
    public FindStat Stat => _stat ??= StatFn();
}

internal enum FTk { Leaf, And, Or, Not, LParen, RParen, Comma }

/// <summary>A parsed expression token. <see cref="Text"/> is the word as typed (for GNU's "expected an expression after" errors).</summary>
internal readonly record struct FindTok(FTk Kind, Func<FindCtx, bool>? Pred, string Text = "");

internal sealed class FindSyntaxException : Exception
{
    public FindSyntaxException(string message) : base(message) { }
}

/// <summary>
/// <c>find</c>'s expression: its tokens made into one predicate, with GNU's precedence <c>!</c> over AND (explicit
/// <c>-a</c> or juxtaposition) over OR over <c>,</c> (the value of the last member); and the tests that need more than a line.
/// </summary>
internal static class FindExpression
{
    internal static Func<FindCtx, bool> ParseFindExpr(IReadOnlyList<FindTok> toks)
    {
        if (toks.Count == 0) return static _ => true;
        int pos = 0;
        var pred = ParseList(toks, ref pos);
        if (pos != toks.Count)
            throw new FindSyntaxException("invalid expression; you have too many ')'");
        return pred;
    }

    private static void RequireTerm(IReadOnlyList<FindTok> t, int p, string after)
    {
        if (p >= t.Count || !IsTermStart(t[p].Kind))
            throw new FindSyntaxException($"expected an expression after '{after}'");
    }

    private static Func<FindCtx, bool> ParseList(IReadOnlyList<FindTok> t, ref int p)
    {
        var left = ParseOr(t, ref p);
        while (p < t.Count && t[p].Kind == FTk.Comma)
        {
            string text = t[p].Text;
            p++;
            RequireTerm(t, p, text);
            var right = ParseOr(t, ref p);
            var l = left;
            left = c => { l(c); return right(c); };
        }
        return left;
    }

    private static Func<FindCtx, bool> ParseOr(IReadOnlyList<FindTok> t, ref int p)
    {
        var left = p < t.Count && t[p].Kind == FTk.Or ? (static _ => true) : ParseAnd(t, ref p);
        while (p < t.Count && t[p].Kind == FTk.Or)
        {
            string text = t[p].Text;
            p++;
            RequireTerm(t, p, text);
            var right = ParseAnd(t, ref p);
            var l = left;
            left = c => l(c) || right(c);
        }
        return left;
    }

    private static Func<FindCtx, bool> ParseAnd(IReadOnlyList<FindTok> t, ref int p)
    {
        if (p < t.Count && t[p].Kind == FTk.And)
        {
            string lead = t[p].Text;
            p++;
            RequireTerm(t, p, lead);
        }
        var left = ParseNot(t, ref p);
        while (p < t.Count && (t[p].Kind == FTk.And || IsTermStart(t[p].Kind)))
        {
            if (t[p].Kind == FTk.And)
            {
                string text = t[p].Text;
                p++;
                RequireTerm(t, p, text);
            }
            var right = ParseNot(t, ref p);
            var l = left;
            left = c => l(c) && right(c);
        }
        return left;
    }

    private static Func<FindCtx, bool> ParseNot(IReadOnlyList<FindTok> t, ref int p)
    {
        if (p < t.Count && t[p].Kind == FTk.Not)
        {
            string text = t[p].Text;
            p++;
            RequireTerm(t, p, text);
            var inner = ParseNot(t, ref p);
            return c => !inner(c);
        }
        return ParseTerm(t, ref p);
    }

    private static Func<FindCtx, bool> ParseTerm(IReadOnlyList<FindTok> t, ref int p)
    {
        if (p >= t.Count) throw new FindSyntaxException("invalid expression");
        var tok = t[p];
        if (tok.Kind == FTk.Comma) throw new FindSyntaxException("expected an expression after ','");
        if (tok.Kind == FTk.LParen)
        {
            p++;
            if (p < t.Count && t[p].Kind == FTk.RParen)
                throw new FindSyntaxException("invalid expression; empty parentheses are not allowed.");
            RequireTerm(t, p, "(");
            var inner = ParseList(t, ref p);
            if (p >= t.Count || t[p].Kind != FTk.RParen)
                throw new FindSyntaxException("invalid expression; I was expecting to find a ')' somewhere but did not see one.");
            p++;
            return inner;
        }
        if (tok.Kind == FTk.Leaf)
        {
            p++;
            return tok.Pred!;
        }
        throw new FindSyntaxException("invalid expression");
    }

    private static bool IsTermStart(FTk k) => k is FTk.Leaf or FTk.Not or FTk.LParen;

    // ───────────── leaf helpers ─────────────

    /// <summary>
    /// <c>-size [+-]N[bcwkMG]</c>: no suffix = 512-byte blocks; the size is rounded UP to the unit for every comparison.
    /// GNU errors: <c>invalid -size type `B'</c> for an unknown/extra suffix character, <c>invalid argument</c> for no digits.
    /// </summary>
    internal static bool TryParseSize(string expr, out char op, out long units, out long unitSize, out string? error)
    {
        op = '='; units = 0; unitSize = 512; error = null;
        int i = 0;
        if (i < expr.Length && (expr[i] == '+' || expr[i] == '-')) { op = expr[i]; i++; }
        int digitsStart = i;
        while (i < expr.Length && char.IsAsciiDigit(expr[i])) i++;
        if (i == digitsStart) { error = $"invalid argument `{expr}' to `-size'"; return false; }
        // No real file is larger than long.MaxValue, so an overflowing count simply saturates.
        if (!long.TryParse(expr.AsSpan(digitsStart, i - digitsStart), NumberStyles.None, CultureInfo.InvariantCulture, out units)) units = long.MaxValue;
        if (i < expr.Length && "bcwkMG".IndexOf(expr[i]) >= 0)
        {
            unitSize = expr[i] switch { 'c' => 1L, 'w' => 2L, 'k' => 1024L, 'M' => 1048576L, 'G' => 1073741824L, _ => 512L };
            i++;
        }
        if (i < expr.Length) { error = $"invalid -size type `{expr[i]}'"; return false; }
        return true;
    }

    internal static bool SizeMatch(FindCtx c, char op, long units, long unitSize)
    {
        long fileSize = c.IsDir ? 0L : c.Eff is FileInfo fi ? SafeLength(fi) : 0L;
        if (c.LinkLeaf) fileSize = c.Stat.Size;
        long fileUnits = fileSize == 0 ? 0 : 1 + ((fileSize - 1) / unitSize);
        return op switch
        {
            '+' => fileUnits > units,
            '-' => fileUnits < units,
            _ => fileUnits == units,
        };
    }

    private static long SafeLength(FileInfo fi) { try { return fi.Length; } catch { return 0; } }

    internal static bool EmptyMatch(FindCtx c)
    {
        if (c.IsDir)
        {
            try { return !((DirectoryInfo)c.Eff).EnumerateFileSystemInfos().Any(); }
            catch { return false; }
        }
        return c.Eff is FileInfo fi && SafeLength(fi) == 0;
    }

    internal static string FsTypeOf(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            return string.IsNullOrEmpty(root) ? "" : new DriveInfo(root).DriveFormat;
        }
        catch { return ""; }
    }

    // ── glob match (fnmatch semantics) ──

    internal static bool GlobMatch(string name, string pattern, bool ci) =>
        WildcardPattern.Get(pattern, ci ? WildcardOptions.IgnoreCase : WildcardOptions.None).IsMatch(name);

    // -path / -ipath / -lname: matched against the whole text; unlike -name a '*' may span '/'.
    internal static bool PathGlobMatch(string path, string pattern, bool ci) =>
        WildcardPattern.Get(pattern, ci ? WildcardOptions.IgnoreCase : WildcardOptions.None).IsMatch(path);
}
