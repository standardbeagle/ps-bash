using System.Collections.Generic;
using System.IO;

namespace PsBash.Cmdlets;

/// <summary>
/// One entry of a cached directory listing (only the facts a tree walker needs: name, full path, kind, link).
/// </summary>
internal readonly record struct CachedDirEntry(string Name, string FullName, bool IsDirectory, bool IsSymlink);

/// <summary>
/// Bounded in-process workspace cache: file content (LRU, total bytes cap, per-file cap) and directory
/// listings (LRU, entry cap) used by the read-only text commands.
/// <para><b>Consistency.</b> File content hits are validated against the file's current length + last-write time
/// (<see cref="FileContentEntry"/>); a changed or missing file is a miss, so external-process writes are seen
/// without relying on a watcher. On Windows every watched root has a <see cref="FileSystemWatcher"/> (which is
/// backed by <c>ReadDirectoryChangesW</c>): its Changed/Created/Deleted/Renamed events proactively evict cached
/// content and directory listings, and a buffer-overflow Error clears both caches. Directory listings are only
/// served while a covering watcher is active; on other platforms (or if a watcher cannot start) the directory
/// cache degrades to no caching and content still validates by stat. The cmdlets' own write paths call
/// <see cref="NotifyWrite"/>/<see cref="NotifyEntryChange"/> synchronously so a command's own output is visible to
/// the very next command (`echo x > f; cat f`, `cp a b; cat b`, `sed -i`, ...).</para>
/// <para>Keys are absolute normalized paths; every root/cwd therefore has its own entries. Reparse points /
/// symlinks bypass the content cache (their target can change without the path's own metadata changing).</para>
/// </summary>
internal sealed class WorkspaceCacheStore : IDisposable
{
    private const int MaxWatchedRoots = 8;
    private const int MaxDirectoryEntries = 4096;
    private const long DefaultMaxContentBytes = 64L * 1024 * 1024;
    private const int DefaultMaxFileBytes = 512 * 1024;

    private sealed class FileContentEntry
    {
        public required byte[] Bytes { get; init; }
        public required long Length { get; init; }
        public required long WriteTicks { get; init; }
        public LinkedListNode<string>? Node { get; set; }
    }

    private sealed class DirListingEntry
    {
        public required IReadOnlyList<CachedDirEntry> Entries { get; init; }
        public LinkedListNode<string>? Node { get; set; }
    }

    internal readonly record struct CacheStats(
        long ContentHits, long ContentMisses, long ContentBytes, long ContentEntries,
        long DirHits, long DirMisses, long DirEntries, long Watchers);

    private readonly object _lock = new();
    private readonly StringComparer _pathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private readonly Dictionary<string, FileContentEntry> _content = new();
    private readonly LinkedList<string> _contentOrder = new();
    private long _contentBytes;

    private readonly Dictionary<string, DirListingEntry> _dirs = new();
    private readonly LinkedList<string> _dirOrder = new();

    private readonly Dictionary<string, FileSystemWatcher> _watchers = new();
    private readonly LinkedList<string> _watcherOrder = new();

    private readonly bool _enabled;
    private readonly long _maxContentBytes;
    private readonly int _maxFileBytes;
    private readonly bool _watcherAllowed;
    private long _contentHits, _contentMisses, _dirHits, _dirMisses;

    internal WorkspaceCacheStore(bool enabled, long maxContentBytes, int maxFileBytes, bool allowWatcher)
    {
        _enabled = enabled;
        _maxContentBytes = Math.Max(0, maxContentBytes);
        _maxFileBytes = Math.Max(0, maxFileBytes);
        _watcherAllowed = allowWatcher;
    }

    internal static WorkspaceCacheStore FromEnvironment()
    {
        bool disabled = BashRuntime.IsHostConfigTruthy("PSBASH_NO_CACHE")
            || BashRuntime.IsHostConfigTruthy("PSBASH_WORKSPACE_CACHE_DISABLED");
        long maxBytes = DefaultMaxContentBytes;
        var maxRaw = Environment.GetEnvironmentVariable("PSBASH_WORKSPACE_CACHE_BYTES");
        if (long.TryParse(maxRaw, out var parsed) && parsed >= 0) maxBytes = parsed;
        int maxFile = DefaultMaxFileBytes;
        var fileRaw = Environment.GetEnvironmentVariable("PSBASH_WORKSPACE_CACHE_FILE_BYTES");
        if (int.TryParse(fileRaw, out var pf) && pf >= 0) maxFile = pf;
        return new WorkspaceCacheStore(!disabled, maxBytes, maxFile, allowWatcher: true);
    }

