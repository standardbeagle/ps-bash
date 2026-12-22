using System.Collections.Generic;
using System.IO;
using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// THE calls into PowerShell's provider-path resolution (<c>GetUnresolvedProviderPathFromPSPath</c>,
/// <c>GetResolvedProviderPathFromPSPath</c>). Nothing else in the cmdlets or the module calls those APIs
/// (guard <c>ProviderPathChokePointGuardTests</c>); a file operand goes through
/// <see cref="FileSystemHelpers.ProviderPath"/>, which calls <see cref="Unresolved"/>.
/// <para>
/// Why one place: off Windows a <c>\</c> is an ordinary file-name character (docs/specs/paths.md), but PowerShell's
/// FileSystem provider folds every <c>\</c> to <c>/</c> on every OS. A file literally named <c>back\nslash</c> was
/// resolved as <c>back/nslash</c>, so no cmdlet could read, stat, copy or remove it. Off Windows the backslashes ride
/// through the provider as a code point the path does not contain and come back unchanged; everything else the
/// provider does (the current location, a PSDrive root, <c>..</c>, <c>~</c>, an unknown drive's throw) is kept.
/// On Windows <c>\</c> IS a separator and the provider's own answer is returned untouched.
/// </para>
/// </summary>
internal static class ProviderPaths
{
    /// <summary>
    /// <c>GetUnresolvedProviderPathFromPSPath</c> that keeps a file name's <c>\</c> off Windows and starts a relative name in
    /// the session's folder where the location could not follow <c>cd</c> (<see cref="SessionDirectory.Ahead"/>). Throws
    /// what the provider throws (<see cref="DriveNotFoundException"/> for an unknown drive, ...).
    /// </summary>
    public static string Unresolved(SessionState session, string psPath)
        => Unresolved(session.Path, OwnStart(session, psPath, out var rest) is { } start ? rest.Length == 0 ? start : Path.Join(start, rest) : psPath);

    /// <summary>
    /// The folder <paramref name="psPath"/> starts in where the provider would start it in another one: a relative name
    /// while the location is behind the session's folder, and <c>~</c> when the home folder's own name holds a <c>\</c>
    /// (the provider folds it). <paramref name="rest"/> is the name from there. Null: the provider's answer is right.
    /// </summary>
    private static string? OwnStart(SessionState session, string psPath, out string rest)
    {
        rest = psPath;
        if (System.OperatingSystem.IsWindows()) return null;
        if (IsRelative(psPath)) return SessionDirectory.Ahead(session);
        if (!IsHome(psPath) || session.Provider.GetOne("FileSystem").Home is not { } home || !HoldsBackslash(home)) return null;
        rest = psPath.Length > 2 ? psPath[2..] : "";
        return home;
    }

    private static bool IsHome(string psPath) => psPath == "~" || psPath.StartsWith("~/", System.StringComparison.Ordinal);

    /// <summary>A name the provider resolves from the current location: not rooted, not <c>~</c>, not on a named drive or provider.</summary>
    private static bool IsRelative(string psPath)
    {
        if (psPath.Length == 0 || psPath[0] == '/' || IsHome(psPath)) return false;
        int colon = psPath.IndexOf(':');
        return colon < 0 || psPath.IndexOf('/') is >= 0 and var slash && slash < colon;
    }

    private static string Unresolved(PathIntrinsics paths, string psPath)
    {
        if (!HoldsBackslash(psPath)) return paths.GetUnresolvedProviderPathFromPSPath(psPath);
        char token = TokenFor(paths, psPath);
        return paths.GetUnresolvedProviderPathFromPSPath(psPath.Replace('\\', token)).Replace(token, '\\');
    }

