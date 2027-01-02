using System.Formats.Tar;
using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>tar -x</c>: writes one member at a time under the destination. Nothing is written outside it: a name or a link
/// target that climbs out is refused, and so is a path that goes through a link.
/// </summary>
internal sealed class TarExtract
{
    private readonly PSCmdlet _cmdlet;
    private readonly string _destination;
    private bool _warnedSymlinkPrivilege;

    public bool Verbose, KeepOldFiles, Touch, SamePermissions;
    /// <summary><c>-O</c>: the members' content goes to stdout and no file is written.</summary>
    public bool ToStdout;
    public int StripComponents;

    public TarExtract(PSCmdlet cmdlet, string destination)
    {
        _cmdlet = cmdlet;
        _destination = destination;
    }

    public void Member(TarEntry entry)
    {
        // -O / --to-stdout: emit a regular file's content instead of writing.
        if (ToStdout)
        {
            if (entry.DataStream == null) { return; }
            using var sr = BashFileSystem.OpenRawReader(entry.DataStream, leaveOpen: true);
            foreach (var o in BashRuntime.EmitBashLines(sr.ReadToEnd())) _cmdlet.WriteObject(o);
            return;
        }

        // --strip-components=N: drop the first N path segments of the name.
        string name = entry.Name;
        if (StripComponents > 0)
        {
            var parts = name.Replace('\\', '/').Split('/');
            if (parts.Length <= StripComponents) return; // nothing left after strip
            name = string.Join("/", parts.Skip(StripComponents));
            if (name.Length == 0) return;
        }

        // Guard against tar-slip / Zip-Slip: a malicious entry named
        // `../../x`, an absolute path, or a Windows drive/UNC path would
        // otherwise let Path.Join + File.Create write OUTSIDE the destination.
        // GNU tar strips a leading `/` and refuses to extract members that
        // resolve above the destination; mirror that — skip and warn.
        if (!TryResolveWithinDest(name, out string targetPath))
        {
            FileSystemHelpers.WriteBashError(_cmdlet,
                $"tar: Skipping to next header: {name}: path escapes archive destination");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 1);
            return;
        }
        if (Verbose)
            _cmdlet.WriteObject(BashRuntime.NewBashObject(entry.EntryType == TarEntryType.Directory ? name.TrimEnd('/') + "/" : name));

        // Existing links on disk (pre-planted junction/symlink ancestors, or a
        // link standing where the file goes) redirect writes outside the destination
        // even though the path text is contained. Links being created replace
        // their own final component, so only their ancestors are checked.
        bool isLinkEntry = entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink;
        if (RefuseLinkTraversal(targetPath, name, includeSelf: !isLinkEntry))
        {
            return;
        }

        // -k/--keep-old-files: no member type may replace what is already there (a link member
        // used to delete the destination first). Directories merge, as in GNU tar.
        if (KeepOldFiles && entry.EntryType != TarEntryType.Directory && PathEntryExists(targetPath))
        {
            FileSystemHelpers.WriteBashError(_cmdlet, $"tar: {name}: Cannot open: File exists");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
            return;
        }

        // Windows: the member `a.txt:b` would be a hidden stream of `a.txt`.
        if (ProviderPaths.NamesStream(targetPath, OperatingSystem.IsWindows()))
        {
            FileSystemHelpers.WriteBashError(_cmdlet, $"tar: {name}: Cannot open: {FileSystemHelpers.ColonInName}");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
            return;
        }

        switch (entry.EntryType)
        {
            case TarEntryType.Directory:
                Directory.CreateDirectory(targetPath);
                WorkspaceCache.NotifyEntryChange(targetPath);
                return;
            case TarEntryType.SymbolicLink:
                ExtractLink(targetPath, name, entry.LinkName, symbolic: true);
                return;
            case TarEntryType.HardLink:
                ExtractLink(targetPath, name, entry.LinkName, symbolic: false);
                return;
        }

