using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

// Operands: which files a typed name means, how it is shown, which names cannot be written.
internal static partial class FileSystemHelpers
{
    /// <summary>
    /// Replicates the psm1 <c>Resolve-BashGlob</c> contract for a single
    /// operand: literal paths fall through unchanged so the caller can emit a
    /// bash-style "no such file" error on a missing target; wildcard paths
    /// (<c>*</c> / <c>?</c> / a <c>[..]</c> character class) expand via
    /// <see cref="System.Management.Automation.PathIntrinsics.GetResolvedProviderPathFromPSPath(string, out ProviderInfo)"/>
    /// and fall through as literal if nothing matches. Same slice
    /// <see cref="InvokeBashCatCommand"/> and the ChecksumEngine use.
    /// </summary>
    /// <summary>
    /// <c>GetUnresolvedProviderPathFromPSPath</c> for a file operand, minus its one throw that is not
    /// a path error: a drive PowerShell does not know (<c>Q:\x</c>, or <c>/q/x</c> mapped under
    /// <c>PSBASH_UNIX_PATHS</c>) raised <c>DriveNotFoundException</c> ("Cannot find drive") out of the
    /// cmdlet — outside its per-file error handling, so <c>cat /x</c> printed PowerShell's text and
    /// exited 0. On Windows such a path is returned as typed; the file access that follows then fails with the
    /// ordinary not-found error every cmdlet already reports bash-style (status 1).
    /// </summary>
    public static string ProviderPath(PSCmdlet cmdlet, string psPath)
    {
        // An EMPTY operand names no file. PowerShell resolves "" to the CURRENT DIRECTORY, so
        // `rm -rf "$unset"` deleted everything in the cwd (bash: nothing — `rm: cannot remove ''`,
        // silent under -f) and `touch ''` hit the directory. Keep it empty: the access that follows
        // fails "No such file or directory" like any missing operand. Checked BEFORE the mapping below
        // so no path policy can ever turn "" into a real path.
        if (string.IsNullOrEmpty(psPath)) return string.Empty;
        // A device name is not a path (DevicePath): it is returned as written, never resolved against the current
        // drive - `/dev/stdout` became `C:\dev\stdout`, or `<root>\dev\stdout` on a PSDrive, a file to create.
        if (DevicePath.IsDevice(psPath)) return psPath;
        // The runtime path policy (RuntimePath.Map: /tmp → the caller's temporary folder, unix drive paths) — this is
        // the chokepoint most cmdlets resolve operands through, so an expanded `$d/f` (d=/tmp) reaches
        // the same file the emitter's literal /tmp rewrite does. Idempotent on an already-mapped path.
        string typed = psPath;
        psPath = NormalizeOperandPath(psPath);
        string resolved;
        try { resolved = ProviderPaths.Unresolved(cmdlet.SessionState, psPath); }
        catch (System.Management.Automation.DriveNotFoundException) when (OperatingSystem.IsWindows()) { resolved = psPath; }
        // Off Windows `a:b` is an ordinary name in the session's folder; as typed, .NET looks it up in the process's.
        catch (System.Management.Automation.DriveNotFoundException) { resolved = SessionDirectory.FullPath(cmdlet.SessionState, psPath); }
        catch (ArgumentException) when (ClimbsPastRoot(cmdlet, psPath) is { } clamped)
        {
            // POSIX: `..` of the root is the root, so `/../../etc/x` is /etc/x and `../../../..` from any
            // directory ends at `/` (C:\ on Windows). PowerShell refuses such a path ("referred to an item that
            // was outside the base"), which escaped the cmdlet's per-file handling: `chmod 644 /../x` printed
            // PowerShell's text and exited 0. .NET's GetFullPath clamps at the root like the kernel.
            resolved = clamped;
        }
        // A diagnostic names the operand as typed (OperandDisplay). Without this, a message about an operand under the
        // working directory fell to OperandDisplay's cwd-stripping guess: `cat "$PWD/x"` and `cat ./x` both said
        // `cat: x: ...` where GNU says `cat: /full/x` and `cat: ./x`.
        OperandDisplay.Remember(cmdlet, resolved, typed);
        return resolved;
    }

