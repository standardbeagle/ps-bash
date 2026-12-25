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
/// <para>
/// The second reason: PowerShell reads a leading <c>~</c> as the home directory and text before a <c>:</c> as a drive or a
/// provider (<c>Temp:x</c>, <c>Env:PATH</c>, <c>FileSystem::x</c>). In bash the SHELL expands <c>~</c>, and only an unquoted
/// one; a command gets either the directory or a file name that has a <c>~</c> in it. So in a runspace that runs transpiled
/// bash (<see cref="FileSystemHelpers.OperandsShellExpanded(SessionState)"/>, the switch that also stops a command from
/// expanding <c>*</c> a second time) such an operand is a file name and nothing else: <c>rm '~/x'</c> is never the
/// home directory's x. The same code points carry the characters through. A command called directly from PowerShell has no
/// shell in front of it, and keeps PowerShell's reading.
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
    {
        var paths = session.Path;
        if (OwnStart(session, psPath, out var rest) is { } start) psPath = rest.Length == 0 ? start : Path.Join(start, rest);
        string misread = Misread(session, psPath);
        if (misread.Length == 0) return paths.GetUnresolvedProviderPathFromPSPath(psPath);
        var tokens = new char[misread.Length];
        string carried = psPath;
        for (int i = 0; i < misread.Length; i++)
        {
            tokens[i] = TokenFor(paths, carried);
            carried = carried.Replace(misread[i], tokens[i]);
        }
        string resolved = paths.GetUnresolvedProviderPathFromPSPath(carried);
        for (int i = 0; i < misread.Length; i++) resolved = resolved.Replace(tokens[i], misread[i]);
        return resolved;
    }

    /// <summary>
    /// The folder <paramref name="psPath"/> starts in where the provider would start it in another one: a relative name
    /// while the location is behind the session's folder, and <c>~</c> when the home folder's own name holds a <c>\</c>
    /// (the provider folds it). <paramref name="rest"/> is the name from there. Null: the provider's answer is right.
    /// </summary>
    private static string? OwnStart(SessionState session, string psPath, out string rest)
    {
        rest = psPath;
        if (System.OperatingSystem.IsWindows() || psPath.Length == 0 || psPath[0] == '/') return null;
        bool home = psPath == "~" || psPath.StartsWith("~/", System.StringComparison.Ordinal);
        int colon = psPath.IndexOf(':');
        bool drive = colon >= 0 && !(psPath.IndexOf('/') is >= 0 and var slash && slash < colon);
        // In transpiled bash `~/x` and `a:b` are relative names as well (NamesHome, NamesDrive).
        if (!home && !drive || FileSystemHelpers.OperandsShellExpanded(session)) return SessionDirectory.Ahead(session);
        if (!home || HomeAside(session) is not { } folder) return null;
        rest = psPath.Length > 2 ? psPath[2..] : "";
        return folder;
    }

    /// <summary>The home folder when its own name holds a <c>\</c>, so that <c>Set-Location</c> would go to another one; else null.</summary>
    internal static string? HomeAside(SessionState session)
        => session.Provider.GetOne("FileSystem").Home is { } home && HoldsBackslash(home) ? home : null;

    /// <summary>The characters of <paramref name="path"/> the provider would take for something other than a character of a
    /// file name.</summary>
    private static string Misread(SessionState session, string path)
    {
        bool home = NamesHome(path), drive = NamesDrive(path, System.OperatingSystem.IsWindows());
        if ((home || drive) && !FileSystemHelpers.OperandsShellExpanded(session)) home = drive = false;
        return (HoldsBackslash(path) ? "\\" : "") + (home ? "~" : "") + (drive ? ":" : "");
    }

    private static bool NamesHome(string path) => path.StartsWith('~');

    /// <summary>
    /// A <c>:</c> PowerShell reads as the end of a drive or provider name. On Windows a drive letter is one in bash there
    /// too (<c>C:/x</c>, <c>C:\x</c>), and a path that begins with two separators (<c>\\?\C:\x</c>) holds no drive name.
    /// </summary>
    internal static bool NamesDrive(string path, bool windows)
    {
        int colon = path.IndexOf(':');
        if (colon < 0) return false;
        if (!windows) return true;
        if (colon == 1 && char.IsAsciiLetter(path[0])) return false;
        return !(path.Length > 1 && path[0] is '/' or '\\' && path[1] is '/' or '\\');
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
    /// True when PowerShell's provider would misread <paramref name="path"/>: off Windows, a string holding <c>\</c>; in
    /// transpiled bash, a leading <c>~</c> or a drive name; or a name it would look up in another folder
    /// (<see cref="OwnStart"/>). The module's provider cmdlets (<c>Get-Item</c>, <c>Test-Path</c>) take another route for
    /// such a name.
    /// </summary>
    public static bool Misreads(SessionState session, object? path)
        => path is string s && (Misread(session, s).Length > 0 || OwnStart(session, s, out _) is not null);

    /// <summary>True for a path holding a <c>\</c> off Windows: PowerShell's location cannot enter such a folder.</summary>
    public static bool FoldsBackslash(string? path) => path is not null && HoldsBackslash(path);

    /// <summary>
    /// The item <paramref name="path"/> names, as <c>Get-Item -LiteralPath -Force</c> returns it, for a name the
    /// provider would misread (<see cref="Misreads"/>). Throws <see cref="FileNotFoundException"/> when nothing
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

    /// <summary>
    /// On Windows a <c>:</c> after the drive opens a hidden stream of the file before it: <c>echo x &gt; 'Temp:x'</c> made an empty
    /// file <c>Temp</c>, whose text no <c>ls</c> or <c>cat Temp</c> shows, and status 0. <c>\\?\C:\x</c> has its drive after the prefix.
    /// </summary>
    internal static bool NamesStream(string path, bool windows)
    {
        if (!windows) return false;
        int start = path.StartsWith(@"\\?\", System.StringComparison.Ordinal) || path.StartsWith("//?/", System.StringComparison.Ordinal) ? 4 : 0;
        if (path.Length > start + 1 && path[start + 1] == ':' && char.IsAsciiLetter(path[start])) start += 2;
        return path.IndexOf(':', start) >= 0;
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
