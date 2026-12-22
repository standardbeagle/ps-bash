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
    /// and mv's guards and of chmod's <c>--preserve-root</c>. It works on the text alone and looks nothing up, so every system's
    /// spellings are tested on every system, and no test needs a command aimed at a real root.
    /// </summary>
    public static bool IsRootOperand(string typed, string fullPath, bool windows)
        => NamesRoot(typed, windows) || NamesRoot(fullPath, windows) || SamePath(fullPath, TestRoot, windows);

    /// <summary>Whether <paramref name="fullPath"/> is the home folder <paramref name="home"/>, by the text alone.</summary>
    public static bool IsHomeOperand(string fullPath, string? home, bool windows)
        => SamePath(fullPath, home, windows) || SamePath(fullPath, TestHome, windows);

    /// <summary>
    /// The home folders rm never removes: the one <c>~</c> names now (<paramref name="shellHome"/>, the shell's <c>$HOME</c>),
    /// the one the system calls the user's, and the account's own, which a HOME that names another folder does not change.
    /// </summary>
    public static IReadOnlyList<string?> ProtectedHomes(string? shellHome)
        => [Whole(shellHome), Whole(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            Whole(PsBash.Core.Platform.AccountNames.CurrentHomeFolder())];

    /// <summary>The folder in the spelling the guards compare, or null when it is no whole path and so names no one folder.</summary>
    private static string? Whole(string? folder)
    {
        if (string.IsNullOrEmpty(folder)) return null;
        try { folder = PsBash.Core.RuntimePath.Map(folder); }
        catch (PsBash.Core.NoTempFolderException) { return null; }   // /tmp/x where /tmp names nothing
        return Path.IsPathFullyQualified(folder) && TryFullPath(folder, out var full, out _) ? full : null;
    }

    /// <summary>
    /// What rm says instead of removing an operand it must never remove, or null when it may go on: GNU's refusal of a
    /// recursive removal of the root (unless <c>--no-preserve-root</c>), then ps-bash's own guard, which no option lifts:
    /// a root and the home folder are never removed. rm asks this before it does anything to the operand.
    /// </summary>
    public static string? Refusal(string typed, string fullPath, IReadOnlyList<string?> homes, bool recursive, RmRootPolicy policy, bool windows)
    {
        bool isRoot = IsRootOperand(typed, fullPath, windows);
        if (recursive && isRoot && policy != RmRootPolicy.None) return DangerousMessage(typed);
        return isRoot || homes.Any(home => IsHomeOperand(fullPath, home, windows)) || IsHomeOperand(fullPath, null, windows) ? $"rm: refusing to remove '{typed}': protected path" : null;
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

    /// <summary>
    /// Whether <paramref name="path"/> names a root once <c>.</c> and <c>..</c> are taken away. On Windows also the
    /// spellings only Windows knows: <c>\</c>, <c>/c</c>, <c>/mnt/c</c>, <c>C:</c>, <c>\\</c> and anything up to
    /// <c>\\srv\share</c>, and the volume names behind <c>\\?\</c>, <c>\\.\</c> and <c>\??\</c> (<c>C:</c>, <c>Volume{…}</c>,
    /// <c>UNC\srv\share</c>, <c>GLOBALROOT\Device\HarddiskVolume1</c>).
    /// </summary>
    private static bool NamesRoot(string path, bool windows)
    {
        if (path.Length == 0) return false;
        if (!windows) return path[0] == '/' && NothingLeft(path.Split('/'), 0, windows);
        if (PsBash.Core.WindowsPath.TryMapUnixDrivePath(path, out var drive)) path = drive;
        string p = path.Replace('/', '\\');
        foreach (var device in new[] { @"\\?\", @"\\.\", @"\??\" })
        {
            if (!p.StartsWith(device, StringComparison.Ordinal)) continue;
            var names = p[device.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            int volume = names.Length > 0 && names[0].ToUpperInvariant() is "UNC" or "GLOBALROOT" ? 3 : 1;
            // GLOBALROOT\Device\Harddisk0\Partition1 is a volume too, named by two parts.
            if (names.Length > 3 && names[2].StartsWith("Harddisk", StringComparison.OrdinalIgnoreCase)
                && names[3].StartsWith("Partition", StringComparison.OrdinalIgnoreCase) && names[2][8..].All(char.IsAsciiDigit)) volume = 4;
            return NothingLeft(names, volume, windows);
        }
        if (p.StartsWith(@"\\", StringComparison.Ordinal))
            return NothingLeft(p.Split('\\', StringSplitOptions.RemoveEmptyEntries), 2, windows);
        if (p[0] == '\\') return NothingLeft(p.Split('\\'), 0, windows);
        if (!HasDrive(p)) return false;
        return p.Length == 2 || p[2] == '\\' && NothingLeft(p[3..].Split('\\'), 0, windows);
    }

    private static bool HasDrive(string path) => path.Length >= 2 && path[1] == ':' && char.IsAsciiLetter(path[0]);

    /// <summary><c>C:</c>, <c>C:foo</c>: from that drive's current folder.</summary>
    private static bool IsDriveRelative(string path) => HasDrive(path) && (path.Length == 2 || path[2] is not ('/' or '\\'));

    /// <summary>No name is left after the first <paramref name="volume"/> parts. <c>..</c> of the root is the root, and
    /// Windows drops a part of only dots and blanks.</summary>
    private static bool NothingLeft(string[] parts, int volume, bool windows)
    {
        int depth = 0;
        for (int i = volume; i < parts.Length; i++)
        {
            if (parts[i] == "..") depth = Math.Max(0, depth - 1);
            else if (parts[i].Length > 0 && parts[i] != "." && !(windows && parts[i].Trim('.', ' ').Length == 0)) depth++;
        }
        return depth == 0;
    }

    /// <summary>The refusal of <c>--preserve-root=all</c> for a directory on another device.</summary>
    public static string DifferentDeviceMessage(string display) =>
        $"rm: skipping '{display}', since it's on a different device\nrm: and --preserve-root=all is in effect";

    /// <summary>
    /// GNU never removes <c>.</c> / <c>..</c> (or <c>dir/.</c>): the last path component decides. On Windows <c>C:</c>, <c>C:.</c>
    /// and <c>C:..</c> are that drive's current folder and its parent, and a name of only dots and blanks (<c>...</c>) is
    /// dropped, so it is the folder before it. <c>C:foo</c> is an ordinary name.
    /// </summary>
    public static bool IsDotOrDotDot(string typed, bool windows)
    {
        if (windows && IsDriveRelative(typed))
        {
            typed = typed[2..];
            if (typed.Length == 0) return true;
        }
        var trimmed = windows ? typed.TrimEnd('/', '\\') : typed.TrimEnd('/');
        var leaf = trimmed.Length == 0 ? "" : trimmed[((windows ? trimmed.LastIndexOfAny(['/', '\\']) : trimmed.LastIndexOf('/')) + 1)..];
        return leaf is "." or ".." || windows && leaf.Length > 0 && leaf.Trim('.', ' ').Length == 0;
    }

    /// <summary>
    /// The full path the guards are asked about. False, with the reason, when it cannot be told: the command must then refuse
    /// the operand, for nobody knows whether it is a root. It looks nothing up, so a file that does not exist has a full path
    /// and keeps its ordinary answer; so does an empty operand.
    /// </summary>
    public static bool TryFullPath(string path, out string fullPath, out string reason)
    {
        fullPath = path;
        reason = "";
        if (path.Length == 0) return true;
        try { fullPath = Path.GetFullPath(path); return true; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            reason = "its full path cannot be told: " + ex.Message;
            return false;
        }
    }

    /// <summary>What mv says instead of moving <paramref name="typed"/>, or null when it may go on. It asks before it touches
    /// anything: between two drives a move is a copy and then a removal, so <c>mv $dir\\ D:/x</c> with an empty dir would
    /// have emptied the drive.</summary>
    public static string? MoveRefusal(string typed, string fullPath, bool windows)
        => windows && IsDriveRelative(typed) && IsDotOrDotDot(typed, windows) ? $"mv: cannot move '{typed}': it is the drive's current folder or its parent"
            : IsRootOperand(typed, fullPath, windows) ? $"mv: cannot move '{typed}': it is the root of a file system" : null;
}