    private bool Enabled => _enabled && _maxContentBytes > 0;

    // ───────────────────────────── content ─────────────────────────────

    /// <summary>
    /// Returns a read-only stream over cached file bytes when the file is a small regular file and matches the
    /// cached metadata; null otherwise (the caller opens the file normally and keeps exact error/streaming behavior).
    /// </summary>
    public Stream? TryOpenRead(string path)
    {
        if (!Enabled || _maxFileBytes <= 0) return null;
        string key = Normalize(path);
        // Fast path (zero-syscall watched hit): when a ReadDirectoryChangesW watcher covers
        // the path, its Changed/Created/Deleted/Renamed events already evict stale entries, so a cached
        // file needs no per-read FileInfo/stat validation. Misses (and unwatched roots) still stat below.
        byte[]? cached = null;
        lock (_lock)
        {
            if (_content.TryGetValue(key, out var watchedHit) && IsCoveredByWatcherLocked(key))
            {
                TouchContentLocked(key, watchedHit);
                _contentHits++;
                cached = watchedHit.Bytes;
            }
        }
        if (cached is not null) return new MemoryStream(cached, writable: false);

        if (!TryStat(path, out long length, out long writeTicks, out bool skip))
        {
            lock (_lock) { _contentMisses++; }
            return null;
        }
        if (skip || length > _maxFileBytes)
        {
            lock (_lock) { _contentMisses++; }
            return null;
        }

        lock (_lock)
        {
            if (_content.TryGetValue(key, out var hit) && hit.Length == length && hit.WriteTicks == writeTicks)
            {
                TouchContentLocked(key, hit);
                _contentHits++;
                cached = hit.Bytes;
            }
            else
            {
                _contentMisses++;
            }
        }
        if (cached is not null) return new MemoryStream(cached, writable: false);

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 8192, FileOptions.SequentialScan);
            if (fs.Length > _maxFileBytes) return null;
            int expected = (int)Math.Min(length, _maxFileBytes);
            var bytes = new byte[expected];
            int total = 0, read;
            while (total < expected && (read = fs.Read(bytes, total, expected - total)) > 0) total += read;
            if (total != expected) return null;
            // A writer may have changed the file while we read it: never cache (or return) a torn snapshot.
            if (!TryStat(path, out long afterLen, out long afterTicks, out bool skipAfter)
                || skipAfter || afterLen != length || afterTicks != writeTicks)
                return null;
            if (bytes.Length <= _maxFileBytes)
            {
                lock (_lock)
                {
                    if (_contentBytes + bytes.Length <= _maxContentBytes || bytes.Length <= _maxContentBytes)
                        StoreContentLocked(key, bytes, length, writeTicks);
                }
            }
            return new MemoryStream(bytes, writable: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The caller's normal open path produces the exact error and message.
            return null;
        }
    }

    private static bool TryStat(string path, out long length, out long writeTicks, out bool skip)
    {
        length = 0;
        writeTicks = 0;
        skip = false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            var attrs = info.Attributes;
            if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                skip = true;
                return true;
            }
            if (!OperatingSystem.IsWindows())
            {
                try { if (info.LinkTarget is not null) { skip = true; return true; } }
                catch { /* treat as regular */ }
            }
            length = info.Length;
            writeTicks = info.LastWriteTimeUtc.Ticks;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void StoreContentLocked(string key, byte[] bytes, long length, long writeTicks)
    {
        if (bytes.Length > _maxFileBytes || bytes.Length > _maxContentBytes) return;
        if (_content.TryGetValue(key, out var existing))
        {
            _contentBytes -= existing.Length;
            _content.Remove(key);
            if (existing.Node is not null) _contentOrder.Remove(existing.Node);
        }
        while (_contentOrder.Last is { } last && _contentBytes + bytes.Length > _maxContentBytes)
        {
            var evictKey = last.Value;
            _contentOrder.RemoveLast();
            if (_content.Remove(evictKey, out var evicted)) _contentBytes -= evicted.Length;
        }
        if (_contentBytes + bytes.Length > _maxContentBytes) return;
        var entry = new FileContentEntry
        {
            Bytes = bytes,
            Length = length,
            WriteTicks = writeTicks,
            Node = _contentOrder.AddFirst(key),
        };
        _content[key] = entry;
        _contentBytes += bytes.Length;
    }

    private void TouchContentLocked(string key, FileContentEntry entry)
    {
        if (entry.Node is null) return;
        _contentOrder.Remove(entry.Node);
        entry.Node = _contentOrder.AddFirst(key);
    }

    // ───────────────────────────── directory listings ─────────────────────────────

    /// <summary>
    /// Cached directory listing builder. <paramref name="build"/> runs only on a miss (and is always used when no
    /// watcher can cover the directory, e.g. on non-Windows or an unwatched root).
    /// </summary>
    public IReadOnlyList<CachedDirEntry> GetDirectoryListing(
        string dir, Func<IReadOnlyList<CachedDirEntry>> build, out bool fromCache)
    {
        fromCache = false;
        if (!_enabled) return build();
        string key = NormalizeDirectory(dir);
        // Common path: an already-watched root and a cached listing — one lock, no builder call.
        lock (_lock)
        {
            if (_dirs.TryGetValue(key, out var hit) && IsCoveredByWatcherLocked(key))
            {
                if (hit.Node is not null)
                {
                    _dirOrder.Remove(hit.Node);
                    hit.Node = _dirOrder.AddFirst(key);
                }
                _dirHits++;
                fromCache = true;
                return hit.Entries;
            }
        }
        if (!EnsureWatcherCovers(key)) return build();
        lock (_lock)
        {
            if (_dirs.TryGetValue(key, out var hit))
            {
                if (hit.Node is not null)
                {
                    _dirOrder.Remove(hit.Node);
                    hit.Node = _dirOrder.AddFirst(key);
                }
                _dirHits++;
                fromCache = true;
                return hit.Entries;
            }
            _dirMisses++;
        }
        var entries = build();
        lock (_lock)
        {
            if (IsCoveredByWatcherLocked(key)) StoreDirectoryLocked(key, entries);
        }
        return entries;
    }

    private void StoreDirectoryLocked(string key, IReadOnlyList<CachedDirEntry> entries)
    {
        if (_dirs.TryGetValue(key, out var existing))
        {
            if (existing.Node is not null) _dirOrder.Remove(existing.Node);
            _dirs.Remove(key);
        }
        while (_dirOrder.Last is { } last && _dirs.Count >= MaxDirectoryEntries)
        {
            var evictKey = last.Value;
            _dirOrder.RemoveLast();
            _dirs.Remove(evictKey);
        }
        if (_dirs.Count >= MaxDirectoryEntries) return;
        _dirs[key] = new DirListingEntry { Entries = entries, Node = _dirOrder.AddFirst(key) };
    }

    // ───────────────────────────── watchers (Windows ReadDirectoryChangesW) ─────────────────────────────

    private bool EnsureWatcherCovers(string dirKey)
    {
        if (!_watcherAllowed || !OperatingSystem.IsWindows()) return false;
        lock (_lock)
        {
            if (IsCoveredByWatcherLocked(dirKey)) return true;
        }
        string root = dirKey;
        try
        {
            if (!Directory.Exists(root)) return false;
            var watcher = new FileSystemWatcher(root)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                    | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                InternalBufferSize = 64 * 1024,
            };
            watcher.Changed += OnWatcherChanged;
            watcher.Created += OnWatcherCreated;
            watcher.Deleted += OnWatcherDeleted;
            watcher.Renamed += OnWatcherRenamed;
            watcher.Error += OnWatcherError;
            watcher.EnableRaisingEvents = true;
            lock (_lock)
            {
                if (_watchers.ContainsKey(root))
                {
                    watcher.Dispose();
                    return true;
                }
                while (_watcherOrder.Last is { } last && _watchers.Count >= MaxWatchedRoots)
                {
                    var evictKey = last.Value;
                    _watcherOrder.RemoveLast();
                    if (_watchers.Remove(evictKey, out var oldWatcher))
                    {
                        try { oldWatcher.Dispose(); } catch { /* best effort */ }
                    }
                    // Without a watcher its cached listings could go stale: drop them (content still validates by stat).
                    RemoveDirectoryCacheUnderLocked(evictKey);
                }
                _watchers[root] = watcher;
                _watcherOrder.AddFirst(root);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException
                                       or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private bool IsCoveredByWatcherLocked(string pathKey)
    {
        foreach (var root in _watchers.Keys)
        {
            if (IsSameOrUnder(pathKey, root)) return true;
        }
        return false;
    }

    private bool IsSameOrUnder(string candidate, string root)
    {
        if (_pathComparer.Equals(candidate, root)) return true;
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private void OnWatcherChanged(object sender, FileSystemEventArgs e)
    {
        if (!_enabled || string.IsNullOrEmpty(e.FullPath)) return;
        lock (_lock)
        {
            string key = Normalize(e.FullPath);
            RemoveContentKeyLocked(key);
            if (RemoveDirKeyLocked(key)) { /* directory metadata changed */ }
        }
    }

    private void OnWatcherCreated(object sender, FileSystemEventArgs e) => HandleEntryEvent(e.FullPath, null);
    private void OnWatcherDeleted(object sender, FileSystemEventArgs e) => HandleEntryEvent(e.FullPath, null);

    private void OnWatcherRenamed(object sender, RenamedEventArgs e)
    {
        HandleEntryEvent(e.OldFullPath, null);
        HandleEntryEvent(e.FullPath, null);
    }

    private void HandleEntryEvent(string fullPath, string? _)
    {
        if (!_enabled || string.IsNullOrEmpty(fullPath)) return;
        lock (_lock)
        {
            string key = Normalize(fullPath);
            RemoveContentUnderLocked(key);
            RemoveDirectoryCacheUnderLocked(key);
            if (ParentKey(key) is { } parent) RemoveDirKeyLocked(parent);
            // A file created/deleted in a directory whose listing is cached: drop that listing too (parent above).
            RemoveDirKeyLocked(key);
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        if (!_enabled) return;
        lock (_lock)
        {
            // Buffer overflow or a watcher failure can have missed changes: drop everything derived from a watched
            // tree; the watchers stay installed and repopulate lazily.
            _dirs.Clear();
            _dirOrder.Clear();
            _content.Clear();
            _contentOrder.Clear();
            _contentBytes = 0;
        }
    }

    // ───────────────────────────── invalidation (explicit, from write paths) ─────────────────────────────

    /// <summary>File content (or metadata) changed: drop the content and its directory's cached listing.</summary>
    public void NotifyWrite(string path)
    {
        if (!_enabled || string.IsNullOrEmpty(path)) return;
        string key = Normalize(path);
        lock (_lock)
        {
            RemoveContentKeyLocked(key);
            if (ParentKey(key) is { } parent) RemoveDirKeyLocked(parent);
        }
    }

    /// <summary>A file/directory appeared, vanished, or was renamed: drop content under it, its listing and all
    /// ancestor listings.</summary>
    public void NotifyEntryChange(string path)
    {
        if (!_enabled || string.IsNullOrEmpty(path)) return;
        string key = Normalize(path);
        lock (_lock)
        {
            RemoveContentUnderLocked(key);
            RemoveDirectoryCacheUnderLocked(key);
            var cur = ParentKey(key);
            while (cur is not null)
            {
                RemoveDirKeyLocked(cur);
                var next = ParentKey(cur);
                if (next == cur) break;
                cur = next;
            }
        }
    }

    public void NotifyWrite(string path, bool createdOrDeleted)
    {
        if (createdOrDeleted) NotifyEntryChange(path);
        else NotifyWrite(path);
    }

    public void NotifyTree(string path) => NotifyEntryChange(path);

    public void Clear()
    {
        lock (_lock)
        {
            DisposeWatchersLocked();
            _content.Clear();
            _contentOrder.Clear();
            _contentBytes = 0;
            _dirs.Clear();
            _dirOrder.Clear();
        }
    }

    private void RemoveContentKeyLocked(string key)
    {
        if (_content.Remove(key, out var entry))
        {
            _contentBytes -= entry.Length;
            if (entry.Node is not null) _contentOrder.Remove(entry.Node);
        }
    }

    private void RemoveContentUnderLocked(string root)
    {
        if (string.IsNullOrEmpty(root)) return;
        List<string>? victims = null;
        foreach (var key in _content.Keys)
        {
            if (IsSameOrUnder(key, root))
                (victims ??= new List<string>()).Add(key);
        }
        if (victims is null) return;
        foreach (var key in victims) RemoveContentKeyLocked(key);
    }

    private bool RemoveDirKeyLocked(string key)
    {
        if (!_dirs.Remove(key, out var entry)) return false;
        if (entry.Node is not null) _dirOrder.Remove(entry.Node);
        return true;
    }

    private void RemoveDirectoryCacheUnderLocked(string root)
    {
        if (string.IsNullOrEmpty(root)) return;
        List<string>? victims = null;
        foreach (var key in _dirs.Keys)
        {
            if (IsSameOrUnder(key, root))
                (victims ??= new List<string>()).Add(key);
        }
        if (victims is null) return;
        foreach (var key in victims) RemoveDirKeyLocked(key);
    }

    private void DisposeWatchersLocked()
    {
        foreach (var watcher in _watchers.Values)
        {
            try { watcher.EnableRaisingEvents = false; watcher.Dispose(); } catch { /* best effort */ }
        }
        _watchers.Clear();
        _watcherOrder.Clear();
    }

    // ───────────────────────────── stats / test seam ─────────────────────────────

    internal CacheStats Stats
    {
        get
        {
            lock (_lock)
            {
                return new CacheStats(
                    _contentHits, _contentMisses, _contentBytes, _content.Count,
                    _dirHits, _dirMisses, _dirs.Count, _watchers.Count);
            }
        }
    }

    internal long WatchedRoots
    {
        get { lock (_lock) return _watchers.Count; }
    }

    public void Dispose()
    {
        lock (_lock) DisposeWatchersLocked();
    }

    // ───────────────────────────── paths ─────────────────────────────

    private static string Normalize(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch { full = path; }
        return OperatingSystem.IsWindows() && full.Length > 3
            ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            : full;
    }

    private static string NormalizeDirectory(string path)
    {
        var full = Normalize(path);
        if (OperatingSystem.IsWindows() && full.Length is 2 && full[1] == ':') return full + "\\";
        var root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) && string.Equals(full, root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase)
            && OperatingSystem.IsWindows())
            return root;
        return full;
    }

    private static string? ParentKey(string key)
    {
        string? parent;
        try { parent = Path.GetDirectoryName(key); }
        catch { return null; }
        if (string.IsNullOrEmpty(parent)) return null;
        var normalized = Normalize(parent);
        return normalized.Length == 0 ? null : normalized;
    }
}

/// <summary>Process-wide workspace cache used by <see cref="BashFileSystem"/> and the tree walkers.</summary>
internal static class WorkspaceCache
{
    internal static readonly WorkspaceCacheStore Default = WorkspaceCacheStore.FromEnvironment();

    public static Stream? TryOpenRead(string path) => Default.TryOpenRead(path);

    public static IReadOnlyList<CachedDirEntry> GetDirectoryListing(
        string dir, Func<IReadOnlyList<CachedDirEntry>> build, out bool fromCache)
        => Default.GetDirectoryListing(dir, build, out fromCache);

    public static void NotifyWrite(string path) => Default.NotifyWrite(path);
    public static void NotifyWrite(string path, bool createdOrDeleted) => Default.NotifyWrite(path, createdOrDeleted);
    public static void NotifyEntryChange(string path) => Default.NotifyEntryChange(path);
    public static void NotifyTree(string path) => Default.NotifyTree(path);
}
