using System.Formats.Tar;
using System.IO.Compression;
using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary><c>tar -c</c>: writes the sources into a new archive, in a file or on stdout.</summary>
internal sealed class TarCreate
{
    private readonly PSCmdlet _cmdlet;

    public TarCreate(PSCmdlet cmdlet) => _cmdlet = cmdlet;

    public void Write(string? archiveFile, List<(string? Dir, string Path)> sources, bool gzipFilter, bool verbose, TarMemberFilter excludes)
    {
        if (sources.Count == 0)
        {
            FileSystemHelpers.WriteBashError(_cmdlet, "tar: Cowardly refusing to create an empty archive");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
            return;
        }

        // With the archive on stdout the verbose names ride stderr (the bytes own stdout), as in GNU.
        bool toStdout = archiveFile is null;
        void Say(string name)
        {
            if (!verbose) return;
            if (toStdout) FileSystemHelpers.WriteStderr(_cmdlet, name);
            else _cmdlet.WriteObject(BashRuntime.NewBashObject(name));
        }

        Stream? outStream = null;
        Stream? tarStream = null;
        TarWriter? writer = null;
        ByteRecordEmitter? emitter = null;
        bool hadError = false, fatal = false;
        string? archiveFull = null;
        try
        {
            if (toStdout)
            {
                emitter = new ByteRecordEmitter(o => _cmdlet.WriteObject(o));
                outStream = new ByteRecordStream(emitter);
            }
            else
            {
                archiveFull = Path.GetFullPath(archiveFile!);
                try
                {
                    FileSystemHelpers.ThrowIfNotWritableName(archiveFull);   // `tar cf out/ d`: "Is a directory"
                    outStream = File.Open(archiveFile!, FileMode.Create, FileAccess.Write, FileShare.None);
                    WorkspaceCache.NotifyWrite(archiveFull, createdOrDeleted: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // GNU: the archive that cannot be opened is fatal, status 2.
                    FileSystemHelpers.WriteBashError(_cmdlet, $"tar: {archiveFile}: Cannot open: {FileSystemHelpers.ReadErrorMessage(ex)}");
                    FileSystemHelpers.WriteStderr(_cmdlet, TarArchive.NotRecoverableLine);
                    FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
                    return;
                }
            }
            tarStream = gzipFilter
                ? (Stream)new GZipStream(outStream, CompressionMode.Compress)
                : outStream;
            writer = new TarWriter(tarStream);

            foreach (var (srcDir, src) in sources)
            {
                string resolved = FileSystemHelpers.ProviderPath(_cmdlet, src);
                if (!string.IsNullOrEmpty(srcDir) && !Path.IsPathRooted(src))
                {
                    // -C DIR before this operand: members are taken relative to DIR (GNU tar).
                    string dirResolved = FileSystemHelpers.ProviderPath(_cmdlet, srcDir);
                    // A missing -C DIR ends the run (GNU: Cannot open + not recoverable, exit 2; the archive so far stays).
                    if (TarArchive.ChangeDirFails(_cmdlet, srcDir, dirResolved)) { fatal = true; break; }
                    resolved = Path.GetFullPath(Path.Combine(dirResolved, src));
                }
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    FileSystemHelpers.WriteBashError(_cmdlet, $"tar: {src}: Cannot stat: No such file or directory");
                    hadError = true;
                    continue;
                }

                // GNU stores a RELATIVE operand under the name as typed (`d/a.txt` stays `d/a.txt`, a trailing slash is dropped).
                // An absolute operand keeps ps-bash's historical basename (GNU would store the whole path minus the leading
                // slash; on Windows that is a drive-letter path nobody wants in an archive).
                string typed = Path.IsPathRooted(src) ? "" : BashPath.ToShell(src).TrimEnd('/');
                string leaf = typed.Length > 0 ? typed : Path.GetFileName(resolved);

                if (Directory.Exists(resolved))
                {
                    string root = leaf;
                    if (excludes.IsExcluded(root)) { continue; }
                    // Reparse-point-safe walk: a directory junction / symlink is archived as its
                    // own entry but never descended into, so tar -c can't pack the link TARGET's
                    // contents (an escape out of the source tree) or loop on a cyclic link.
                    writer.WriteEntry(resolved, root);
                    Say(root + "/");
                    foreach (var childInfo in FileSystemHelpers.EnumerateNoFollow(new DirectoryInfo(resolved)))
                    {
                        string child = childInfo.FullName;
                        if (IsArchiveItself(child, archiveFull)) { SkipArchive(child); continue; }
                        string relPath = root + "/" + BashPath.ToShell(child.Substring(resolved.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Length + 1));
                        if (excludes.IsExcluded(relPath)) { continue; }
                        Say(childInfo is DirectoryInfo ? relPath + "/" : relPath);
                        writer.WriteEntry(child, relPath);
                    }
                }
                else
                {
                    string relPath = leaf;
                    if (excludes.IsExcluded(relPath)) { continue; }
                    if (IsArchiveItself(resolved, archiveFull)) { SkipArchive(src); continue; }
                    Say(relPath);
                    writer.WriteEntry(resolved, relPath);
                }
            }
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            FileSystemHelpers.WriteBashError(_cmdlet, $"tar: {ex.Message}");
            FileSystemHelpers.SetLastExitCode(_cmdlet, 1);
        }
        finally
        {
            writer?.Dispose();
            if (gzipFilter) { tarStream?.Dispose(); }
            outStream?.Dispose();
            emitter?.Finish();
        }

        if (hadError && !fatal)
        {
            FileSystemHelpers.WriteStderr(_cmdlet, TarArchive.FailureStatusLine);
            FileSystemHelpers.SetLastExitCode(_cmdlet, 2);
        }
    }

    private static bool IsArchiveItself(string path, string? archiveFull)
        => archiveFull is not null && FileIdentity.SameFileNotFollowing(path, archiveFull);

    /// <summary>GNU tar notes that the output archive is not dumped into itself and carries on (exit 0).</summary>
    private void SkipArchive(string name)
        => FileSystemHelpers.WriteStderr(_cmdlet, $"tar: {name}: file is the archive; not dumped");
}
