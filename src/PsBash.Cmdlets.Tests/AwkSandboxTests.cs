using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// gawk's <c>--sandbox</c> / <c>-S</c> and the gawk options ps-bash does not implement. Oracle: GNU Awk 5.2.1
/// (beagle-ab). REGRESSIONS: every gawk option the scan did not handle went to the operand list, so
/// <c>awk --sandbox -f p.awk</c> dropped <c>--sandbox</c> and ran <c>system()</c>, and <c>awk -P 'prog'</c> ran
/// <c>-P</c> as the program text (and <c>'prog'</c> as an input file). The sandbox fatals are checked when the
/// statement RUNS (gawk: <c>if (0) system("x")</c> is fine), and ps-bash drops gawk's <c>cmd. line:1:</c> location
/// (intentional-differences: awk warnings).
/// </summary>
public class AwkSandboxTests : IClassFixture<SharedPwshFixture>, IDisposable
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _tmpDir;
    private readonly string _d;

    public AwkSandboxTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _tmpDir = Path.Combine(Path.GetTempPath(), "psbash-awksb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
        _d = _tmpDir.Replace('\\', '/');
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, recursive: true); }
        catch { /* best-effort */ }
    }

    private static string Q(string s) => "'" + s.Replace("'", "''") + "'";

    private CmdResult Awk(params string[] args) =>
        CmdResult.Run(_fixture.AcquireFresh(), "Invoke-BashAwk " + string.Join(" ", args.Select(a => Q(a.Replace("@D@", _d)))));

    private const string SystemFatal = "awk: fatal: 'system' function not allowed in sandbox mode";
    private const string RedirFatal = "awk: fatal: redirection not allowed in sandbox mode";

    // ── --sandbox semantics ─────────────────────────────────────────────────

    [Fact]
    public void Sandbox_WithProgramFile_RefusesSystem()
    {
        var marker = Path.Combine(_tmpDir, "ran");
        File.WriteAllText(Path.Combine(_tmpDir, "p.awk"), "BEGIN{ system(\"echo x > '" + marker.Replace('\\', '/') + "'\") }\n");
        Awk("--sandbox", "-f", "@D@/p.awk").AssertFailed(2, SystemFatal);
        Assert.False(File.Exists(marker), "system() ran under --sandbox");
    }

    [Theory]
    [InlineData("-S")]
    [InlineData("--sandbox")]
    [InlineData("--sand")]      // unique prefix
    [InlineData("-Wsandbox")]   // -W name = --name
    public void Sandbox_AllSpellings_RefuseSystem_AfterEarlierOutput(string opt)
    {
        var r = Awk(opt, "BEGIN{ print 1; system(\"echo hi\") }").AssertFailed(2, SystemFatal);
        Assert.Equal("1", r.Stdout.TrimEnd('\n'));
    }

    [Theory]
    [InlineData("BEGIN{ print 2 | \"cat\" }")]
    [InlineData("BEGIN{ \"echo hi\" | getline x }")]
    [InlineData("BEGIN{ print 2 > \"@D@/o\" }")]
    [InlineData("BEGIN{ print 2 >> \"@D@/o\" }")]
    [InlineData("BEGIN{ print 2 > \"/dev/stdout\" }")]
    [InlineData("BEGIN{ print 2 > \"/dev/stderr\" }")]
    [InlineData("BEGIN{ getline x < \"@D@/in\" }")]
    [InlineData("BEGIN{ getline x < \"-\" }")]
    public void Sandbox_RefusesEveryRedirection(string program)
    {
        File.WriteAllText(Path.Combine(_tmpDir, "in"), "a\n");
        Awk("-S", program).AssertFailed(2, RedirFatal);
        Assert.False(File.Exists(Path.Combine(_tmpDir, "o")), "the sandbox let a redirection create a file");
    }

    [Fact]
    public void Sandbox_UnreachedSystem_RunsNormally() =>
        Assert.Equal("1", Awk("-S", "BEGIN{ print 1; if (0) system(\"x\") }").AssertSuccess().Stdout.TrimEnd('\n'));

    [Fact]
    public void Sandbox_CommandLineFiles_AreStillRead()
    {
        File.WriteAllText(Path.Combine(_tmpDir, "in"), "a\n");
        Assert.Equal("a", Awk("-S", "{ print }", "@D@/in").AssertSuccess().Stdout.TrimEnd('\n'));
    }

    [Fact]
    public void Sandbox_BundledWithAssign() =>
        Assert.Equal("1", Awk("-Sv", "x=1", "BEGIN{ print x }").AssertSuccess().Stdout.TrimEnd('\n'));

    [Fact]
    public void NoSandbox_RedirectionStillWorks()
    {
        Awk("BEGIN{ print 2 > \"@D@/o\" }").AssertSuccess();
        Assert.Equal("2\n", File.ReadAllText(Path.Combine(_tmpDir, "o")));
    }

    // ── gawk options ps-bash does not implement: refused, never an operand ──

    [Theory]
    [InlineData("-P", "-P")]
    [InlineData("--posix", "--posix")]
    [InlineData("--lint", "--lint")]          // exact match beats the lint-old prefix
    [InlineData("--lint=fatal", "--lint")]
    [InlineData("-e", "-e")]
    [InlineData("-b", "-b")]
    [InlineData("-c", "-c")]
    [InlineData("--trad", "--traditional")]  // a unique prefix is reported by its full name
    [InlineData("-SP", "-P")]                // bundled after a supported letter
    [InlineData("-Wposix", "--posix")]
    public void UnsupportedGawkOption_IsRefused(string opt, string reported)
    {
        var r = Awk(opt, "BEGIN{ print 1 }")
            .AssertFailed(2, $"awk: option '{reported}' is recognized but not supported by ps-bash");
        Assert.Equal("", r.Stdout);
    }

    [Fact]
    public void UnsupportedOption_WithProgramFile_IsRefusedNotDropped()
    {
        File.WriteAllText(Path.Combine(_tmpDir, "p.awk"), "BEGIN{ print 1 }\n");
        Awk("--lint", "-f", "@D@/p.awk").AssertFailed(2, "awk: option '--lint' is recognized but not supported by ps-bash");
    }

    // ── usage errors (gawk: usage text on stderr, status 1) ─────────────────

    // gawk with no arguments: usage text on stderr, status 1. REGRESSION: ps-bash's own one-line usage, status 2.
    [Fact]
    public void NoProgram_PrintsGawkUsage_Status1() =>
        CmdResult.Run(_fixture.AcquireFresh(), "Invoke-BashAwk")
            .AssertFailed(1, "Usage: awk [POSIX or GNU style options] -f progfile [--] file ...", "\tawk -F: '{ print $1 }' /etc/passwd");

    [Theory]
    [InlineData("-S")]               // options but no program
    [InlineData("--")]
    [InlineData("-v", "x=1")]
    [InlineData("--p", "{}")]         // ambiguous prefix (posix, pretty-print, profile, ...)
    [InlineData("-q", "{}")]          // not a gawk option
    [InlineData("--sandbox=x", "{}")] // sandbox takes no value
    public void UsageError_PrintsGawkUsage_Status1(params string[] args) =>
        Awk(args).AssertFailed(1, "Usage: awk [POSIX or GNU style options] -f progfile [--] file ...");

    [Fact]
    public void MissingOptionValue_IsUsageError() =>
        Awk("-f").AssertFailed(1, "awk: option requires an argument -- f", "Usage: awk [POSIX");

    [Fact]
    public void UnknownDashW_IsIgnoredWithWarning()
    {
        var r = CmdResult.Run(_fixture.AcquireFresh(), "Invoke-BashAwk '-Wfoo' 'BEGIN{ print 1 }'");
        Assert.Equal("1", r.Stdout.TrimEnd('\n'));
        Assert.Contains("awk: option `-W foo' unrecognized, ignored", r.Stderr);
        Assert.Equal(0, r.ExitCode);
    }

    // ── the pure scan ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("sandbox", "sandbox")]
    [InlineData("sand", "sandbox")]
    [InlineData("lint", "lint")]
    [InlineData("lint-o", "lint-old")]
    [InlineData("p", null)]
    [InlineData("l", null)]
    [InlineData("bogus", null)]
    [InlineData("", null)]
    public void ResolveGawkLong_ExactOrUniquePrefix(string name, string? expected) =>
        Assert.Equal(expected, InvokeBashAwkCommand.ResolveGawkLong(name));

    [Fact]
    public void ScanOptions_OperandsAfterProgram_AreFiles()
    {
        var o = InvokeBashAwkCommand.ScanOptions(new[] { "-S", "-F:", "{print}", "-v", "f" });
        Assert.True(o.Sandbox);
        Assert.Equal(":", o.FieldSeparator);
        Assert.Equal("{print}", o.ProgramText);
        Assert.Equal(new[] { "-v", "f" }, o.Files);
        Assert.False(o.Stopped);
    }

    [Fact]
    public void ScanOptions_LongValueOptions_BothSpellings()
    {
        var o = InvokeBashAwkCommand.ScanOptions(new[] { "--file=p", "--assign", "x=1", "--field-sep=,", "data" });
        Assert.Equal(new[] { "p" }, o.ProgramFiles);
        Assert.Equal(new[] { "x=1" }, o.Assignments);
        Assert.Equal(",", o.FieldSeparator);
        Assert.Null(o.ProgramText); // -f gave the program: the first operand is a file
        Assert.Equal(new[] { "data" }, o.Files);
    }
}
