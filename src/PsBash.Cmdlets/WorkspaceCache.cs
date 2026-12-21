using System.Collections.Generic;
using System.IO;

namespace PsBash.Cmdlets;

/// <summary>
/// A file's details as the directory listing gave them. Windows only: elsewhere a listing holds names alone.
/// </summary>
internal readonly record struct ListedStamp(long Length, long WriteTicks, FileAttributes Attributes);

/// <summary>
/// Bounded in-process cache of small files' bytes, used by the read-only text commands.
/// <para><b>Consistency.</b> A hit needs the same length, last-write time, attributes and (off Windows) permission
/// bits as when the bytes were read. They come from a stat of the file, or on Windows from the directory listing a tree
/// walk just made (<see cref="ListedStamp"/>), which NTFS can update late: docs/specs/workspace-cache.md. What is stored
/// is always the opened file's own stamp, so a listing that already lags differs from it and the file is read again.
/// No watcher is involved: its events arrive some time after the write.</para>
/// <para>A file written within <see cref="SettleTime"/> is read but not kept: a second write inside one timestamp
/// tick at the same length would leave the stat unchanged.</para>
/// <para>The cmdlets' own write paths also call <see cref="NotifyWrite(string)"/>/<see cref="NotifyEntryChange"/>,
/// which covers writes that set the old time back (<c>cp -p</c>, <c>touch -r</c>, <c>tar -x</c>).</para>
/// <para>Symlinks, and files reporting length 0 (<c>/proc</c>, devices, FIFOs: their length says nothing about
/// their content), always take the caller's normal open.</para>
/// </summary>
internal sealed class WorkspaceCacheStore
{
    private const FileAttributes ComparedAttributes = ~FileAttributes.Normal;   // "no attributes" is spelled both 0 and Normal

    /// <summary>The coarsest last-write resolution in use (FAT: 2 s).</summary>
    internal static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(2);

    private const long DefaultMaxContentBytes = 64L * 1024 * 1024;
    private const int DefaultMaxFileBytes = 512 * 1024;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private readonly record struct FileStamp(long Length, long WriteTicks, FileAttributes Attributes, UnixFileMode Mode);

    private sealed record Entry(byte[] Bytes, FileStamp Stamp, LinkedListNode<string> Node);

    internal readonly record struct CacheStats(long ContentHits, long ContentMisses, long ContentBytes, long ContentEntries);

    private readonly object _lock = new();
    private readonly Dictionary<string, Entry> _content = new(StringComparer.FromComparison(PathComparison));
    private readonly LinkedList<string> _order = new();   // most recently used first
    private readonly bool _enabled;
    private readonly long _maxContentBytes;
    private readonly int _maxFileBytes;
    private long _bytes, _hits, _misses;

    internal WorkspaceCacheStore(bool enabled, long maxContentBytes, int maxFileBytes)
    {
        _enabled = enabled && maxContentBytes > 0 && maxFileBytes > 0;
        _maxContentBytes = maxContentBytes;
        _maxFileBytes = (int)Math.Min(maxFileBytes, Math.Max(0, maxContentBytes));
    }

    internal static WorkspaceCacheStore FromEnvironment()
    {
        bool disabled = BashRuntime.IsHostConfigTruthy("PSBASH_NO_CACHE")
            || BashRuntime.IsHostConfigTruthy("PSBASH_WORKSPACE_CACHE_DISABLED");
        long maxBytes = long.TryParse(Environment.GetEnvironmentVariable("PSBASH_WORKSPACE_CACHE_BYTES"), out var mb) && mb >= 0
            ? mb : DefaultMaxContentBytes;
        int maxFile = int.TryParse(Environment.GetEnvironmentVariable("PSBASH_WORKSPACE_CACHE_FILE_BYTES"), out var mf) && mf >= 0
            ? mf : DefaultMaxFileBytes;
        return new WorkspaceCacheStore(!disabled, maxBytes, maxFile);
    }

