using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PsBash.Core.Platform;

/// <summary>What one directory listing says about an entry, read for the whole directory at once.</summary>
/// <param name="FileId">The NTFS file reference number (what <c>GetFileInformationByHandle</c>'s file index is).</param>
/// <param name="Attributes">The entry's own attributes: <c>FILE_ATTRIBUTE_REPARSE_POINT</c> (0x400) means the times and
/// id describe the link, not its target.</param>
/// <param name="ChangeTime">The NTFS change time (metadata or data last changed): what <c>ls -c</c> / <c>%C</c> show.</param>
public readonly record struct WindowsDirEntry(ulong FileId, uint Attributes, DateTime ChangeTime);

/// <summary>
/// Tests: counts the handles opened for a file's facts under a watched directory (the directory listing, a per-entry
/// <c>CreateFile</c> for an id, link count, change time or owner). Lets a test assert "one listing plus at most one
/// handle an entry" by counting opens, never by timing a run. Inert (one empty check per open) unless watched.
/// </summary>
public static class FileFactOpens
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Runtime.CompilerServices.StrongBox<long>> Watched =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Counts every open under <paramref name="directory"/> into <paramref name="count"/> until disposed.</summary>
    public static IDisposable Watch(string directory, System.Runtime.CompilerServices.StrongBox<long> count)
    {
        string key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!Watched.TryAdd(key, count)) throw new InvalidOperationException($"already watched: {key}");
        return new Unwatch(key);
    }

    /// <summary>Called at each open site with the path being opened.</summary>
    public static void Opened(string path)
    {
        if (Watched.IsEmpty) return;
        foreach (var (dir, count) in Watched)
            if (path.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref count.Value);
    }

    private sealed class Unwatch(string key) : IDisposable
    {
        public void Dispose() => Watched.TryRemove(key, out _);
    }
}

/// <summary>
/// Windows file facts in as few kernel calls as the API allows. A directory's entries — file id, attributes, change
/// time — come from <c>GetFileInformationByHandleEx(FileIdBothDirectoryInfo)</c> on ONE handle to the directory,
/// a buffer of entries per call; the link count and owner, which no directory listing carries, come from ONE handle to
/// the entry. Each used to be its own <c>CreateFile</c> per entry (inode, link count, change time, and the ACL read
/// behind <c>GetAccessControl</c>): four opens for every row of <c>find -ls</c>, about 0.85 ms a row.
/// </summary>
public static class WindowsFileFacts
{
    private const uint FileListDirectory = 0x0001;
    private const uint FileReadAttributes = 0x0080;
    private const uint ReadControl = 0x00020000;
    private const uint ShareAll = 0x7;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int FileIdBothDirectoryInfo = 10;
    private const int FileIdBothDirectoryRestartInfo = 11;
    private const int ErrorNoMoreFiles = 18;
    private const int SeFileObject = 1;
    private const uint OwnerSecurityInformation = 1, GroupSecurityInformation = 2;

