using System.Diagnostics;
using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>The current user's POSIX ids, from <c>id</c> (test-side oracle).</summary>
internal static class PosixIds
{
    private static readonly Lazy<(string Uid, string Gid)> Ids = new(() =>
        (StatNativeOracleTests.Tool("id", "-u").Trim(), StatNativeOracleTests.Tool("id", "-g").Trim()));

    public static string Uid => Ids.Value.Uid;
    public static string Gid => Ids.Value.Gid;
}

/// <summary>
/// <c>stat</c> reads every operand in-process (<see cref="StatFacts"/>: one <c>lstat</c>, names from a per-id cache,
/// <c>statx</c> only for the birth time) instead of spawning <c>/usr/bin/stat</c> twice per operand.
/// Oracle: GNU coreutils <c>stat</c> itself, run on the same entries with the same format, compared byte for byte.
/// The oracle cases run only where <c>stat</c> is GNU's (Linux runners with coreutils; uutils and BSD stat print
/// some conversions differently).
/// REGRESSION: <c>stat -c ...</c> over 1,000 operands took 15.8 s on WSL (two process spawns per operand).
/// </summary>
public class StatNativeOracleTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly string _dir;
    private readonly SharedPwshFixture _fixture;

    public StatNativeOracleTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), "psbash-statnative-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    internal static string Tool(string file, params string[] args) => ToolIn(null, file, args).Stdout;

    private static (string Stdout, string Stderr, int Exit) ToolIn(string? cwd, string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
        };
        if (cwd is not null) psi.WorkingDirectory = cwd;
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit(PsBash.Testing.HangGuard.LimitMs);
        return (o, err.Result, p.ExitCode);
    }

    internal static readonly Lazy<bool> GnuStat = new(() =>
    {
        if (OperatingSystem.IsWindows()) return false;
        try { return Tool("stat", "--version").Contains("GNU coreutils", StringComparison.Ordinal); }
        catch { return false; }
    });

    private const string NoGnuStat = "the oracle needs GNU coreutils stat; this system's stat is missing or another one";
    private const string NoPosixStat = "stat's in-process lstat path is not used on Windows";

    private (List<string> Texts, int Exit) Stat(params string[] args)
    {
        var pwsh = _fixture.AcquireFresh();
        var quoted = string.Join(' ', args.Select(a => "'" + a.Replace("'", "''") + "'"));
        var result = pwsh.AddScript(
            $"Set-Location '{_dir.Replace("'", "''")}'; $global:LASTEXITCODE = 0; Invoke-BashStat {quoted} 2>$null; $global:LASTEXITCODE").Invoke();
        pwsh.Commands.Clear();
        var exit = Convert.ToInt32(result[^1].BaseObject);
        var texts = result.Take(result.Count - 1)
            .Select(o => (string)o.Properties["BashText"].Value).ToList();
        return (texts, exit);
    }

    /// <summary>The fixture: every file type stat names (no socket: nothing here can bind one portably).</summary>
    private string[] MakeEntries()
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); // callers skip on Windows; tells the analyzer
        File.WriteAllText(Path.Combine(_dir, "plain.txt"), new string('x', 5000));
        File.WriteAllText(Path.Combine(_dir, "empty"), "");
        File.WriteAllText(Path.Combine(_dir, "it's"), "q");
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        File.CreateSymbolicLink(Path.Combine(_dir, "link"), "plain.txt");
        File.CreateSymbolicLink(Path.Combine(_dir, "dangling"), "nowhere");
        Tool("ln", Path.Combine(_dir, "plain.txt"), Path.Combine(_dir, "hard.txt"));
        Tool("mkfifo", Path.Combine(_dir, "fifo"));
        File.SetUnixFileMode(Path.Combine(_dir, "sub"), (UnixFileMode)0x3FD); // 01775: sticky + setgid off
        return new[] { "plain.txt", "empty", "it's", "sub", "link", "dangling", "hard.txt", "fifo", "/dev/null", "/tmp", "." };
    }

    /// <summary>Entries whose times move on their own (anything on the box reads <c>/dev/null</c> and writes in
    /// <c>/tmp</c>): their times are compared masked, everything else byte for byte.</summary>
    private static readonly HashSet<string> Volatile = new(StringComparer.Ordinal) { "/dev/null", "/tmp" };

    private static readonly HashSet<string> Links = new(StringComparer.Ordinal) { "link", "dangling" };

    private static readonly System.Text.RegularExpressions.Regex Times = new(
        @"\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+ [-+]\d{4}|\b1\d{9}(\.\d+)?\b");

    /// <summary>The timestamp of the default block's <c>Access: &lt;date&gt;</c> line, not its <c>Access: (mode/...)</c>
    /// line.</summary>
    private static readonly System.Text.RegularExpressions.Regex AccessTime = new(
        @"(?<=^Access: )\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d+ [-+]\d{4}$",
        System.Text.RegularExpressions.RegexOptions.Multiline);

    /// <summary>What to mask in the output for <paramref name="entry"/>; null compares it byte for byte. The default
    /// block prints a link's target, so every stat of a link reads it and may move its access time (each time on a
    /// tmpfs mounted without relatime): ps-bash's run and the oracle's then rightly print different ones.</summary>
    private static System.Text.RegularExpressions.Regex? MaskFor(string entry, bool times, bool defaultBlock) =>
        !times ? null
        : Volatile.Contains(entry) ? Times
        : defaultBlock && Links.Contains(entry) ? AccessTime
        : null;

    private static bool HasTimes(string format) =>
        System.Text.RegularExpressions.Regex.IsMatch(format, @"%[-0#+ ']*\d*(\.\d+)?[xXyYzZwW]");

    /// <summary>ps-bash vs GNU over <paramref name="entries"/>: exact, except what <see cref="MaskFor"/> masks when
    /// the output prints times. Entries with the same mask share a run, so no mask reaches another entry.</summary>
    private void AssertMatchesGnu(string[] lead, string[] entries, bool times)
    {
        foreach (var batch in entries.GroupBy(e => MaskFor(e, times, defaultBlock: lead.Length == 0)))
        {
            var argv = lead.Concat(batch).ToArray();
            var (texts, exit) = Stat(argv);
            var oracle = ToolIn(_dir, "stat", argv);
            Assert.Equal(oracle.Exit, exit);
            var ours = string.Concat(texts.Select(t => t + "\n"));
            Assert.Equal(batch.Key?.Replace(oracle.Stdout, "T") ?? oracle.Stdout, batch.Key?.Replace(ours, "T") ?? ours);
        }
    }

    public static TheoryData<string> Formats() => new()
    {
        "%n|%N|%s|%b|%B|%o|%a|%A|%f|%F|%h|%u|%g|%U|%G|%i|%d|%D|%m",
        "%t|%T|%r|%R|%Hd|%Ld|%Hr|%Lr",
        "%X|%Y|%Z|%W|%x|%y|%z|%w",
        "%-12n|%08s|%#o|%#a|%04a|%10.4A|%.3Y|%.12Z|%10s|%-5h|%Q|%%|a%",
    };

    [SkippableTheory]
    [MemberData(nameof(Formats))]
    public void FormatC_MatchesGnuStat(string format)
    {
        Skip.IfNot(GnuStat.Value, NoGnuStat);
        AssertMatchesGnu(new[] { "-c", format }, MakeEntries(), HasTimes(format));
    }

    [SkippableFact]
    public void Terse_MatchesGnuStat()
    {
        Skip.IfNot(GnuStat.Value, NoGnuStat);
        AssertMatchesGnu(new[] { "-t" }, MakeEntries(), times: true);
    }

    [SkippableFact]
    public void DefaultBlock_MatchesGnuStat()
    {
        Skip.IfNot(GnuStat.Value, NoGnuStat);
        AssertMatchesGnu(Array.Empty<string>(), MakeEntries(), times: true);
    }

    [SkippableFact]
    public void Printf_ExpandsTheFormatsEscapes_AndNeverRereadsTheFileName()
    {
        Skip.IfNot(GnuStat.Value, NoGnuStat);
        // The name holds a directive, not a backslash: off Windows a backslash names a file literally, but the shared
        // operand resolver (PowerShell's provider path) turns it into a separator, for every cmdlet (not stat's).
        File.WriteAllText(Path.Combine(_dir, "p%s%%q"), "abc");
        var (texts, _) = Stat("--printf", "%n\\t%s\\n", "p%s%%q");
        var oracle = ToolIn(_dir, "stat", "--printf", "%n\\t%s\\n", "p%s%%q");
        Assert.Equal(oracle.Stdout, string.Concat(texts) + "\n");
    }

    [SkippableTheory]
    [InlineData("%5")]
    [InlineData("%n % %")]
    public void InvalidDirective_IsStatusOne(string format)
    {
        Skip.If(OperatingSystem.IsWindows(), NoPosixStat);
        File.WriteAllText(Path.Combine(_dir, "f"), "");
        var (_, exit) = Stat("-c", format, "f");
        Assert.Equal(1, exit);
        if (GnuStat.Value) Assert.Equal(1, ToolIn(_dir, "stat", "-c", format, "f").Exit);
    }

    [SkippableFact]
    public void MissingOperand_AmongOthers_IsStatusOne_AndTheRestPrint()
    {
        Skip.If(OperatingSystem.IsWindows(), NoPosixStat);
        File.WriteAllText(Path.Combine(_dir, "f"), "");
        var (texts, exit) = Stat("-c", "%n", "f", "nosuch", "f");
        Assert.Equal(1, exit);
        Assert.Equal(new[] { "f", "f" }, texts);
    }

    /// <summary>The per-operand children (two <c>stat</c> runs each) are gone: <c>stat</c> over N operands starts no
    /// child, whatever N and whichever output (a format, <c>-t</c>, the default block with its birth time).</summary>
    [SkippableTheory]
    [InlineData(10)]
    [InlineData(200)]
    public void Operands_StartNoChild(int n)
    {
        Skip.If(OperatingSystem.IsWindows(), NoPosixStat);
        Skip.If(PsBash.Core.Platform.PosixStat.Current == PsBash.Core.Platform.StatLayout.Unsupported,
            "ps-bash does not know this system's struct stat layout");
        var names = new string[n];
        for (int i = 0; i < n; i++)
        {
            names[i] = $"f{i:D4}";
            File.WriteAllText(Path.Combine(_dir, names[i]), "");
        }
        var quoted = string.Join(' ', names);
        foreach (var opts in new[] { "-c '%n %i %U %G %h %N'", "-t", "" })
        {
            var pwsh = _fixture.AcquireFresh();
            var (children, output) = SpawnProbe.Run(pwsh,
                $"Set-Location '{_dir.Replace("'", "''")}'; Invoke-BashStat {opts} {quoted}");
            Assert.Equal(n, output.Count);
            Assert.True(children == 0, $"stat {opts} over {n} operands started {children} children");
        }
    }
}