    /// <summary>
    /// A filesystem path that climbs above its root (<c>/..</c>, <c>../../..</c> past <c>/</c>), resolved with the
    /// root as its own parent; null when <paramref name="psPath"/> does not climb past the root, the current location
    /// is not a filesystem one, or the path is not a filesystem path (then the original refusal stands).
    /// </summary>
    internal static string? ClimbsPastRoot(PSCmdlet cmdlet, string psPath)
    {
        if (!psPath.Contains("..", StringComparison.Ordinal)) return null;
        string cwd;
        try
        {
            var loc = cmdlet.SessionState.Path.CurrentLocation;
            if (loc.Provider.Name != "FileSystem") return null;
            cwd = SessionDirectory.Ahead(cmdlet.SessionState) ?? loc.ProviderPath;
        }
        catch { return null; }
        // A PowerShell drive-qualified path other than a Windows drive letter (`HKLM:\..`) is not ours to clamp; in
        // transpiled bash it is no such path (ProviderPaths) but a name with a colon in it.
        int colon = psPath.IndexOf(':');
        if (colon >= 0 && !(colon == 1 && OperatingSystem.IsWindows()) && !OperandsShellExpanded(cmdlet)) return null;
        try { return System.IO.Path.GetFullPath(psPath, cwd); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
    }

    /// <summary>
    /// True when the cmdlet runs in a runspace that executes TRANSPILED bash (the ps-bash host sets
    /// <c>$global:__BashOperandsExpanded</c>, as does a background job's runspace). There the shell has already
    /// expanded every unquoted pattern, so an operand that still holds <c>*</c> / <c>?</c> / <c>[</c> was quoted or
    /// escaped and names a file literally: <c>head 'two-*'</c> is "cannot open 'two-*'", never <c>two-bar</c>.
    /// A direct PowerShell call (<c>Invoke-BashHead *.txt</c>) has no shell in front of it, so the cmdlet keeps
    /// globbing its operands there.
    /// </summary>
    public static bool OperandsShellExpanded(PSCmdlet cmdlet)
    {
        try { return OperandsShellExpanded(cmdlet.SessionState); }
        catch (InvalidOperationException) { return false; }   // not running in a session (unit-constructed cmdlet)
    }

    /// <summary><see cref="OperandsShellExpanded(PSCmdlet)"/> for a caller that has only the session: the module's helpers,
    /// and <see cref="ProviderPaths"/>, for which the shell has expanded <c>~</c> as well.</summary>
    public static bool OperandsShellExpanded(SessionState session) =>
        LanguagePrimitives.IsTrue(session.PSVariable.GetValue("global:__BashOperandsExpanded"));

    /// <summary>
    /// Whether a file operand is a pattern the CMDLET must expand: it holds <c>*</c> or <c>?</c> and no shell
    /// expanded it first (<see cref="OperandsShellExpanded"/>). The per-cmdlet glob slices route through this.
    /// </summary>
    public static bool IsCmdletGlobOperand(PSCmdlet cmdlet, string path) =>
        (path.IndexOf('*') >= 0 || path.IndexOf('?') >= 0) && !BashGlobText.BeginsNameWithBackslash(path) && !OperandsShellExpanded(cmdlet);

    public static IEnumerable<string> ResolveOperandPaths(PSCmdlet cmdlet, string raw, bool expandWildcards = true)
    {
        string typed = raw;
        raw = NormalizeOperandPath(raw);
        expandWildcards = expandWildcards && !BashGlobText.BeginsNameWithBackslash(typed) && !OperandsShellExpanded(cmdlet);
        // *, ?, or a [..] character class → wildcard. A lone unmatched '[' matches
        // nothing and falls through to literal passthrough (bash-literal semantics).
        if (!expandWildcards || (raw.IndexOf('*') < 0 && raw.IndexOf('?') < 0 && raw.IndexOf('[') < 0))
        {
            string resolved = FileSystemHelpers.ProviderPath(cmdlet, raw);
            OperandDisplay.Remember(cmdlet, resolved, typed);
            yield return resolved;
            yield break;
        }

        // The shell has already expanded an unquoted pattern, so what arrives here is a NAME: a file
        // that literally exists under this spelling (`a[1]`, whose class form would match `a1`) is
        // that file, never a pattern.
        string literal = FileSystemHelpers.ProviderPath(cmdlet, raw);
        if (File.Exists(literal) || Directory.Exists(literal))
        {
            OperandDisplay.Remember(cmdlet, literal, typed);
            yield return literal;
            yield break;
        }

        var matched = new List<string>();
        try
        {
            matched.AddRange(ProviderPaths.Resolved(cmdlet.SessionState, raw));
        }
        catch
        {
            // No matches — fall through to literal passthrough.
        }

        if (matched.Count == 0)
        {
            OperandDisplay.Remember(cmdlet, raw, typed);
            yield return raw;
        }
        else
        {
            foreach (var m in matched) yield return m;
        }
    }

    /// <summary>
    /// A resolved operand: <see cref="Path"/> is what the cmdlet touches (absolute, provider-resolved),
    /// <see cref="Display"/> is what a diagnostic must show — the operand AS TYPED, because GNU
    /// quotes the argv element (<c>rm: cannot remove 'nosuch'</c>), never the resolved full path.
    /// </summary>
    public readonly record struct OperandPath(string Path, string Display)
    {
        /// <summary>
        /// Make this operand the name <see cref="OperandDisplay"/> shows for <see cref="Path"/> in a message
        /// built from the path. Call it as each operand's turn comes when the operands were resolved AHEAD of
        /// use: two operands naming one file (<c>wc ./f f</c>) share a Path, and the table holds the latest
        /// spelling, so without a claim every message about the first said <c>f</c>. Output a cmdlet builds
        /// itself (a header, wc's name column) uses <see cref="Display"/> directly.
        /// </summary>
        public void Claim(PSCmdlet cmdlet)
        {
            if (Path != "-") OperandDisplay.Remember(cmdlet, Path, Display);
        }
    }

    /// <summary>
    /// The file operands of a reader that takes <c>-</c> as the pipeline (head, tail, wc), in argv order:
    /// <c>-</c> stays <c>-</c>, everything else is <see cref="ResolveOperands"/>. The one resolver for them
    /// (each kept a private copy that answered with bare paths, so a name had to be guessed back from the path).
    /// </summary>
    public static IEnumerable<OperandPath> ResolveReaderOperands(PSCmdlet cmdlet, IEnumerable<string> raws)
    {
        foreach (var raw in raws)
        {
            if (raw == "-") { yield return new OperandPath("-", "-"); continue; }
            foreach (var op in ResolveOperands(cmdlet, raw)) yield return op;
        }
    }

    /// <summary>
    /// <see cref="ResolveReaderOperands"/> for a cmdlet that needs only the paths: LAZY, each operand
    /// <see cref="OperandPath.Claim"/>ed as it is yielded, so a diagnostic about it names it as typed.
    /// Enumerate it once, processing each path before taking the next (never <c>ToList()</c> it - use
    /// <see cref="ResolveReaderOperands"/> and claim at each turn instead).
    /// </summary>
    public static IEnumerable<string> ClaimedReaderPaths(PSCmdlet cmdlet, IEnumerable<string> raws)
    {
        foreach (var op in ResolveReaderOperands(cmdlet, raws))
        {
            op.Claim(cmdlet);
            yield return op.Path;
        }
    }

    /// <summary>
    /// <see cref="ResolveOperandPaths"/> plus the name to print for each result. A literal operand
    /// (or a wildcard that matched nothing) displays exactly as typed; a wildcard match displays as
    /// the shell would have expanded it — relative to the working directory for a relative pattern,
    /// full path for an absolute one — with forward slashes.
    /// </summary>
    public static IEnumerable<OperandPath> ResolveOperands(PSCmdlet cmdlet, string raw, bool expandWildcards = true)
    {
        expandWildcards = expandWildcards && !BashGlobText.BeginsNameWithBackslash(raw) && !OperandsShellExpanded(cmdlet);
        bool wildcard = expandWildcards && (raw.IndexOf('*') >= 0 || raw.IndexOf('?') >= 0 || raw.IndexOf('[') >= 0);
        var paths = new List<string>(ResolveOperandPaths(cmdlet, raw, expandWildcards));
        string? cwd = null;
        try { cwd = SessionDirectory.StartOf(cmdlet.SessionState); } catch { /* non-filesystem location */ }

        foreach (var p in paths)
        {
            // Literal operand, or a wildcard nothing matched (ResolveOperandPaths passes it through
            // normalized, not resolved): show what was typed.
            if (!wildcard || !System.IO.Path.IsPathRooted(p))
            {
                yield return new OperandPath(p, raw);
                continue;
            }

            string display = p;
            if (!System.IO.Path.IsPathRooted(raw) && cwd is not null)
            {
                try { display = System.IO.Path.GetRelativePath(cwd, p); } catch { display = p; }
            }
            yield return new OperandPath(p, BashPath.ToShell(display));
        }
    }

    /// <summary>
    /// The diagnostic name of <paramref name="src"/> landing inside the directory operand
    /// <paramref name="destDisplay"/>: GNU joins the destination AS TYPED with the source's basename
    /// (<c>cp f dir/</c> reports <c>'dir/f'</c>, <c>cp f .</c> reports <c>'./f'</c>).
    /// </summary>
    public static string JoinDisplay(string destDisplay, string srcDisplay) =>
        AppendDisplay(destDisplay, System.IO.Path.GetFileName(srcDisplay.TrimEnd('/', '\\')));

    /// <summary>
    /// <paramref name="relative"/> below the directory operand <paramref name="dirDisplay"/> as typed
    /// (<c>rm -rv d</c> reports <c>'d/sub/f'</c>): one slash between, forward slashes throughout.
    /// </summary>
    public static string AppendDisplay(string dirDisplay, string relative)
    {
        var dir = dirDisplay.Length > 1 ? dirDisplay.TrimEnd('/', '\\') : dirDisplay;
        relative = BashPath.ToShell(relative);
        return dir.EndsWith('/') ? dir + relative : dir + "/" + relative;
    }

    /// <summary>
    /// Map a raw file operand to a native Windows path before it reaches the
    /// PowerShell path provider, via the shared <see cref="WindowsPath"/> mapper.
    /// On Windows this rewrites unix-style drive paths (<c>/c/..</c>, <c>/mnt/c/..</c>)
    /// and canonicalizes native drive variants (<c>c:/..</c>) so a user (or LLM)
    /// who types a unix-shaped path gets the file they meant instead of a
    /// "No such file or directory" resolved against <c>C:\c\..</c>. No-op on
    /// non-Windows, where <c>/c/..</c> and <c>/mnt/c/..</c> may be real paths.
    /// This is the runtime safety net for the direct/interactive case; the
    /// transpiler handles the wrapper case (PSBASH_UNIX_PATHS) ahead of time.
    /// Both paths share the SAME <see cref="WindowsPath"/> rules.
    /// </summary>
    public static string NormalizeOperandPath(string raw)
        => RuntimePath.Map(raw);

    /// <summary>
    /// The directory that holds the entry <paramref name="path"/> names: trailing separators are not a path component
    /// (<c>two/</c> names <c>two</c>, whose parent is <c>.</c>), so they are dropped first, a root kept as it is.
    /// <see cref="Path.GetDirectoryName(string)"/> of <c>C:\x\two\</c> is <c>C:\x\two</c> itself. REGRESSION:
    /// <c>mkdir two/</c> failed "No such file or directory" because that "parent" did not exist yet.
    /// </summary>
    public static string? ParentDirectory(string path) => Path.GetDirectoryName(WithoutTrailingSeparators(path));

    /// <summary><paramref name="path"/> without its trailing separators (a root is kept as it is).</summary>
    private static string WithoutTrailingSeparators(string path)
    {
        string trimmed = Path.TrimEndingDirectorySeparator(path);
        while (trimmed.Length < path.Length && trimmed.Length > 0)
        {
            path = trimmed;
            trimmed = Path.TrimEndingDirectorySeparator(path);
        }
        return path;
    }

    /// <summary>How a command is about to use a name, for <see cref="SlashedNameErrno"/>: the system call decides the errno.</summary>
    public enum NameUse
    {
        /// <summary>stat(2): cp, mv and install look the destination up first; touch stamps it.</summary>
        Stat,
        /// <summary>open(2) with O_CREAT for writing: a redirect, tee, <c>sort -o</c>, uniq's OUTPUT.</summary>
        OpenForWrite,
        /// <summary>link(2) / symlink(2): ln.</summary>
        Link,
    }

    /// <summary>EINVAL's text, with the reason: no bash message would explain it.</summary>
    internal const string ColonInName = "Invalid argument (a file name cannot hold ':' on Windows)";

    /// <summary>ENOENT's text, as <see cref="SlashedNameErrno"/> returns it.</summary>
    public const string NoSuchFileOrDirectory = "No such file or directory";

    /// <summary>
    /// POSIX path resolution: a name that ends in <c>/</c> must resolve to a DIRECTORY. The errno text the system call of
    /// <paramref name="use"/> fails with when <paramref name="path"/> ends in a separator and is not an existing directory
    /// (a link to one is), else null - the caller then goes on as usual. open(O_CREAT) is always "Is a directory"; stat is
    /// "Not a directory" for an existing non-directory, else ENOENT; link/symlink are "File exists" for any existing
    /// entry, else ENOENT. Windows and .NET drop the slash, so without this <c>ln a eight/</c> made a file <c>eight</c>
    /// and <c>install a thirteen/</c> a directory. Guard: <c>TrailingSlashOperandGuardTests</c>.
    /// <para>A name that would be a hidden stream on Windows is refused here too (<see cref="ProviderPaths.NamesStream"/>);
    /// for a link the system refuses it itself.</para>
    /// </summary>
    public static string? SlashedNameErrno(string path, NameUse use)
    {
        if (use != NameUse.Link && ProviderPaths.NamesStream(path, OperatingSystem.IsWindows())) return ColonInName;
        if (!Path.EndsInDirectorySeparator(path) || Directory.Exists(path)) return null;
        var name = WithoutTrailingSeparators(path);
        if (name.Length == path.Length) return null;   // a root
        if (use == NameUse.OpenForWrite) return "Is a directory";
        bool exists = File.Exists(name) || IsReparsePoint(name);
        return use == NameUse.Link
            ? exists ? "File exists" : NoSuchFileOrDirectory
            : exists ? "Not a directory" : NoSuchFileOrDirectory;
    }

    /// <summary>
    /// The one check before a file is opened for writing by name (<see cref="RedirectFileWriter.OpenFile"/>, a redirect,
    /// <c>sort -o</c>): throws an <see cref="IOException"/> whose message is the errno text (<see cref="SlashedNameErrno"/>,
    /// <see cref="NameUse.OpenForWrite"/>), which <see cref="ReadErrorMessage(Exception)"/> passes through.
    /// </summary>
    public static void ThrowIfNotWritableName(string path)
    {
        if (SlashedNameErrno(path, NameUse.OpenForWrite) is { } why) throw new IOException(why);
    }
}
