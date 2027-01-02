using PsBash.Core;

namespace PsBash.Cmdlets;

// Removing files and folders; the only place that clears read-only and steps out of a folder being removed.
internal static partial class FileSystemHelpers
{
    // ───────────────────────── Destructive filesystem ops (OS interface) ─────────────────────────
    //
    // The ONE place that knows how to force-delete on every platform. The native
    // Directory.Delete / File.Delete throw UnauthorizedAccessException on a read-only
    // descendant on Windows (.git pack/object files, some node_modules), even though a
    // bash force-delete (rm -rf, mv overwrite, cp -rf overwrite, find -delete) should
    // remove it. Every destructive cmdlet routes through these so the read-only fallback
    // is fixed once, not re-derived (or forgotten) per command. Linux unlink needs no
    // fallback — dir-write suffices, the bit is absent, and the fast native path wins.

    /// <summary>
    /// Recursively delete <paramref name="dir"/>. Tries the fast native recursive delete
    /// first; on <see cref="UnauthorizedAccessException"/> (a read-only descendant on
    /// Windows) falls back to a bottom-up walk that clears the read-only bit on each entry.
    /// <para>
    /// A link (symbolic link, junction) is removed as a link, and when that fails nothing else is tried: the walk would
    /// list, and delete, what the link points to. Only a name with a slash at its end (<c>link/</c>) means the folder
    /// behind the link, as in bash.
    /// </para>
    /// </summary>
    public static void DeleteDirectoryForce(string dir)
    {
        if (IsReparsePoint(dir) && !Path.EndsInDirectorySeparator(dir))
        {
            DeleteDirectoryLink(dir);
            return;
        }
        StepOutOfDirectory(dir);
        // Invalidate before deleting: even a partial/failed recursive delete leaves the tree changed, and a cached
        // listing/content under it must never be served after the command returns.
        WorkspaceCache.NotifyTree(dir);
        try
        {
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            // IOException too: a read-only DIRECTORY itself (not just a read-only descendant) makes
            // the native recursive delete throw IOException on Windows. The fallback clears the bit
            // and retries; a genuine failure resurfaces from the fallback.
            try { ForceDeleteDirectoryRecursive(dir); }
            catch (IOException) when (OperatingSystem.IsWindows())
            {
                // A sharing violation is often transient (an indexer/AV scan still holding a freshly written
                // file): retry a few times with a short backoff before reporting it.
                for (int attempt = 1; ; attempt++)
                {
                    // A handle this process opened and abandoned (an enumerator or stream the pipeline stopped
                    // reading, closed only by its finalizer) blocks the delete on Windows but never on bash:
                    // release those first, then back off 100..500 ms (~9 s in all) for an external scanner.
                    // Bounded: a finalizer closing a handle with a pending synchronous read can block for good.
                    if (attempt == 1) WindowsFileLockers.ReleaseOwnCompatSessions(dir);
                    if (attempt <= 3)
                        System.Threading.Tasks.Task.Run(() => { GC.Collect(); GC.WaitForPendingFinalizers(); }).Wait(2000);
                    System.Threading.Thread.Sleep(Math.Min(100 * attempt, 500));
                    try { ForceDeleteDirectoryRecursive(dir); return; }
                    catch (IOException) when (attempt < 20) { }
                }
            }
        }
    }

    /// <summary>
    /// bash can remove its own working directory (`cd "$tmp"; rm -rf "$tmp"` is the standard EXIT-trap cleanup);
    /// Windows refuses while the process's current directory is inside it. Move the process out, to the parent
    /// of the directory being removed, first.
    /// </summary>
    internal static void StepOutOfDirectory(string dir)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            string cwd = Path.TrimEndingDirectorySeparator(Directory.GetCurrentDirectory());
            if (cwd.Equals(full, StringComparison.OrdinalIgnoreCase)
                || cwd.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                if (Path.GetDirectoryName(full) is { } parent) Directory.SetCurrentDirectory(parent);
            }
        }
        catch { /* best effort: the delete below reports a genuine failure */ }
    }

    /// <summary>Removes the link <paramref name="link"/> itself; on Windows a read-only link once more without that bit.</summary>
    private static void DeleteDirectoryLink(string link)
    {
        WorkspaceCache.NotifyTree(link);
        try { Directory.Delete(link, recursive: false); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is (UnauthorizedAccessException or IOException))
        {
            ClearReadOnly(link);
            Directory.Delete(link, recursive: false);
        }
    }

    /// <summary>
    /// Delete a single file. On <see cref="UnauthorizedAccessException"/> (Windows
    /// read-only bit) clears the attribute and retries once.
    /// </summary>
    public static void DeleteFileForce(string path)
    {
        WorkspaceCache.NotifyEntryChange(path);
        try
        {
            File.Delete(path);
        }
        catch (UnauthorizedAccessException)
        {
            ClearReadOnly(path);
            File.Delete(path);
        }
    }

    /// <summary>
    /// Delete a single filesystem entry — directory (recursive, force) or file — choosing
    /// the right force-delete primitive. Convenience for callers (e.g. <c>find -delete</c>)
    /// that hold a mixed list of matched paths.
    /// </summary>
    public static void DeleteEntryForce(string path, bool isDirectory)
    {
        if (isDirectory) DeleteDirectoryForce(path);
        else DeleteFileForce(path);
    }

    /// <summary>
    /// Bottom-up recovery walk: clear the read-only attribute on each entry before deleting.
    /// Uses the array <c>GetFiles</c>/<c>GetDirectories</c> (safe to delete during iteration)
    /// — this is the rare recovery path, not the hot one, so the extra arrays are acceptable.
    /// </summary>
    private static void ForceDeleteDirectoryRecursive(string dir)
    {
        foreach (var file in Directory.GetFiles(dir))
        {
            ClearReadOnly(file);
            File.Delete(file);
        }
        foreach (var sub in Directory.GetDirectories(dir))
        {
            // A directory symlink / junction must be UNLINKED, not recursed into.
            // Recursing would enumerate and delete the link TARGET's contents — a
            // destructive escape out of the tree being removed — and a cycle
            // (link -> ancestor) would recurse until the stack overflows.
            // Directory.Delete(recursive:false) removes the link itself, matching
            // what the fast Directory.Delete(recursive:true) path already does.
            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
            {
                ClearReadOnly(sub);
                Directory.Delete(sub, recursive: false);
            }
            else
            {
                ForceDeleteDirectoryRecursive(sub);
            }
        }
        ClearReadOnly(dir);
        Directory.Delete(dir, recursive: false);
    }

    /// <summary>Clear the read-only attribute on <paramref name="path"/> if set. Best-effort.</summary>
    public static void ClearReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { /* best-effort: if attrs can't be read/set, let the delete surface the real error */ }
    }
}
