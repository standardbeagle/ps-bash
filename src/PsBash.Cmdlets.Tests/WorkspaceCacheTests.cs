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

    /// <summary>Writes a file that looks untouched for a minute, so the cache may keep it.</summary>
    private static void WriteSettled(string path, string text)
    {
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
    }

    private static WorkspaceCacheStore NewCache() => new(true, 1024 * 1024, 4096);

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
        WriteSettled(path, "alpha");
        var cache = new WorkspaceCacheStore(true, 1024 * 1024, 4096);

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
        WriteSettled(path, "12345");
        var cache = new WorkspaceCacheStore(true, 1024 * 1024, maxFileBytes: 4);
        Assert.Null(cache.TryOpenRead(path));
    }

    [Fact]
    public void ContentCache_RespectsTotalByteCap_EvictsLru()
    {
        var a = Path.Combine(_dir, "a.bin");
        var b = Path.Combine(_dir, "b.bin");
        WriteSettled(a, "aaaaaa");
        WriteSettled(b, "bbbbbb");
        var cache = new WorkspaceCacheStore(true, maxContentBytes: 10, maxFileBytes: 100);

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
        WriteSettled(f1, "one");
        WriteSettled(f2, "two");
        var cache = new WorkspaceCacheStore(true, 1024 * 1024, 4096);
        Assert.Equal("one", ReadAll(cache.TryOpenRead(f1)!));
        Assert.Equal("two", ReadAll(cache.TryOpenRead(f2)!));
    }

    [Fact]
    public void NotifyWrite_InvalidatesCachedContent()
    {
        var path = Path.Combine(_dir, "notify.txt");
        WriteSettled(path, "old");
        var cache = new WorkspaceCacheStore(true, 1024 * 1024, 4096);
        ReadAll(cache.TryOpenRead(path)!);
        // Same length, and the old time put back: only the notification tells.
        var old = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "new");
        File.SetLastWriteTimeUtc(path, old);
        cache.NotifyWrite(path);
        Assert.Equal("new", ReadAll(cache.TryOpenRead(path)!));
    }

    [Fact]
    public void ExternalRewrite_SameLength_IsSeenAtOnce()
    {
        var path = Path.Combine(_dir, "same-length.txt");
        WriteSettled(path, "old!");
        var cache = NewCache();
        ReadAll(cache.TryOpenRead(path)!);
        File.WriteAllText(path, "new!");
        Assert.Equal("new!", ReadAll(cache.TryOpenRead(path)!));
    }

    [Fact]
    public void JustWrittenFile_IsReadButNotKept()
    {
        var path = Path.Combine(_dir, "fresh.txt");
        File.WriteAllText(path, "one");
        var cache = NewCache();
        Assert.Equal("one", ReadAll(cache.TryOpenRead(path)!));
        Assert.Equal(0L, cache.Stats.ContentEntries);

        // The second write lands in the same timestamp tick.
        var tick = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "two");
        File.SetLastWriteTimeUtc(path, tick);
        Assert.Equal("two", ReadAll(cache.TryOpenRead(path)!));
    }

    [Fact]
    public void ZeroLengthFile_TakesTheNormalOpen()
    {
        var path = Path.Combine(_dir, "empty.txt");
        WriteSettled(path, "");
        Assert.Null(NewCache().TryOpenRead(path));
    }

    [Fact]
    public void ProcFile_ReadsItsContent()
    {
        if (!OperatingSystem.IsLinux()) return;
        // /proc files report length 0 and still have content.
        Assert.Null(NewCache().TryOpenRead("/proc/self/status"));
        Assert.Contains("Pid:", ReadAll(BashFileSystem.OpenRead("/proc/self/status")));
    }

    [Fact]
    public void PermissionChange_IsNotAnsweredFromTheCache()
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_dir, "private.txt");
        WriteSettled(path, "secret");
        var cache = NewCache();
        ReadAll(cache.TryOpenRead(path)!);
        var hits = cache.Stats.ContentHits;
        File.SetUnixFileMode(path, UnixFileMode.None);
        using var _ = cache.TryOpenRead(path);   // root may still read it
        Assert.Equal(hits, cache.Stats.ContentHits);
    }

    [Fact]
    public void DeletedFile_IsNotAnsweredFromTheCache()
    {
        var path = Path.Combine(_dir, "gone.txt");
        WriteSettled(path, "here");
        var cache = NewCache();
        ReadAll(cache.TryOpenRead(path)!);
        File.Delete(path);
        Assert.Null(cache.TryOpenRead(path));
    }

    [Fact]
    public void PathCase_FollowsTheFileSystem_WhenNotified()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(_dir, "Mixed.txt");
        WriteSettled(path, "x");
        var cache = NewCache();
        ReadAll(cache.TryOpenRead(path)!);
        cache.NotifyWrite(path.ToUpperInvariant());
        Assert.Equal(0L, cache.Stats.ContentEntries);
    }

    [Fact]
    public void NotifyEntryChange_DropsEverythingUnderADirectory()
    {
        var sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        Directory.CreateDirectory(sub + "-sibling");
        WriteSettled(Path.Combine(sub, "a.txt"), "a");
        WriteSettled(Path.Combine(sub + "-sibling", "b.txt"), "b");
        var cache = NewCache();
        ReadAll(cache.TryOpenRead(Path.Combine(sub, "a.txt"))!);
        ReadAll(cache.TryOpenRead(Path.Combine(sub + "-sibling", "b.txt"))!);
        cache.NotifyEntryChange(sub + Path.DirectorySeparatorChar);
        Assert.Equal(1L, cache.Stats.ContentEntries);
    }

    [Fact]
    public void TreeWalk_SeesAnotherProcessesNewFileAtOnce()
    {
        WriteSettled(Path.Combine(_dir, "first.txt"), "1");
        Assert.Single(BashFileSystem.GetDirectoryEntries(_dir));
        File.WriteAllText(Path.Combine(_dir, "second.txt"), "2");
        Assert.Equal(2, BashFileSystem.GetDirectoryEntries(_dir).Count);
    }
}