        // Regular file.
        if (entry.DataStream == null) { return; }
        string? dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
            WorkspaceCache.NotifyEntryChange(dir);
            // Re-check after creating: narrows the swap-in window for a racing link.
            if (RefuseLinkTraversal(targetPath, name, includeSelf: true)) { return; }
        }
        // Replace the directory entry, never the bytes behind it: File.Create would truncate the
        // shared file of an existing hard link whose other name lies outside the destination.
        if (File.Exists(targetPath)) { FileSystemHelpers.DeleteFileForce(targetPath); }
        using (var fs = File.Create(targetPath))
        {
            entry.DataStream.CopyTo(fs);
        }
        WorkspaceCache.NotifyWrite(targetPath);
        RestoreMetadata(targetPath, entry);
    }

    /// <summary>
    /// Resolve a tar entry name against the extraction destination and confirm
    /// it stays inside it. Returns false for absolute paths, drive/UNC roots, or
    /// names that climb out via <c>..</c>. On success <paramref name="targetPath"/>
    /// is the fully-resolved, contained path to write.
    /// </summary>
    private bool TryResolveWithinDest(string name, out string targetPath)
    {
        targetPath = string.Empty;
        string rel = name.Replace('/', Path.DirectorySeparatorChar);

        // A rooted entry (leading separator, C:\..., \\server\...) must never
        // escape the destination — reject rather than letting Path.Join discard
        // the destination and honor the absolute path.
        if (Path.IsPathRooted(rel)) { return false; }

        string destFull = Path.GetFullPath(_destination);
        string candidate = Path.GetFullPath(Path.Combine(destFull, rel));
        if (!PathIsWithin(destFull, candidate)) { return false; }
        targetPath = candidate;
        return true;
    }

    /// <summary>
    /// True if any existing component of <paramref name="targetFull"/> below
    /// the destination is a symlink/junction (reparse point). The lexical
    /// containment check cannot see these: <c>dest/pivot</c> is "inside" dest yet
    /// writes through to wherever the link points. <paramref name="includeSelf"/>
    /// also tests the final component (needed before opening it for write; links
    /// being replaced pass false). <paramref name="linkPath"/> is the offender.
    /// </summary>
    private bool TryFindLinkBelowDest(string targetFull, bool includeSelf, out string linkPath)
    {
        linkPath = string.Empty;
        string destFull = Path.GetFullPath(_destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (targetFull.Length <= destFull.Length) { return false; }
        string rel = targetFull.Substring(destFull.Length).Trim(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (rel.Length == 0) { return false; }

        string[] parts = rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string current = destFull;
        int last = includeSelf ? parts.Length : parts.Length - 1;
        for (int i = 0; i < last; i++)
        {
            current = Path.Combine(current, parts[i]);
            FileAttributes attrs;
            try { attrs = File.GetAttributes(current); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return false; // nothing deeper exists yet; created components are real directories
            }
            if ((attrs & FileAttributes.ReparsePoint) != 0)
            {
                linkPath = current;
                return true;
            }
        }
        return false;
    }

    private bool RefuseLinkTraversal(string targetFull, string name, bool includeSelf)
    {
        if (!TryFindLinkBelowDest(targetFull, includeSelf, out string via)) { return false; }
        FileSystemHelpers.WriteBashError(_cmdlet,
            $"tar: {name}: Cannot open: path traverses a symbolic link or junction ({via})");
        FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
        return true;
    }

    /// <summary>True if <paramref name="candidateFull"/> equals or sits beneath
    /// <paramref name="destFull"/> (both already fully-resolved).</summary>
    private static bool PathIsWithin(string destFull, string candidateFull)
    {
        string prefix = destFull.EndsWith(Path.DirectorySeparatorChar)
            ? destFull
            : destFull + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return candidateFull.StartsWith(prefix, cmp)
            || string.Equals(candidateFull, destFull, cmp);
    }

    /// <summary>True when something (file, directory, or even a dangling link) already stands at <paramref name="path"/>.</summary>
    private static bool PathEntryExists(string path)
    {
        try { File.GetAttributes(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>
    /// Restores the archived mtime (unless <c>-m</c>) and, off Windows, the archived permission bits:
    /// masked by the umask unless <c>-p</c>, as GNU tar does for a non-root user.
    /// </summary>
    private void RestoreMetadata(string path, TarEntry entry)
    {
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                int mode = (int)entry.Mode & 0xFFF;
                if (!SamePermissions) mode &= ~FileModeSpec.CurrentUmask() & 0x1FF;
                File.SetUnixFileMode(path, (UnixFileMode)mode);
            }
            if (!Touch) File.SetLastWriteTimeUtc(path, entry.ModificationTime.UtcDateTime);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException)
        {
            // Metadata is best-effort; the content is already written.
        }
    }

    /// <summary>
    /// Extract a symbolic or hard link entry. The link is created only if its
    /// target stays within the destination — an escaping link (absolute, or
    /// climbing out via <c>..</c>) is the classic tar-slip pivot (extract a
    /// <c>link → /etc</c> then a regular file <c>link/passwd</c>), so it is
    /// refused. Symlinks that can't be created (e.g. Windows without the
    /// privilege) warn and continue rather than aborting the whole archive.
    /// </summary>
    private void ExtractLink(string linkPath, string name, string? linkName, bool symbolic)
    {
        if (string.IsNullOrEmpty(linkName))
        {
            return;
        }

        string destFull = Path.GetFullPath(_destination);
        string linkDir = Path.GetDirectoryName(linkPath) ?? destFull;
        string relTarget = linkName.Replace('/', Path.DirectorySeparatorChar);

        // Resolve the target relative to the link's own directory (symlink) or
        // the destination root (hardlink names are archive-root-relative).
        string resolvedTarget = Path.IsPathRooted(relTarget)
            ? Path.GetFullPath(relTarget)
            : Path.GetFullPath(Path.Combine(symbolic ? linkDir : destFull, relTarget));

        if (Path.IsPathRooted(relTarget) || !PathIsWithin(destFull, resolvedTarget))
        {
            FileSystemHelpers.WriteBashError(_cmdlet,
                $"tar: Skipping to next header: {name}: link target escapes archive destination");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 1);
            return;
        }

        // A hard link copies bytes from its target; that source must not be reached
        // through a link either (it would read/clone content from outside the destination).
        if (!symbolic && RefuseLinkTraversal(resolvedTarget, name, includeSelf: true))
        {
            return;
        }

        if (!string.IsNullOrEmpty(linkDir) && !Directory.Exists(linkDir))
        {
            Directory.CreateDirectory(linkDir);
            WorkspaceCache.NotifyEntryChange(linkDir);
            if (RefuseLinkTraversal(linkPath, name, includeSelf: false)) { return; }
        }
        if (File.Exists(linkPath) || Directory.Exists(linkPath))
        {
            FileSystemHelpers.DeleteFileForce(linkPath);
        }

        try
        {
            if (symbolic)
            {
                // Preserve the original (relative) link text, like GNU tar.
                File.CreateSymbolicLink(linkPath, linkName);
            }
            else
            {
                // Share the inode like GNU tar; fall back to a byte copy where hard links are unavailable.
                if (FileLinks.TryCreateHardLink(linkPath, resolvedTarget) is not null)
                {
                    File.Copy(resolvedTarget, linkPath, overwrite: true);
                }
            }
            WorkspaceCache.NotifyEntryChange(linkPath);
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            FileSystemHelpers.WriteBashError(_cmdlet, $"tar: {name}: cannot create link: {ex.Message}");
            FileSystemHelpers.WarnSymlinkPrivilege(_cmdlet, ex, ref _warnedSymlinkPrivilege);
            FileSystemHelpers.SetLastExitCode(_cmdlet, 1);
        }
    }
}
