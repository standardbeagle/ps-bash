using System.Linq;
using PsBash.Cmdlets.Args;

namespace PsBash.Cmdlets;

/// <summary>How hard <c>rm -r</c> protects the filesystem root (<c>--preserve-root[=all]</c> / <c>--no-preserve-root</c>).</summary>
internal enum RmRootPolicy
{
    /// <summary><c>--no-preserve-root</c>: GNU would remove <c>/</c>. ps-bash's own protected-path guard still refuses.</summary>
    None,

    /// <summary>The GNU default and <c>--preserve-root</c>: refuse a recursive removal of <c>/</c>.</summary>
    Root,

    /// <summary><c>--preserve-root=all</c>: also refuse a directory operand on another device than its parent.</summary>
    All,
}

/// <summary>
/// Pure resolution of rm's root-protection options, in command-line order (the last one wins), plus the
/// GNU wording. Oracle: coreutils 9.4 — a typed abbreviation of <c>--no-preserve-root</c> is refused
/// outright ("you may not abbreviate the --no-preserve-root option"), the argument of
/// <c>--preserve-root</c> must be exactly <c>all</c>.
/// </summary>
internal static class RmRootPolicyResolver
{
    public const string OptPreserveRoot = "preserve-root", OptNoPreserveRoot = "no-preserve-root";