    /// <summary>
    /// Every entry of <paramref name="directory"/> by name (exactly as the directory spells it), or null when the
    /// directory cannot be listed this way (not Windows, no access, not NTFS-like). <c>.</c> and <c>..</c> included.
    /// </summary>
    public static Dictionary<string, WindowsDirEntry>? TryReadDirectory(string directory)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return ReadDirectory(directory); }
        catch { return null; }
    }

    [SupportedOSPlatform("windows")]
    private static Dictionary<string, WindowsDirEntry>? ReadDirectory(string directory)
    {
        FileFactOpens.Opened(directory);
        using var dir = CreateFileW(directory, FileListDirectory, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (dir.IsInvalid) return null;
        var result = new Dictionary<string, WindowsDirEntry>(StringComparer.Ordinal);
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            var infoClass = FileIdBothDirectoryRestartInfo;
            while (true)
            {
                bool ok;
                unsafe
                {
                    fixed (byte* p = buffer) ok = GetFileInformationByHandleEx(dir, infoClass, p, (uint)buffer.Length);
                }
                if (!ok) return Marshal.GetLastPInvokeError() == ErrorNoMoreFiles ? result : null;
                infoClass = FileIdBothDirectoryInfo;
                Decode(buffer, result);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Decodes one buffer of <c>FILE_ID_BOTH_DIR_INFO</c> records into <paramref name="into"/>.</summary>
    internal static void Decode(ReadOnlySpan<byte> buffer, Dictionary<string, WindowsDirEntry> into)
    {
        // FILE_ID_BOTH_DIR_INFO: NextEntryOffset@0 FileIndex@4 CreationTime@8 LastAccessTime@16 LastWriteTime@24
        // ChangeTime@32 EndOfFile@40 AllocationSize@48 FileAttributes@56 FileNameLength@60 EaSize@64
        // ShortNameLength@68 ShortName[12]@70 FileId@96 FileName@104 (UTF-16, FileNameLength bytes).
        int at = 0;
        while (at + 104 <= buffer.Length)
        {
            var rec = buffer[at..];
            uint next = BinaryPrimitives.ReadUInt32LittleEndian(rec);
            long change = BinaryPrimitives.ReadInt64LittleEndian(rec[32..]);
            uint attrs = BinaryPrimitives.ReadUInt32LittleEndian(rec[56..]);
            int nameBytes = (int)BinaryPrimitives.ReadUInt32LittleEndian(rec[60..]);
            ulong id = BinaryPrimitives.ReadUInt64LittleEndian(rec[96..]);
            if (104 + nameBytes > rec.Length) return;
            var name = MemoryMarshal.Cast<byte, char>(rec.Slice(104, nameBytes)).ToString();
            into[name] = new WindowsDirEntry(id, attrs, change > 0 ? DateTime.FromFileTimeUtc(change) : default);
            if (next == 0) return;
            at += (int)next;
        }
    }

    /// <summary>
    /// The hard-link count and, when <paramref name="wantOwner"/>, the owner and primary-group SIDs (<c>S-1-…</c>)
    /// of <paramref name="path"/> through one handle. <paramref name="followLink"/> false opens a link itself.
    /// False when the path cannot be opened; an owner that cannot be read leaves the SIDs null.
    /// </summary>
    public static bool TryReadHandleFacts(string path, bool wantOwner, bool followLink,
        out uint links, out string? ownerSid, out string? groupSid)
    {
        links = 0; ownerSid = null; groupSid = null;
        if (!OperatingSystem.IsWindows()) return false;
        try { return ReadHandleFacts(path, wantOwner, followLink, out links, out ownerSid, out groupSid); }
        catch { return false; }
    }

    [SupportedOSPlatform("windows")]
    private static bool ReadHandleFacts(string path, bool wantOwner, bool followLink,
        out uint links, out string? ownerSid, out string? groupSid)
    {
        links = 0; ownerSid = null; groupSid = null;
        uint flags = BackupSemantics | (followLink ? 0u : OpenReparsePoint);
        // Access 0 is enough for the link count and opens a file another process holds; READ_CONTROL adds the owner.
        FileFactOpens.Opened(path);
        var h = CreateFileW(path, wantOwner ? ReadControl | FileReadAttributes : 0, ShareAll, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (h.IsInvalid && wantOwner)
        {
            h.Dispose();
            wantOwner = false;
            FileFactOpens.Opened(path);
            h = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        }
        using (h)
        {
            if (h.IsInvalid || !GetFileInformationByHandle(h, out var info)) return false;
            links = info.NumberOfLinks;
            if (!wantOwner) return true;
            if (GetSecurityInfo(h, SeFileObject, OwnerSecurityInformation | GroupSecurityInformation,
                    out var owner, out var group, IntPtr.Zero, IntPtr.Zero, out var descriptor) != 0)
                return true;
            try
            {
                ownerSid = SidString(owner);
                groupSid = SidString(group);
            }
            finally
            {
                LocalFree(descriptor);
            }
            return true;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string? SidString(IntPtr sid)
    {
        if (sid == IntPtr.Zero || !ConvertSidToStringSidW(sid, out var text)) return null;
        try { return Marshal.PtrToStringUni(text); }
        finally { LocalFree(text); }
    }

    // FILETIME is two DWORDs, 4-byte aligned. Declared as long without Pack = 4, each would align to 8 and push
    // every later field 4 bytes on: NumberOfLinks read FileIndexHigh (0x60000 for a file with two links).
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern unsafe bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, byte* buffer, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle h, out ByHandleFileInformation info);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern uint GetSecurityInfo(SafeFileHandle h, int objectType, uint info, out IntPtr owner, out IntPtr group,
        IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ConvertSidToStringSidW(IntPtr sid, out IntPtr text);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);
}
