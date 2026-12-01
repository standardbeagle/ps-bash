using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Opt-in measurement (<c>PERENTRY_BENCH=1</c>; not <c>PSBASH_*</c>, which the test assembly scrubs) of the commands
/// that used to pay a process spawn per operand, per file pair or per process: <c>stat</c> over N operands,
/// <c>cp -a src/. dst</c> re-run onto an identical copy (every pair passes the size+mtime prefilter and asks
/// "same inode?"), and <c>ps -e</c>/<c>ps aux</c> (a <c>getent passwd</c> child per process). Prints one
/// <c>PEBENCH</c> line per case and asserts nothing; the guards live with each command's tests.
/// </summary>
public class PerEntryBenchmark : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;
    private readonly ITestOutputHelper _out;

    public PerEntryBenchmark(SharedPwshFixture fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _out = output;
    }

    private static bool Enabled => Environment.GetEnvironmentVariable("PERENTRY_BENCH") == "1";

    private void Report(string cmd, int entries, object emitted, TimeSpan t)
    {
        var line = $"PEBENCH os={(OperatingSystem.IsWindows() ? "windows" : "unix")} cmd=\"{cmd}\" entries={entries} " +
                   $"emitted={emitted} ms={t.TotalMilliseconds:F0} perEntryUs={t.TotalMilliseconds * 1000 / Math.Max(1, entries):F1}";
        _out.WriteLine(line);
        Console.WriteLine(line);
    }

    private static string MakeDir(int count)
    {
        var dir = Path.Combine(Path.GetTempPath(), "psbash-pebench-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        for (int i = 0; i < count; i++) File.WriteAllText(Path.Combine(dir, $"file-{i:D5}.txt"), "x");
        return dir;
    }

    private (object Count, TimeSpan Elapsed) Time(string warm, string script)
    {
        var pwsh = _fixture.AcquireFresh();
        pwsh.AddScript(warm).Invoke();
        pwsh.Commands.Clear();
        var sw = Stopwatch.StartNew();
        var n = pwsh.AddScript(script).Invoke();
        sw.Stop();
        pwsh.Commands.Clear();
        return (n.Count > 0 ? n[0]?.BaseObject ?? "" : "", sw.Elapsed);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    public void Stat(int count)
    {
        if (!Enabled) return;
        var dir = MakeDir(count);
        var warm = MakeDir(3);
        try
        {
            var p = dir.Replace('\\', '/');
            foreach (var fmt in new[] { "-c '%n %i %U %G %h'", "" })
            {
                var (n, t) = Time(
                    $"Set-Location '{warm}'; Invoke-BashStat {fmt} file-00000.txt file-00001.txt | Out-Null",
                    $"Set-Location '{p}'; $a = @(Get-ChildItem -Name); @(Invoke-BashStat {fmt} @a).Count");
                Report($"stat {fmt}".Trim(), count, n, t);
            }
        }
        finally
        {
            try { Directory.Delete(dir, true); Directory.Delete(warm, true); } catch { /* best effort */ }
        }
    }

    [Theory]
    [InlineData(1000)]
    public void CpArchiveRerun(int count)
    {
        if (!Enabled) return;
        var src = MakeDir(count);
        var dst = src + "-dst";
        var warm = MakeDir(3);
        try
        {
            var s = src.Replace('\\', '/');
            var d = dst.Replace('\\', '/');
            var w = warm.Replace('\\', '/');
            // First copy lays down the identical tree; the timed run is the re-run onto it.
            var (n, t) = Time(
                $"Invoke-BashCp -a '{w}/.' '{w}-dst' | Out-Null; Invoke-BashCp -a '{w}/.' '{w}-dst' | Out-Null; " +
                $"Invoke-BashCp -a '{s}/.' '{d}' | Out-Null",
                $"Invoke-BashCp -a '{s}/.' '{d}' | Out-Null; $global:LASTEXITCODE");
            Report("cp -a src/. dst (re-run)", count, n, t);
        }
        finally
        {
            try { Directory.Delete(src, true); Directory.Delete(dst, true); Directory.Delete(warm, true); Directory.Delete(warm + "-dst", true); }
            catch { /* best effort */ }
        }
    }

    /// <summary>The identity question alone (what cp/mv/ln/tar/backup ask per file pair), over identical copies.</summary>
    [Theory]
    [InlineData(1000)]
    public void SameFilePairs(int count)
    {
        if (!Enabled) return;
        var src = MakeDir(count);
        var dst = src + "-dst";
        try
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src))
            {
                var d = Path.Combine(dst, Path.GetFileName(f));
                File.Copy(f, d);
                File.SetLastWriteTimeUtc(d, File.GetLastWriteTimeUtc(f));
            }
            var files = Directory.GetFiles(src);
            FileIdentity.SameFileFollowingLinks(files[0], Path.Combine(dst, Path.GetFileName(files[0])));
            int same = 0;
            var sw = Stopwatch.StartNew();
            foreach (var f in files)
                if (FileIdentity.SameFileFollowingLinks(f, Path.Combine(dst, Path.GetFileName(f)))) same++;
            sw.Stop();
            Report("SameFileFollowingLinks (identical copies)", count, same, sw.Elapsed);
        }
        finally
        {
            try { Directory.Delete(src, true); Directory.Delete(dst, true); } catch { /* best effort */ }
        }
    }

    [Theory]
    [InlineData("-e")]
    [InlineData("aux")]
    public void Ps(string args)
    {
        if (!Enabled) return;
        var procs = Process.GetProcesses().Length;
        var (n, t) = Time("Invoke-BashPs -e | Out-Null", $"@(Invoke-BashPs {args}).Count");
        Report($"ps {args}", procs, n, t);
    }
}
