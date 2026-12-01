using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Opt-in measurement (<c>LS_BENCH_PSBASH=1</c>; not <c>PSBASH_*</c>, which the test assembly scrubs): wall time of <c>Invoke-BashLs</c> over a directory of 2,000 and 10,000
/// empty files, objects collected (no formatting). Prints, asserts nothing; the guard is
/// <see cref="LsNativeOwnerTests.ListingAThousandEntries_DoesNotSpawnAProcessPerEntry"/>.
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

    [Theory]
    [InlineData(2000)]
    [InlineData(10000)]
    public void Measure(int count)
    {
        if (Environment.GetEnvironmentVariable("LS_BENCH_PSBASH") != "1") return;
        var dir = Path.Combine(Path.GetTempPath(), "psbash-lsbench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(dir, $"file-{i:D5}.txt"), "");
            var pwsh = _fixture.AcquireFresh();
            pwsh.AddScript("Invoke-BashLs '/' | Out-Null").Invoke(); // warm
            pwsh.Commands.Clear();
            var sw = Stopwatch.StartNew();
            var n = pwsh.AddScript($"@(Invoke-BashLs '{dir}').Count").Invoke();
            sw.Stop();
            pwsh.Commands.Clear();
            var line = $"LSBENCH entries={count} emitted={n[0]} ms={sw.Elapsed.TotalMilliseconds:F0} " +
                       $"perEntryUs={sw.Elapsed.TotalMilliseconds * 1000 / count:F1}";
            _out.WriteLine(line);
            Console.WriteLine(line);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
