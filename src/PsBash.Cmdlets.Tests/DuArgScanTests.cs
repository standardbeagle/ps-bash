using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Pure argv-resolution table for du (shared ordered parser). Checked against GNU du 9.4
/// (`wsl bash`): usage errors exit 1; -a with -s and -s with a non-zero -d are usage errors
/// ("cannot both summarize and show all entries", "summarizing conflicts with --max-depth=N");
/// the last of -h/--si/-k/-m/-b/-B wins; long options abbreviate (`--max=1`, `--ap`) and an ambiguous
/// prefix lists candidates in GNU's table order (`--s` = '--si' '--separate-dirs' '--summarize');
/// --apparent-size is an accepted no-op (this du always reports apparent size).
/// Old behaviour: the per-character bundle decoder swallowed every unknown letter (`du -z d` ran),
/// `-d x` was ignored, `--` and options after operands were not honoured.
/// </summary>
public class DuArgScanTests
{
    private static string Scan(string[] argv)
    {
        var p = InvokeBashDuCommand.Plan(argv);
        if (p.Parsed.Error is { } e) return "ERR " + e.Message("du");
        if (p.Error is { } m) return "ERR " + m;
        string depth = p.MaxDepth == int.MaxValue ? "inf" : p.MaxDepth.ToString();
        return $"a={p.All} c={p.Total} s={p.Summarize} d={depth} mode={Show(p.Block ?? GnuBlockSize.Kibi)} ex=[{string.Join(",", p.Excludes)}] ops=[{string.Join(",", p.Operands)}]";
    }

    private static string Show(GnuBlockSize b) =>
        b.HumanBase == 1024 ? "human" : b.HumanBase == 1000 ? "si" : b.Unit + b.Suffix;

    [Theory]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[d]", "d")]
    [InlineData("a=True c=False s=False d=inf mode=1024 ex=[] ops=[d]", "-a", "d")]
    [InlineData("a=True c=False s=False d=inf mode=1024 ex=[] ops=[d]", "--all", "d")]
    [InlineData("a=True c=True s=False d=inf mode=1024 ex=[] ops=[d]", "-ac", "d")]
    [InlineData("a=False c=True s=True d=0 mode=1024 ex=[] ops=[d]", "-c", "-s", "d")]
    [InlineData("a=False c=False s=False d=1 mode=1024 ex=[] ops=[d]", "-d", "1", "d")]
    [InlineData("a=False c=False s=False d=1 mode=1024 ex=[] ops=[d]", "-d1", "d")]
    [InlineData("a=False c=False s=False d=1 mode=1024 ex=[] ops=[d]", "--max-depth=1", "d")]
    [InlineData("a=False c=False s=False d=1 mode=1024 ex=[] ops=[d]", "--max-depth", "1", "d")]
    [InlineData("a=False c=False s=False d=1 mode=1024 ex=[] ops=[d]", "--max=1", "d")]  // FIX (abbreviation)
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[d]", "-d", "-1", "d")]  // GNU: -1 = unlimited
    [InlineData("a=False c=False s=True d=0 mode=1024 ex=[] ops=[d]", "-sd0", "d")]  // -s with -d 0 is fine
    [InlineData("a=False c=False s=False d=1 mode=1024 ex=[] ops=[d]", "d", "-d1")]  // FIX (options after operands)
    [InlineData("a=False c=False s=False d=inf mode=human ex=[] ops=[d]", "-h", "d")]
    [InlineData("a=False c=False s=True d=0 mode=human ex=[] ops=[d]", "-sh", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[d]", "-hk", "d")]  // last wins
    [InlineData("a=False c=False s=False d=inf mode=human ex=[] ops=[d]", "-kh", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1048576 ex=[] ops=[d]", "-m", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1 ex=[] ops=[d]", "-b", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[d]", "-bk", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1 ex=[] ops=[d]", "-B1", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1048576 ex=[] ops=[d]", "-B", "1M", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1048576M ex=[] ops=[d]", "--block-size=M", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1048576 ex=[] ops=[d]", "--block-size", "1M", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024K ex=[] ops=[d]", "--block=K", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1048576M ex=[] ops=[d]", "-hBM", "d")]
    [InlineData("a=False c=False s=False d=inf mode=human ex=[] ops=[d]", "-BM", "-h", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[d]", "-BM", "-k", "d")]
    [InlineData("a=False c=False s=False d=inf mode=si ex=[] ops=[d]", "--si", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[d]", "--apparent-size", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[d]", "-x", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[d]", "-l", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[*.o] ops=[d]", "--exclude=*.o", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[*.o,x] ops=[d]", "--exclude", "*.o", "--exclude=x", "d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[-d]", "--", "-d")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[-]", "-")]
    [InlineData("a=False c=False s=False d=inf mode=1024 ex=[] ops=[]")]
    // usage errors (exit 1)
    [InlineData("ERR du: invalid option -- 'z'", "-z", "d")]  // FIX (was: ignored)
    [InlineData("ERR du: unrecognized option '--zzz'", "--zzz", "d")]
    [InlineData("ERR du: option requires an argument -- 'd'", "-d")]
    [InlineData("ERR du: option '--max-depth' requires an argument", "--max-depth")]
    [InlineData("ERR du: option '--exclude' requires an argument", "--exclude")]
    [InlineData("ERR du: invalid maximum depth 'x'", "-d", "x", "d")]  // FIX (was: ignored)
    [InlineData("ERR du: invalid maximum depth 's'", "-ds", "d")]
    [InlineData("ERR du: invalid maximum depth 'x'", "--max-depth=x", "d")]
    [InlineData("ERR du: option '--s' is ambiguous; possibilities: '--si' '--separate-dirs' '--summarize'", "--s", "d")]
    [InlineData("ERR du: option '--t' is ambiguous; possibilities: '--total' '--threshold' '--time' '--time-style'", "--t", "d")]
    [InlineData("ERR du: option '--b' is ambiguous; possibilities: '--block-size' '--bytes'", "--b", "d")]
    [InlineData("ERR du: option '--all' doesn't allow an argument", "--all=1", "d")]
    [InlineData("ERR du: cannot both summarize and show all entries", "-as", "d")]
    [InlineData("ERR du: warning: summarizing conflicts with --max-depth=1", "-s", "-d", "1", "d")]
    [InlineData("ERR du: option requires an argument -- 'B'", "-B")]
    [InlineData("ERR du: invalid -B argument 'x'", "-Bx", "d")]
    [InlineData("ERR du: invalid --block-size argument ''", "--block-size=", "d")]
    [InlineData("ERR du: invalid maximum depth '99999999999999999999'", "-d", "99999999999999999999", "d")]
    [InlineData("ERR du: invalid -t argument 'x'", "-t", "x", "d")]
    [InlineData("ERR du: invalid suffix in --threshold argument '5q'", "--threshold=5q", "d")]
    [InlineData("ERR du: invalid suffix in -t argument '1B'", "-t", "1B", "d")]
    [InlineData("ERR du: -t argument '1Y' too large", "-t", "1Y", "d")]
    [InlineData("ERR du: invalid --threshold argument '-0'", "-t", "-0", "d")]
    public void Resolves(string expected, params string[] argv) => Assert.Equal(expected, Scan(argv));

    [Fact]
    public void ExitStatus_UsageIs1()
    {
        Assert.Equal(1, InvokeBashDuCommand.ScanArgs(new[] { "-z" }).ErrorExitCode);
        Assert.True(InvokeBashDuCommand.ScanArgs(new[] { "--ver" }).Has("version"));
    }
}