    /// <summary>
    /// <c>GetResolvedProviderPathFromPSPath</c>: the existing paths a PowerShell wildcard <paramref name="pattern"/>
    /// matches (a direct PowerShell call; transpiled bash expands its own globs through <c>BashGlob</c>). Off Windows a
    /// <c>\</c> in the pattern is a literal character, and the provider would fold it in the pattern and in every name
    /// it lists, so such a pattern is matched here: its full path from <see cref="Unresolved"/>, then one component at a
    /// time against the directory listing, with <see cref="WildcardPattern"/> (where <c>\</c> is an ordinary
    /// character) and the provider's rule that a wildcard does not match a dot file. Throws what the provider throws
    /// when nothing matches (<see cref="ItemNotFoundException"/>).
    /// </summary>
    public static List<string> Resolved(SessionState session, string pattern)
    {
        var paths = session.Path;
        var matches = new List<string>();
        // The folder's own name is no pattern: `cd 'a\b[1]'` and `*` list that folder.
        var folder = OwnStart(session, pattern, out _);
        if (folder is null && !HoldsBackslash(pattern))
        {
            foreach (var p in paths.GetResolvedProviderPathFromPSPath(pattern, out _)) matches.Add(p);
            return matches;
        }
        string whole = Unresolved(session, pattern);
        string start = folder ?? "/";
        // `../*` starts above the folder.
        while (start != "/" && whole != start && !whole.StartsWith(start + "/", System.StringComparison.Ordinal))
            start = Path.GetDirectoryName(start) ?? "/";
        var comps = whole[start.Length..].Split('/', System.StringSplitOptions.RemoveEmptyEntries);
        var frontier = new List<string> { start };
        for (int i = 0; i < comps.Length && frontier.Count > 0; i++)
        {
            bool last = i == comps.Length - 1;
            string comp = comps[i];
            var next = new List<string>();
            foreach (var dir in frontier)
            {
                if (!WildcardPattern.ContainsWildcardCharacters(comp))
                {
                    string full = Path.Join(dir, comp);
                    if (Directory.Exists(full) || (last && (File.Exists(full) || new FileInfo(full).LinkTarget is not null)))
                        next.Add(full);
                    continue;
                }
                var match = WildcardPattern.Get(comp, WildcardOptions.None);
                IEnumerable<string> entries;
                try { entries = last ? Directory.EnumerateFileSystemEntries(dir) : Directory.EnumerateDirectories(dir); }
                catch (System.Exception e) when (e is IOException or System.UnauthorizedAccessException) { continue; }
                var found = new List<string>();
                foreach (var entry in entries)
                {
                    string name = Path.GetFileName(entry);
                    if (name.StartsWith('.') && !comp.StartsWith('.')) continue;
                    if (match.IsMatch(name)) found.Add(entry);
                }
                found.Sort(System.StringComparer.Ordinal);
                next.AddRange(found);
            }
            frontier = next;
        }
        if (frontier.Count == 0) throw new ItemNotFoundException(pattern);
        return frontier;
    }

    /// <summary>
    /// True when PowerShell's provider would misread <paramref name="path"/>: off Windows, a string holding <c>\</c>.
    /// The module's provider cmdlets (<c>Get-Item</c>, <c>Test-Path</c>) take another route for such a name.
    /// </summary>
    public static bool FoldsBackslash(object? path) => path is string s && HoldsBackslash(s);

    /// <summary><see cref="FoldsBackslash(object?)"/>, or a name a provider cmdlet would look up in another folder
    /// (<see cref="OwnStart"/>).</summary>
    public static bool Misreads(SessionState session, object? path)
        => path is string s && (HoldsBackslash(s) || OwnStart(session, s, out _) is not null);

    /// <summary>
    /// The item <paramref name="path"/> names, as <c>Get-Item -LiteralPath -Force</c> returns it, for a name the
    /// provider would misread (<see cref="FoldsBackslash"/>). Throws <see cref="FileNotFoundException"/> when nothing
    /// is there.
    /// </summary>
    public static FileSystemInfo LiteralItem(SessionState session, string path)
    {
        string full = Unresolved(session, path);
        if (Directory.Exists(full)) return new DirectoryInfo(full);
        var file = new FileInfo(full);
        if (file.Exists || file.LinkTarget is not null) return file;
        throw new FileNotFoundException("No such file or directory", path);
    }

    private static bool HoldsBackslash(string path) =>
        !System.OperatingSystem.IsWindows() && path.IndexOf('\\') >= 0;

    /// <summary>A private-use code point that neither the path nor the current location holds, so the round trip
    /// through the provider can only turn back what was a <c>\</c>.</summary>
    private static char TokenFor(PathIntrinsics paths, string psPath)
    {
        string cwd = string.Empty;
        try { cwd = paths.CurrentFileSystemLocation.ProviderPath; } catch (System.Exception) { /* no filesystem location */ }
        for (char c = ''; c < ''; c++)
            if (psPath.IndexOf(c) < 0 && cwd.IndexOf(c) < 0) return c;
        return '';
    }
}
