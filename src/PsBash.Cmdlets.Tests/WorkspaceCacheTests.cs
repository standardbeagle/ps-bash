using System.IO;
using System.Linq;
using Xunit;

namespace PsBash.Cmdlets.Tests;

public sealed class WorkspaceCacheTests : IDisposable
{
    private readonly string _dir;

    public WorkspaceCacheTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "psb-cache-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static string ReadAll(Stream stream)
    {
        using (stream)
        using (var reader = new StreamReader(stream))
            return reader.ReadToEnd();
    }

    [Fact]
    public void ContentCache_ReadsFile_ThenSeesExternalRewrite()
    {
        var path = Path.Combine(_dir, "a.txt");
        File.WriteAllText(path, "alpha");
        using var cache = new WorkspaceCacheStore(true, 1024 * 1024, 4096, allowWatcher: false);

        Assert.Equal("alpha", ReadAll(cache.TryOpenRead(path)!));
        var hits = cache.Stats.ContentHits;
        Assert.Equal("alpha", ReadAll(cache.TryOpenRead(path)!));
        Assert.True(cache.Stats.ContentHits > hits);

        File.WriteAllText(path, "beta-longer");
        Assert.Equal("beta-longer", ReadAll(cache.TryOpenRead(path)!));
    }

    [Fact]
    public void ContentCache_OversizedFile_BypassesCache()
    {
        var path = Path.Combine(_dir, "large.txt");
        File.WriteAllText(path, "12345");
        using var cache = new WorkspaceCacheStore(true, 1024 * 1024, maxFileBytes: 4, allowWatcher: false);
        Assert.Null(cache.TryOpenRead(path));
    }

    [Fact]
    public void ContentCache_RespectsTotalByteCap_EvictsLru()
    {
        var a = Path.Combine(_dir, "a.bin");
        var b = Path.Combine(_dir, "b.bin");
        File.WriteAllText(a, "aaaaaa");
        File.WriteAllText(b, "bbbbbb");
        using var cache = new WorkspaceCacheStore(true, maxContentBytes: 10, maxFileBytes: 100, allowWatcher: false);

        ReadAll(cache.TryOpenRead(a)!);
        ReadAll(cache.TryOpenRead(b)!);
        Assert.Equal(1L, cache.Stats.ContentEntries);

        var missesBefore = cache.Stats.ContentMisses;
        ReadAll(cache.TryOpenRead(a)!);
        Assert.True(cache.Stats.ContentMisses > missesBefore);
    }

    [Fact]
    public void ContentCache_IsolatedByAbsolutePath()
    {
        var d1 = Path.Combine(_dir, "one");
        var d2 = Path.Combine(_dir, "two");
        Directory.CreateDirectory(d1);
        Directory.CreateDirectory(d2);
        var f1 = Path.Combine(d1, "same.txt");
        var f2 = Path.Combine(d2, "same.txt");
        File.WriteAllText(f1, "one");
        File.WriteAllText(f2, "two");
        using var cache = new WorkspaceCacheStore(true, 1024 * 1024, 4096, allowWatcher: false);
        Assert.Equal("one", ReadAll(cache.TryOpenRead(f1)!));
        Assert.Equal("two", ReadAll(cache.TryOpenRead(f2)!));
    }

    [Fact]
    public void NotifyWrite_InvalidatesCachedContent()
    {
        var path = Path.Combine(_dir, "notify.txt");
        File.WriteAllText(path, "old");
        using var cache = new WorkspaceCacheStore(true, 1024 * 1024, 4096, allowWatcher: false);
        ReadAll(cache.TryOpenRead(path)!);
        File.WriteAllText(path, "new");
        cache.NotifyWrite(path);
        Assert.Equal("new", ReadAll(cache.TryOpenRead(path)!));
    }

    [Fact]
    public void DirectoryCache_InvalidatedByWatcherOnWindows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(_dir, "watch");
        Directory.CreateDirectory(dir);
        using var cache = new WorkspaceCacheStore(true, 1024 * 1024, 4096, allowWatcher: true);
        IReadOnlyList<CachedDirEntry> Build(string d) => Directory.GetFileSystemEntries(d)
            .Select(p => new CachedDirEntry(Path.GetFileName(p), p, Directory.Exists(p), false)).ToList();

        var first = cache.GetDirectoryListing(dir, () => Build(dir), out var firstHit);
        Assert.False(firstHit);
        Assert.Empty(first);
        var second = cache.GetDirectoryListing(dir, () => Build(dir), out var secondHit);
        Assert.True(secondHit);
        Assert.Empty(second);

        File.WriteAllText(Path.Combine(dir, "new.txt"), "x");
        bool saw = false;
        for (int i = 0; i < 60 && !saw; i++)
        {
            var entries = cache.GetDirectoryListing(dir, () => Build(dir), out _);
            if (entries.Any(e => e.Name == "new.txt")) saw = true;
            else Thread.Sleep(50);
        }
        Assert.True(saw, "the Windows directory watcher did not invalidate the cached listing");
    }
}
