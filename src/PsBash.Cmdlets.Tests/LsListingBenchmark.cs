using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Opt-in measurement (<c>LS_BENCH_PSBASH=1</c>; not <c>PSBASH_*</c>, which the test assembly scrubs): wall time of
/// <c>ls</c> (plain, <c>-l</c>, <c>-n</c>, <c>-lc</c>) and <c>find</c> (plain, <c>-ls</c>) over a directory of 2,000 and
/// 10,000 empty files, objects collected (no formatting). Prints one <c>LSBENCH</c> line per case, asserts nothing; the
/// guards are <c>LsNativeOwnerTests</c>.
/// </summary>
public class LsListingBenchmark : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;
    private readonly ITestOutputHelper _out;

    public LsListingBenchmark(SharedPwshFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _out = output;
    }

    public static TheoryData<string, int> Cases()
    {
        var d = new TheoryData<string, int>();
        foreach (var n in new[] { 2000, 10000 })
            foreach (var c in new[] { "ls", "ls -l", "ls -n", "ls -lc", "find", "find -ls" })
                d.Add(c, n);
        return d;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Measure(string command, int count)
    {
        if (Environment.GetEnvironmentVariable("LS_BENCH_PSBASH") != "1") return;
        var dir = Path.Combine(Path.GetTempPath(), "psbash-lsbench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(dir, $"file-{i:D5}.txt"), "");
            var path = dir.Replace('\\', '/');
            var parts = command.Split(' ', 2);
            var flags = parts.Length > 1 ? parts[1] : "";
            var script = parts[0] == "ls"
                ? $"@(Invoke-BashLs {flags} '{path}').Count"
                : $"@(Invoke-BashFind '{path}' {flags}).Count";
            var pwsh = _fixture.AcquireFresh();
            // Warm the code paths on a separate small directory, so nothing cached about THIS one helps the measurement.
            var warm = Path.Combine(dir, "..", Path.GetFileName(dir) + "-warm");
            Directory.CreateDirectory(warm);
            for (int i = 0; i < 5; i++) File.WriteAllText(Path.Combine(warm, $"w{i}"), "");
            var warmPath = Path.GetFullPath(warm).Replace('\\', '/');
            pwsh.AddScript($"Invoke-BashLs -lc '{warmPath}' | Out-Null; Invoke-BashFind '{warmPath}' -ls | Out-Null").Invoke();
            Directory.Delete(warm, recursive: true);
            pwsh.Commands.Clear();
            var sw = Stopwatch.StartNew();
            var n = pwsh.AddScript(script).Invoke();
            sw.Stop();
            pwsh.Commands.Clear();
            var line = $"LSBENCH os={(OperatingSystem.IsWindows() ? "windows" : "unix")} cmd=\"{command}\" entries={count} " +
                       $"emitted={n[0]} ms={sw.Elapsed.TotalMilliseconds:F0} perEntryUs={sw.Elapsed.TotalMilliseconds * 1000 / count:F1}";
            _out.WriteLine(line);
            Console.WriteLine(line);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
