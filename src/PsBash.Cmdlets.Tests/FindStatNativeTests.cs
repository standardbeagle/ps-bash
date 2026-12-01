using System.Diagnostics;
using System.Globalization;
using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <see cref="FindStat"/> reads a Unix entry's stat facts in-process (<c>stat(2)</c>/<c>lstat(2)</c> through
/// <see cref="PsBash.Core.Platform.PosixStat"/>) instead of spawning <c>stat -c</c> once per entry, which served
/// <c>find</c>'s stat predicates and <c>-printf</c>/<c>-ls</c>, <c>ls -c</c> and <c>ls -n</c>.
/// Oracle: GNU <c>stat -c</c> (with and without <c>-L</c>) on the same entries — the very child it replaces.
/// REGRESSION: a process per visited entry made <c>find -ls</c> over 10,000 files take 10+ s.
/// </summary>
[Collection(WallClockBoundCollection.Name)] // its per-entry guard is a wall-clock bound: measured alone, not beside the parallel classes
public class FindStatNativeTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly string _dir;
    private readonly SharedPwshFixture _fixture;

    public FindStatNativeTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), "psbash-findstat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static string Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(10_000);
        return o.Trim();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryEntry_HasTheFactsStatPrints(bool following)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()) return; // the oracle's format is GNU stat's
        var file = Path.Combine(_dir, "plain.txt");
        File.WriteAllText(file, new string('x', 5000));
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        File.CreateSymbolicLink(Path.Combine(_dir, "link"), "plain.txt");
        Run("ln", file, Path.Combine(_dir, "hard.txt"));
        Run("mkfifo", Path.Combine(_dir, "fifo"));

        foreach (var name in new[] { "plain.txt", "sub", "link", "hard.txt", "fifo" })
        {
            var path = Path.Combine(_dir, name);
            var s = new FindStat();
            Assert.True(FindStat.TryReadNative(s, path, following), name);

            var args = new List<string> { "-c", "%f|%u|%g|%U|%G|%i|%h|%b|%B|%Z|%d|%s" };
            if (following) args.Add("-L");
            args.Add(path);
            var f = Run("stat", args.ToArray()).Split('|');
            int raw = int.Parse(f[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            Assert.Equal(raw & 0xFFF, s.Mode);
            Assert.Equal((raw & 0xF000) switch { 0x4000 => 'd', 0xA000 => 'l', 0x1000 => 'p', _ => 'f' }, s.TypeChar);
            Assert.Equal(long.Parse(f[1]), s.Uid);
            Assert.Equal(long.Parse(f[2]), s.Gid);
            Assert.Equal(f[3], s.User);
            Assert.Equal(f[4], s.Group);
            Assert.Equal(ulong.Parse(f[5]), s.Inode);
            Assert.Equal(uint.Parse(f[6]), s.Nlink);
            Assert.Equal(long.Parse(f[7]) * long.Parse(f[8]) / 1024, s.BlocksK);
            Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(long.Parse(f[9])).LocalDateTime,
                s.Ctime.AddTicks(-(s.Ctime.Ticks % TimeSpan.TicksPerSecond)));
            Assert.Equal(ulong.Parse(f[10]), s.Device);
            Assert.Equal(long.Parse(f[11]), s.Size);
        }
    }

    /// <summary>find -ls, ls -n and ls -lc over 1,000 entries: a process per entry (>= ~1 ms each) cannot fit the
    /// bound; 1,000 stat calls take a few ms. A guard against the per-entry child returning, not a benchmark.</summary>
    [Theory]
    [InlineData("Invoke-BashFind '{0}' -ls")]
    [InlineData("Invoke-BashLs -n '{0}'")]
    [InlineData("Invoke-BashLs -lc '{0}'")]
    public void AThousandEntries_DoNotSpawnAProcessEach(string script)
    {
        if (OperatingSystem.IsWindows()) return;
        for (int i = 0; i < 1000; i++) File.WriteAllText(Path.Combine(_dir, $"f{i:D4}"), "");
        var pwsh = _fixture.AcquireFresh();
        var text = string.Format(CultureInfo.InvariantCulture, script, _dir.Replace("'", "''"));
        pwsh.AddScript(text + " | Out-Null").Invoke(); // warm the cmdlet and the name cache
        pwsh.Commands.Clear();
        var sw = Stopwatch.StartNew();
        var n = pwsh.AddScript($"@({text}).Count").Invoke();
        sw.Stop();
        pwsh.Commands.Clear();
        Assert.True((int)n[0].BaseObject >= 1000);
        Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(900),
            $"{text} over 1,000 entries took {sw.Elapsed.TotalMilliseconds:F0} ms — a per-entry process is back?");
    }
}
