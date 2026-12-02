using System.Diagnostics;
using System.Management.Automation;
using PsBash.Core.Platform;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// <c>ls</c> reads each entry's owner, group, link count, numeric ids and device/fifo/socket type in-process
/// (<see cref="PosixStat"/> + <see cref="AccountNames"/>) instead of spawning <c>stat -c</c> once per entry.
/// Oracle: GNU <c>stat -c '%h %u %g %U %G %F'</c> on the same entries — the facts the per-entry child used to print.
/// REGRESSION (BeagleTerm, WSL): a 2,162-entry <c>/tmp</c> took 26.7 s to list, ~12 ms of process spawn per entry.
/// </summary>
public class LsNativeOwnerTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly string _dir;
    private readonly SharedPwshFixture _fixture;

    public LsNativeOwnerTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), "psbash-lsown-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private List<PSObject> Ls(string args)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript($"Invoke-BashLs {args} '{_dir.Replace("'", "''")}'").Invoke();
        pwsh.Commands.Clear();
        return result.Where(o => o?.TypeNames.Contains("PsBash.LsEntry") == true).ToList();
    }

    private static string Run(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(PsBash.Testing.HangGuard.LimitMs);
        return o.Trim();
    }

    [Fact]
    public void AccountNames_MatchId_ForTheCurrentUser()
    {
        if (OperatingSystem.IsWindows()) return;
        var uid = uint.Parse(Run("id", "-u"));
        var gid = uint.Parse(Run("id", "-g"));
        Assert.True(AccountNames.TryUserName(uid, out var user));
        Assert.Equal(Run("id", "-un"), user);
        Assert.True(AccountNames.TryGroupName(gid, out var group));
        Assert.Equal(Run("id", "-gn"), group);
    }

    [Fact]
    public void AccountNames_UnknownId_IsAMiss_NotAThrow()
    {
        if (OperatingSystem.IsWindows()) return;
        Assert.False(AccountNames.TryUserName(3_999_999_917u, out var user));
        Assert.Null(user);
        Assert.False(AccountNames.TryGroupName(3_999_999_917u, out var group));
        Assert.Null(group);
    }

    [Fact]
    public void Entries_CarryTheSameOwnerFactsAsStat()
    {
        if (OperatingSystem.IsWindows()) return;
        File.WriteAllText(Path.Combine(_dir, "plain.txt"), "x");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        File.CreateSymbolicLink(Path.Combine(_dir, "link"), "plain.txt");
        // A hard link: the link count must be the real one, not 1.
        Run("ln", Path.Combine(_dir, "plain.txt"), Path.Combine(_dir, "hard.txt"));
        Run("mkfifo", Path.Combine(_dir, "fifo"));

        var entries = Ls("-a").Where(e => (string)e.Properties["Name"].Value is not ("." or "..")).ToList();
        Assert.Equal(5, entries.Count);
        foreach (var e in entries)
        {
            var name = (string)e.Properties["Name"].Value;
            if (!StatNativeOracleTests.GnuStat.Value) return; // the oracle is GNU stat -c (BSD/macOS stat has -f)
            var oracle = Run("stat", "-c", "%h %u %g %U %G %F", Path.Combine(_dir, name)).Split(' ', 6);
            Assert.Equal(oracle[0], e.Properties["LinkCount"].Value.ToString());
            Assert.Equal(oracle[1], e.Properties["Uid"].Value.ToString());
            Assert.Equal(oracle[2], e.Properties["Gid"].Value.ToString());
            Assert.Equal(oracle[3], e.Properties["Owner"].Value);
            Assert.Equal(oracle[4], e.Properties["Group"].Value);
            var type = ((string)e.Properties["Permissions"].Value)[0];
            Assert.Equal(oracle[5] switch
            {
                "directory" => 'd',
                "symbolic link" => 'l',
                "fifo" => 'p',
                _ => '-',
            }, type);
        }
    }

    /// <summary>ls over N entries starts no child: owner, group and link count come from lstat and the name cache,
    /// not a <c>stat</c> child per entry.</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(200)]
    public void ListingEntries_StartsNoChild(int n)
    {
        if (OperatingSystem.IsWindows() || PosixStat.Current == StatLayout.Unsupported) return;
        for (int i = 0; i < n; i++) File.WriteAllText(Path.Combine(_dir, $"f{i:D4}"), "");
        var pwsh = _fixture.AcquireFresh();
        var (children, output) = SpawnProbe.Run(pwsh, $"Invoke-BashLs -l '{_dir.Replace("'", "''")}'");
        Assert.Equal(n, output.Count(o => o?.TypeNames.Contains("PsBash.LsEntry") == true));
        Assert.True(children == 0, $"ls -l over {n} entries started {children} children");
    }

    /// <summary>
    /// The psm1 <c>Get-LsEntryFromFsi</c> (custom ls providers, <c>Get-BashFileInfo</c>) names the owner in-process too:
    /// it spawned a <c>stat -c '%U %G'</c> child per entry. Oracle: GNU <c>stat -c '%U %G %h'</c>.
    /// </summary>
    [Fact]
    public void PsmEntryHelper_OwnerGroupLinks_MatchStat()
    {
        if (OperatingSystem.IsWindows()) return;
        var f = Path.Combine(_dir, "f");
        File.WriteAllText(f, "x");
        Run("ln", f, Path.Combine(_dir, "g"));
        var pwsh = _fixture.AcquireFresh();
        var r = pwsh.AddScript($"Get-LsEntryFromFsi -Item (Get-Item -LiteralPath '{f.Replace("'", "''")}')").Invoke();
        pwsh.Commands.Clear();
        var e = Assert.Single(r);
        if (!StatNativeOracleTests.GnuStat.Value) return; // the oracle is GNU stat -c (BSD/macOS stat has -f)
        var oracle = Run("stat", "-c", "%U %G %h", f).Split(' ');
        Assert.Equal(oracle[0], (string)e.Properties["Owner"].Value);
        Assert.Equal(oracle[1], (string)e.Properties["Group"].Value);
        Assert.Equal(int.Parse(oracle[2]), Convert.ToInt32(e.Properties["LinkCount"].Value));
    }
}