    /// <summary>
    /// A read-only stream over the file's bytes when it is a small regular file; null otherwise, and the caller opens
    /// the file normally (so errors and streaming are unchanged).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="listed">What the directory listing said about it, to use instead of a stat; null to ask the file.</param>
    public Stream? TryOpenRead(string path, ListedStamp? listed = null)
    {
        // `f/` names a directory; the normal open reports that.
        if (!_enabled || string.IsNullOrEmpty(path) || Path.EndsInDirectorySeparator(path)) return null;
        FileStamp stamp;
        if (listed is { } l)
        {
            if (l.Length <= 0 || l.Length > _maxFileBytes) return null;
            stamp = new FileStamp(l.Length, l.WriteTicks, l.Attributes & ComparedAttributes, default);
        }
        else if (!TryStamp(path, out stamp)) return null;
        string key = Normalize(path);
        lock (_lock)
        {
            if (_content.TryGetValue(key, out var hit))
            {
                if (hit.Stamp == stamp)
                {
                    _order.Remove(hit.Node);
                    _order.AddFirst(hit.Node);
                    _hits++;
                    return Over(hit.Bytes);
                }
                RemoveLocked(key);
            }
            _misses++;
        }

        try
        {
            byte[] bytes;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 0, FileOptions.SequentialScan))
            {
                // From here on only the open file's own details count, whatever the listing said.
                if (!TryStamp(fs, out stamp)) return null;
                bytes = new byte[stamp.Length];
                if (fs.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false) != bytes.Length) return null;
                // Written while we read it: the bytes may mix old and new.
                if (!TryStamp(fs, out var after) || after != stamp) return null;
            }
            if (IsSettled(stamp))
                lock (_lock) StoreLocked(key, bytes, stamp);
            return Over(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;   // the caller's open produces the exact error
        }
    }

    /// <summary>Readers in this assembly may look at the array itself (<see cref="MemoryStream.TryGetBuffer"/>), never write it.</summary>
    private static MemoryStream Over(byte[] bytes) => new(bytes, 0, bytes.Length, writable: false, publiclyVisible: true);

    private static bool IsSettled(FileStamp stamp) =>
        stamp.WriteTicks < (DateTime.UtcNow - SettleTime).Ticks;

    /// <summary>False when the file is missing, unreadable to stat, or not one this cache may hold.</summary>
    private bool TryStamp(string path, out FileStamp stamp)
    {
        stamp = default;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            var attributes = info.Attributes;
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) return false;
            long length = info.Length;
            if (length <= 0 || length > _maxFileBytes) return false;
            stamp = new FileStamp(length, info.LastWriteTimeUtc.Ticks, attributes & ComparedAttributes,
                OperatingSystem.IsWindows() ? default : info.UnixFileMode);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The same stamp, from the open file.</summary>
    private bool TryStamp(FileStream file, out FileStamp stamp)
    {
        stamp = default;
        long length = file.Length;
        if (length <= 0 || length > _maxFileBytes) return false;
        var handle = file.SafeFileHandle;
        stamp = new FileStamp(length, File.GetLastWriteTimeUtc(handle).Ticks, File.GetAttributes(handle) & ComparedAttributes,
            OperatingSystem.IsWindows() ? default : File.GetUnixFileMode(handle));
        return true;
    }

    private void StoreLocked(string key, byte[] bytes, FileStamp stamp)
    {
        RemoveLocked(key);
        while (_order.Last is { } last && _bytes + bytes.Length > _maxContentBytes) RemoveLocked(last.Value);
        _content[key] = new Entry(bytes, stamp, _order.AddFirst(key));
        _bytes += bytes.Length;
    }

    private void RemoveLocked(string key)
    {
        if (!_content.Remove(key, out var entry)) return;
        _bytes -= entry.Bytes.Length;
        _order.Remove(entry.Node);
    }

    /// <summary>One file's content or metadata is changing: drop it.</summary>
    public void NotifyWrite(string path)
    {
        if (!_enabled || string.IsNullOrEmpty(path)) return;
        string key = Normalize(path);
        lock (_lock) RemoveLocked(key);
    }

    /// <summary>A file or directory appeared, vanished or was renamed: drop everything at or under it.</summary>
    public void NotifyEntryChange(string path)
    {
        if (!_enabled || string.IsNullOrEmpty(path)) return;
        string key = Normalize(path);
        string prefix = Path.EndsInDirectorySeparator(key) ? key : key + Path.DirectorySeparatorChar;
        lock (_lock)
        {
            RemoveLocked(key);
            List<string>? under = null;
            foreach (var k in _content.Keys)
                if (k.StartsWith(prefix, PathComparison)) (under ??= new()).Add(k);
            if (under is not null)
                foreach (var k in under) RemoveLocked(k);
        }
    }

    internal CacheStats Stats
    {
        get { lock (_lock) return new CacheStats(_hits, _misses, _bytes, _content.Count); }
    }

    private static string Normalize(string path)
    {
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return path; }
    }
}

/// <summary>The process-wide cache behind <see cref="BashFileSystem.OpenRead"/>.</summary>
internal static class WorkspaceCache
{
    internal static readonly WorkspaceCacheStore Default = WorkspaceCacheStore.FromEnvironment();

    public static Stream? TryOpenRead(string path, ListedStamp? listed = null) => Default.TryOpenRead(path, listed);
    public static void NotifyWrite(string path) => Default.NotifyWrite(path);
    public static void NotifyWrite(string path, bool createdOrDeleted)
    {
        if (createdOrDeleted) Default.NotifyEntryChange(path);
        else Default.NotifyWrite(path);
    }
    public static void NotifyEntryChange(string path) => Default.NotifyEntryChange(path);
    public static void NotifyTree(string path) => Default.NotifyEntryChange(path);
}