    public static bool TryResolve(ParsedArgs parsed, out RmRootPolicy policy, out string? error)
    {
        policy = RmRootPolicy.Root;
        error = null;
        foreach (var t in parsed.Tokens)
        {
            if (t.Kind != ArgTokKind.Option) continue;
            if (t.OptId == OptNoPreserveRoot)
            {
                if (t.Raw != "--no-preserve-root")
                {
                    error = "rm: you may not abbreviate the --no-preserve-root option";
                    return false;
                }
                policy = RmRootPolicy.None;
            }
            else if (t.OptId == OptPreserveRoot)
            {
                if (t.Value is null) policy = RmRootPolicy.Root;
                else if (t.Value == "all") policy = RmRootPolicy.All;
                else
                {
                    error = $"rm: unrecognized --preserve-root argument: '{t.Value}'";
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>GNU's two-line refusal of a recursive removal of the root; <c>(same as '/')</c> is added
    /// when the operand was not literally <c>/</c> (<c>//</c>, <c>C:\</c>). A run of three or more
    /// slashes is just <c>/</c> to fts, so it prints as such.</summary>
    public static string DangerousMessage(string display, string cmd = "rm")
    {
        var shown = IsAllSlashes(display) && display.Length != 2 ? "/" : display;
        return $"{cmd}: it is dangerous to operate recursively on '{shown}'"
            + (shown == "/" ? "" : " (same as '/')")
            + $"\n{cmd}: use --no-preserve-root to override this failsafe";
    }

    /// <summary>An operand made only of slashes IS the root (POSIX: <c>//</c> too; on Windows the path APIs would
    /// read it as an unreachable UNC prefix, so it is decided from the text before any lookup).</summary>
    public static bool IsAllSlashes(string display) => display.Length > 0 && display.All(c => c == '/');

    /// <summary>
    /// Whether an operand is a filesystem root: <c>/</c>, a drive root <c>C:\</c>, a share root <c>\\srv\share</c>.
    /// <paramref name="typed"/> is the operand as written, <paramref name="fullPath"/> its full path (so <c>/usr/..</c> is
    /// already <c>/</c>), <paramref name="windows"/> which system's paths they are. The one root decision of rm's guards
    /// and of chmod's <c>--preserve-root</c>. It works on the text alone and looks nothing up, so every system's
    /// spellings are tested on every system, and no test needs a command aimed at a real root.
    /// </summary>
    public static bool IsRootOperand(string typed, string fullPath, bool windows)
        => IsAllSlashes(typed) || IsRootText(fullPath, windows) || SamePath(fullPath, TestRoot, windows);

    /// <summary>Whether <paramref name="fullPath"/> is the home folder <paramref name="home"/>, by the text alone.</summary>
    public static bool IsHomeOperand(string fullPath, string? home, bool windows)
        => SamePath(fullPath, home, windows) || SamePath(fullPath, TestHome, windows);

    /// <summary>
    /// What rm says instead of removing an operand it must never remove, or null when it may go on: GNU's refusal of a
    /// recursive removal of the root (unless <c>--no-preserve-root</c>), then ps-bash's own guard, which no option lifts:
    /// a root and the home folder are never removed. rm asks this before it does anything to the operand.
    /// </summary>
    public static string? Refusal(string typed, string fullPath, string? home, bool recursive, RmRootPolicy policy, bool windows)
    {
        bool isRoot = IsRootOperand(typed, fullPath, windows);
        if (recursive && isRoot && policy != RmRootPolicy.None) return DangerousMessage(typed);
        return isRoot || IsHomeOperand(fullPath, home, windows) ? $"rm: refusing to remove '{typed}': protected path" : null;
    }

    /// <summary>
    /// Tests only: one more folder that counts as a root (<see cref="TestRoot"/>) or as the home folder
    /// (<see cref="TestHome"/>), so that rm itself can be run against its guard on a private temp folder. They only ADD a
    /// protected folder: the real root and home stay protected whatever they hold. Nothing in the product sets them, and
    /// no script, variable, environment or setting can.
    /// </summary>
    internal static string? TestRoot { get; set; }

    /// <inheritdoc cref="TestRoot"/>
    internal static string? TestHome { get; set; }

    private static bool SamePath(string fullPath, string? other, bool windows)
    {
        if (string.IsNullOrEmpty(other)) return false;
        var trimmed = TrimSeparators(other, windows);
        return trimmed.Length > 0 && string.Equals(TrimSeparators(fullPath, windows), trimmed, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimSeparators(string path, bool windows) => windows ? path.TrimEnd('\\', '/') : path.TrimEnd('/');

    private static bool IsRootText(string fullPath, bool windows)
    {
        int root = windows ? WindowsRootLength(fullPath) : fullPath.StartsWith('/') ? 1 : 0;
        return root > 0 && TrimSeparators(fullPath, windows).Length <= TrimSeparators(fullPath[..root], windows).Length;
    }

    /// <summary>The length of a Windows path's root, as <see cref="Path.GetPathRoot(string)"/> gives it there: <c>C:\</c>,
    /// <c>C:</c>, <c>\</c>, <c>\\srv\share</c>, each also behind <c>\\?\</c> or <c>\\.\</c>.</summary>
    private static int WindowsRootLength(string path)
    {
        static bool Sep(char c) => c is '\\' or '/';
        int Drive(int at) => path.Length > at + 1 && char.IsAsciiLetter(path[at]) && path[at + 1] == ':'
            ? at + (path.Length > at + 2 && Sep(path[at + 2]) ? 3 : 2) : 0;
        int NextSeparator(int at) { while (at < path.Length && !Sep(path[at])) at++; return at; }
        // server and share: two names
        int Share(int at) { int server = NextSeparator(at); return server >= path.Length ? path.Length : NextSeparator(server + 1); }

        if (path.Length == 0) return 0;
        if (!Sep(path[0])) return Drive(0);
        if (path.Length == 1 || !Sep(path[1])) return 1;
        if (path.Length >= 4 && (path[2] == '?' || path[2] == '.') && Sep(path[3]))
        {
            if (path.Length >= 8 && path.AsSpan(4, 3).Equals("UNC", StringComparison.OrdinalIgnoreCase) && Sep(path[7])) return Share(8);
            return Drive(4) is > 0 and var drive ? drive : Math.Min(path.Length, NextSeparator(4) + 1);
        }
        return Share(2);
    }

    /// <summary>The refusal of <c>--preserve-root=all</c> for a directory on another device.</summary>
    public static string DifferentDeviceMessage(string display) =>
        $"rm: skipping '{display}', since it's on a different device\nrm: and --preserve-root=all is in effect";

    /// <summary>GNU never removes <c>.</c> / <c>..</c> (or <c>dir/.</c>): the last path component decides.</summary>
    public static bool IsDotOrDotDot(string typed)
    {
        var trimmed = typed.TrimEnd('/', '\\');
        var leaf = trimmed.Length == 0 ? "" : trimmed[(trimmed.LastIndexOfAny(new[] { '/', '\\' }) + 1)..];
        return leaf is "." or "..";
    }
}
