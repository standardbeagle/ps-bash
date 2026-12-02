using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PsBash.Cmdlets;

/// <summary>
/// "Are these the same file?" beyond comparing spellings: two NAMES for one file (a hard link), and
/// a symbolic link that leads to the other operand. OS-interface helper for <c>cp</c> / <c>mv</c>, so
/// the platform branches live here (the copy commands only ask the question).
/// <para>
/// GNU's rules, oracle-checked: <b>cp</b> follows links on both sides, so <c>cp a b</c> is refused when
/// <c>b</c> is a hard link to <c>a</c>, or either is a symlink resolving to the other.
/// <b>mv</b> compares the ENTRIES themselves (no following): hard links of one inode are "the same
/// file", and so is a symlink moved onto its own target (<c>mv link target</c>); but moving a real
/// file onto a symlink that merely points at it is fine — the symlink is replaced.
/// </para>
/// <para>Identity source: Windows asks the volume serial + file index of an open handle; Unix compares
/// <c>st_dev</c>:<c>st_ino</c> from an in-process <c>lstat</c> (<see cref="PsBash.Core.Platform.PosixStat"/>). Only
/// where no <c>struct stat</c> layout is decoded does it spawn <c>stat</c>, after a size + mtime prefilter.</para>
/// <para>REGRESSION: the Unix path spawned <c>stat</c> twice for every pair that passed the size + mtime prefilter,
/// and a <c>cp -a</c> re-run onto an identical copy passes it for every file: two processes per file.</para>
/// </summary>
internal static class FileIdentity
{
    private static readonly StringComparison PathComparison =
        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    /// <summary>cp semantics: the two operands are one file once every link on either side is followed.</summary>
    public static bool SameFileFollowingLinks(string source, string destination)
    {
        if (!IsExistingFile(source) || !IsExistingFile(destination)) return false;
        var a = FileTimes.ResolveFinalTarget(source);
        var b = FileTimes.ResolveFinalTarget(destination);
        return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison) || SameInode(a, b);
    }

    /// <summary>mv semantics: hard links of one inode, or a symlink moved onto the file it points at.</summary>
    public static bool SameEntryNotFollowing(string source, string destination)
    {
        bool sourceIsLink = FileTimes.IsLink(source);
        bool destinationIsLink = FileTimes.IsLink(destination);

        if (sourceIsLink)
        {
            // `mv link target`: the link resolves to the destination itself.
            var resolved = FileTimes.ResolveFinalTarget(source);
            return !destinationIsLink
                && string.Equals(Path.GetFullPath(resolved), Path.GetFullPath(destination), PathComparison);
        }

        // A real file onto a symlink that points at it: the symlink is replaced, not "the same file".
        if (destinationIsLink) return false;
        return IsExistingFile(source) && IsExistingFile(destination) && SameInode(source, destination);
    }

    /// <summary>tar semantics: <paramref name="path"/> is the same file (same path or a hard link of one inode) as <paramref name="other"/>.
    /// A symlink is its own entry (tar stores the link, it never follows it), so it is never the same file.</summary>
    public static bool SameFileNotFollowing(string path, string other)
    {
        if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(other), PathComparison)) return true;
        if (FileTimes.IsLink(path)) return false;
        return IsExistingFile(path) && IsExistingFile(other) && SameInode(path, other);
    }

    private static bool IsExistingFile(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    /// <summary>True when the two existing files share one inode / file index (hard links).</summary>
    private static bool SameInode(string a, string b)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return TryGetWindowsId(a, out var ida) && TryGetWindowsId(b, out var idb) && ida == idb;
            }

            // lstat both in-process: device + inode IS the answer, and two lstat calls cost less than the two
            // FileInfo stats the old size+mtime prefilter made before spawning `stat` twice for every pair that
            // passed it (all of them on a `cp -a` re-run onto an identical copy). lstat, as `stat` without -L.
            if (PsBash.Core.Platform.PosixStat.Current != PsBash.Core.Platform.StatLayout.Unsupported)
            {
                return PsBash.Core.Platform.PosixStat.TryLStat(a, out var sa)
                    && PsBash.Core.Platform.PosixStat.TryLStat(b, out var sb)
                    && sa.Device == sb.Device && sa.Inode == sb.Inode;
            }

            // No decoded struct stat: hard links agree on size and modification time, so rule out the common
            // "different files" case before spawning the stat tool.
            var fa = new FileInfo(a);
            var fb = new FileInfo(b);
            if (fa.Length != fb.Length || fa.LastWriteTimeUtc != fb.LastWriteTimeUtc) return false;

            var ia = TryGetUnixId(a);
            return ia is not null && ia == TryGetUnixId(b);
        }
        catch
        {
            return false; // unknown: fall back to "different", never block a copy on a probe failure
        }
    }

    /// <summary>
    /// The inode number <c>ls -i</c> prints: st_ino on Unix (via <c>stat</c>), the NTFS file index on
    /// Windows. False when it cannot be read.
    /// </summary>
    public static bool TryGetInode(string path, out ulong inode)
    {
        inode = 0;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!TryGetWindowsId(path, out var id)) return false;
                inode = id.Index;
                return true;
            }

            // lstat in-process (the stat CLI does not follow a link either); a spawned stat only where no
            // struct stat layout is known.
            if (PsBash.Core.Platform.PosixStat.Current != PsBash.Core.Platform.StatLayout.Unsupported)
            {
                if (!PsBash.Core.Platform.PosixStat.TryLStat(path, out var st)) return false;
                inode = st.Inode;
                return true;
            }
            var stat = PsBash.Core.Platform.SystemTools.Resolve("stat");
            var linux = BashRuntime.RunChildProcess(stat, new[] { "-c", "%i", "--", path }, TimeSpan.FromSeconds(10));
            if (linux.ExitCode == 0 && !linux.TimedOut && ulong.TryParse(linux.Stdout.Trim(), out inode)) return true;
            var bsd = BashRuntime.RunChildProcess(stat, new[] { "-f", "%i", path }, TimeSpan.FromSeconds(10));
            return bsd.ExitCode == 0 && !bsd.TimedOut && ulong.TryParse(bsd.Stdout.Trim(), out inode);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// The device (filesystem) an existing path lives on, as an opaque comparable string: st_dev on Unix
    /// (via <c>stat</c>), the volume serial number of an open handle on Windows — a mounted volume or a
    /// junction onto another volume therefore reports a different id than its parent directory, which is
    /// what <c>rm --one-file-system</c> / <c>--preserve-root=all</c> ask. Null when it cannot be read.
    /// </summary>
    public static string? TryGetDeviceId(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return TryGetWindowsId(path, out var id) ? id.Volume.ToString("x8") : null;

            // st_dev in decimal, as `stat %d` prints it.
            if (PsBash.Core.Platform.PosixStat.Current != PsBash.Core.Platform.StatLayout.Unsupported)
                return PsBash.Core.Platform.PosixStat.TryLStat(path, out var st)
                    ? st.Device.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : null;
            var stat = PsBash.Core.Platform.SystemTools.Resolve("stat");
            var linux = BashRuntime.RunChildProcess(stat, new[] { "-c", "%d", "--", path }, TimeSpan.FromSeconds(10));
            if (linux.ExitCode == 0 && !linux.TimedOut && linux.Stdout.Trim() is { Length: > 0 } li) return li;
            var bsd = BashRuntime.RunChildProcess(stat, new[] { "-f", "%d", path }, TimeSpan.FromSeconds(10));
            return bsd.ExitCode == 0 && !bsd.TimedOut && bsd.Stdout.Trim() is { Length: > 0 } bi ? bi : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The identity of a file that has OTHER hard links (link count &gt; 1; the link itself, not followed): equal for
    /// every name of one file, null for a file with a single name or when unreadable. What <c>du</c> uses to count a
    /// hard-linked file once and <c>cp --preserve=links</c> to re-link the copies.
    /// </summary>
    public static string? MultiLinkKey(string path)
    {
        if (!OperatingSystem.IsWindows())
            return PsBash.Core.Platform.PosixStat.TryLStat(path, out var s) && s.LinkCount > 1 ? $"{s.Device}:{s.Inode}" : null;
        return TryGetLinkCount(path, out var n) && n > 1 && TryGetInode(path, out var ino)
            ? $"{Path.GetPathRoot(Path.GetFullPath(path))}:{ino}"
            : null;
    }

    /// <summary>
    /// Hard-link count of an existing path (the link itself, not followed): <c>st_nlink</c> of <c>lstat</c> on
    /// Unix (<see cref="PsBash.Core.Platform.PosixStat"/>; a directory counts <c>.</c> and each subdirectory), and
    /// <c>nNumberOfLinks</c> of an open handle on Windows (NTFS reports 1 for a directory). False when unreadable.
    /// </summary>
    public static bool TryGetLinkCount(string path, out uint count)
    {
        count = 0;
        if (string.IsNullOrEmpty(path)) return false;
        if (!OperatingSystem.IsWindows())
        {
            if (!PsBash.Core.Platform.PosixStat.TryLStat(path, out var st) || st.LinkCount == 0) return false;
            count = (uint)st.LinkCount;
            return true;
        }
        try
        {
            PsBash.Core.Platform.FileFactOpens.Opened(path);
            using var handle = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return false;
            count = info.NumberOfLinks;
            return count > 0;
        }
        catch
        {
            return false;
        }
    }

    // ───────────── Unix ─────────────

    private static string? TryGetUnixId(string path)
    {
        // Linux/coreutils: -c FORMAT; BSD/macOS: -f FORMAT. `--` ends options for a path starting with '-'.
        var linux = BashRuntime.RunChildProcess("stat", new[] { "-c", "%d:%i", "--", path }, TimeSpan.FromSeconds(10));
        if (linux.ExitCode == 0 && !linux.TimedOut && linux.Stdout.Trim() is { Length: > 0 } li) return li;

        var bsd = BashRuntime.RunChildProcess("stat", new[] { "-f", "%d:%i", path }, TimeSpan.FromSeconds(10));
        return bsd.ExitCode == 0 && !bsd.TimedOut && bsd.Stdout.Trim() is { Length: > 0 } bi ? bi : null;
    }

    // ───────────── Windows ─────────────

    private const uint ShareAll = 0x7;            // read | write | delete
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;

    // Pack = 4: the native FILETIMEs are two DWORDs (4-aligned); the default 8-byte packing put padding after
    // FileAttributes and shifted every later field (volume serial, link count, file index) by 4 bytes.
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    private static bool TryGetWindowsId(string path, out (uint Volume, ulong Index) id)
    {
        id = default;
        // Access 0: ask for metadata only, so a file another process holds open is still readable.
        PsBash.Core.Platform.FileFactOpens.Opened(path);
        using var handle = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return false;
        id = (info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
        return true;
    }
}
