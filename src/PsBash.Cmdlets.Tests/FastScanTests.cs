using System.Management.Automation;
using PsBash.Cmdlets.Args;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>Tree searches read ahead on several threads and, on Windows, believe the directory listing (<c>--no-index</c> does not).</summary>
public sealed class FastScanTests : IClassFixture<SharedPwshFixture>, IDisposable
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "psb-scan-" + Guid.NewGuid().ToString("N")[..12]);

    public FastScanTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-1));
        return path;
    }

    private string[] Run(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript($"Push-Location '{_dir.Replace("'", "''")}'; try {{ {script} }} finally {{ Pop-Location }}").Invoke();
        pwsh.Commands.Clear();
        var errors = pwsh.Streams.Error.ToArray();
        pwsh.Streams.ClearStreams();
        Assert.True(errors.Length == 0, string.Join("; ", errors.Select(e => e.ToString())));
        return result.Select(o => (o?.Properties["BashText"]?.Value ?? o)?.ToString()?.TrimEnd('\n') ?? "").ToArray();
    }

    private static ListedStamp Listed(string path)
    {
        var info = new FileInfo(path);
        return new(info.Length, info.LastWriteTimeUtc.Ticks, info.Attributes);
    }

    private static string? Text(Stream? stream)
    {
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void Cache_WithAListingStamp_AnswersWithoutTouchingTheFile_AndWithoutOneAsksIt()
    {
        if (!OperatingSystem.IsWindows()) return;   // only there do listings carry details
        var path = Write("a.txt", "old");
        var cache = new WorkspaceCacheStore(true, 1 << 20, 4096);
        var listed = Listed(path);
        Assert.Equal("old", Text(cache.TryOpenRead(path, listed)));
        File.WriteAllText(path, "newer");
        Assert.Equal("old", Text(cache.TryOpenRead(path, listed)));   // the documented trade-off
        Assert.Equal("newer", Text(cache.TryOpenRead(path)));         // --no-index
    }

    [Fact]
    public void Cache_AListingThatAlreadyLags_NeverServesOldBytes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Write("log.txt", "one");
        var lagging = Listed(path);
        Write("log.txt", "one two");   // the listing still says 3 bytes
        var cache = new WorkspaceCacheStore(true, 1 << 20, 4096);
        Assert.Equal("one two", Text(cache.TryOpenRead(path, lagging)));
        Write("log.txt", "one two three");
        Assert.Equal("one two three", Text(cache.TryOpenRead(path, lagging)));
    }

    [Fact]
    public void OrderedParallel_KeepsOrder_ReportsErrorsInPlace_AndStopsEarly()
    {
        int Work(int i)
        {
            Thread.Sleep(i % 3);
            return i == 50 ? throw new IOException("fifty") : i * 2;
        }
        var all = OrderedParallel.Select(Enumerable.Range(0, 200), Work).ToList();
        Assert.Equal(Enumerable.Range(0, 200), all.Select(o => o.Item));
        Assert.All(all.Where(o => o.Item != 50), o => Assert.Equal(o.Item * 2, o.Value));
        Assert.Equal("fifty", all[50].Error?.Message);

        int pulled = 0;
        _ = OrderedParallel.Select(Enumerable.Range(0, 100_000).Select(i => { pulled++; return i; }), i => i).Take(20).Count();
        Assert.True(pulled < 1000, $"read {pulled} items ahead");
    }

    [Theory]
    [InlineData("Invoke-BashRg -n needle .")]
    [InlineData("Invoke-BashGrep -rn needle .")]
    public void Search_FindsTheSameLinesInTheSameOrder_WithAndWithoutTheIndex(string command)
    {
        var expected = new List<string>();
        for (int d = 0; d < 40; d++)
            for (int f = 0; f < 5; f++)
            {
                // One file is past the read-ahead limit, one is binary (walked: skipped), one is empty.
                string body = (d, f) switch
                {
                    (3, 2) => new string('x', 300_000) + "\nneedle\n",
                    (4, 1) => "needle\0\n",
                    (5, 0) => "",
                    _ => "hay\nneedle\n",
                };
                Write($"d{d:00}/sub/f{f}.txt", body);
                if ((d, f) is not ((4, 1) or (5, 0))) expected.Add($"./d{d:00}/sub/f{f}.txt:2:needle");
            }

        Assert.Equal(expected, Run(command));                          // read
        Assert.Equal(expected, Run(command));                          // from the cache
        Assert.Equal(expected, Run(command + " --no-index"));
    }

    [Fact]
    public void TreeCommands_AcceptNoIndex_AndListTheSame()
    {
        for (int d = 0; d < 40; d++) Write($"d{d:00}/sub/f.txt", "12345");
        foreach (var command in new[] { "Invoke-BashFind . -type f -size -2 -print", "Invoke-BashDu -ab .", "Invoke-BashLs -lR .", "Invoke-BashTree ." })
        {
            var plain = Run(command);
            Assert.True(plain.Length >= 40, command);
            Assert.Equal(plain, Run(command + " --no-index"));
        }
    }

    [Fact]
    public void FindDelete_RemovesTheWholeTree()
    {
        for (int d = 0; d < 40; d++) Write($"gone/d{d:00}/sub/f.txt", "x");
        Run("Invoke-BashFind gone -delete");
        Assert.False(Directory.Exists(Path.Combine(_dir, "gone")));
    }

    [Fact]
    public void NoIndex_DoesNotChangeWhatAGnuAbbreviationMeans()
    {
        Assert.False(InvokeBashGrepCommand.ScanArgs(["--no-i", "x"]).HasError);   // still --no-ignore-case
        Assert.True(InvokeBashGrepCommand.ScanArgs(["--no-index", "x"]).Has(OptSpecSet.NoIndexName));
    }
}
