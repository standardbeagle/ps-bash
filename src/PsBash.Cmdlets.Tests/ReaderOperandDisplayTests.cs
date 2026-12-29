using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// A reader's "no such file" diagnostic quotes the operand AS TYPED, in each tool's own GNU wording
/// (<c>cat: nosuchfile: No such file or directory</c>, <c>head: cannot open 'nosuchfile' for
/// reading: …</c>), never the resolved full path. Every template below was captured from GNU
/// coreutils 9.4 / grep / sed / gawk / util-linux in WSL Ubuntu 24.04 with <c>CMD nosuchfile</c> and
/// <c>CMD sub/nosuchfile</c> from a scratch directory. <c>{0}</c> is the operand as typed.
/// Not covered here: sort / cut / stat / file (their cmdlets are owned by another change).
/// </summary>
public class ReaderOperandDisplayTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _dir;

    public ReaderOperandDisplayTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), "psb-rd-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "f"), "x\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private CmdResult Run(string bash)
    {
        var ps = PsEmitter.Transpile(bash)!;
        return CmdResult.Run(_fixture.AcquireFresh(), $"Set-Location '{_dir}'; {ps}");
    }

    public static IEnumerable<object[]> Cases() => new (string Cmd, string Template)[]
    {
        ("cat", "cat: {0}: No such file or directory"),
        ("head", "head: cannot open '{0}' for reading: No such file or directory"),
        ("tail", "tail: cannot open '{0}' for reading: No such file or directory"),
        ("wc", "wc: {0}: No such file or directory"),
        ("grep x", "grep: {0}: No such file or directory"),
        ("uniq", "uniq: {0}: No such file or directory"),
        ("tac", "tac: failed to open '{0}' for reading: No such file or directory"),
        ("nl", "nl: {0}: No such file or directory"),
        ("fold", "fold: {0}: No such file or directory"),
        ("expand", "expand: {0}: No such file or directory"),
        ("unexpand", "unexpand: {0}: No such file or directory"),
        ("paste", "paste: {0}: No such file or directory"),
        ("strings", "strings: '{0}': No such file"),
        ("base64", "base64: {0}: No such file or directory"),
        ("md5sum", "md5sum: {0}: No such file or directory"),
        ("sha1sum", "sha1sum: {0}: No such file or directory"),
        ("sha256sum", "sha256sum: {0}: No such file or directory"),
        ("ls", "ls: cannot access '{0}': No such file or directory"),
        ("du", "du: cannot access '{0}': No such file or directory"),
        ("realpath -e", "realpath: {0}: No such file or directory"),
        ("gzip", "gzip: {0}: No such file or directory"),
        ("tar -tf", "tar: {0}: Cannot open: No such file or directory"),
        ("sed p", "sed: can't read {0}: No such file or directory"),
        ("awk 1", "awk: fatal: cannot open file `{0}' for reading: No such file or directory"),
        ("split", "split: cannot open '{0}' for reading: No such file or directory"),
        ("rev", "rev: cannot open {0}: No such file or directory"),
        ("diff f", "diff: {0}: No such file or directory"),
        ("comm f", "comm: {0}: No such file or directory"),
        ("join f", "join: {0}: No such file or directory"),
    }.SelectMany(c => new[] { "nosuchfile", "sub/nosuchfile" }
        .Select(operand => new object[] { c.Cmd, operand, string.Format(c.Template, operand) }));

    [Theory]
    [MemberData(nameof(Cases))]
    public void MissingOperand_IsQuotedAsTyped(string cmd, string operand, string expected)
    {
        var r = Run($"{cmd} {operand}");
        Assert.Contains(expected, r.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd('\\', '/'), r.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Gzip_Decompress_NamesTheTypedOperandWithSuffix()
    {
        var r = Run("gzip -d nosuchfile");
        Assert.Contains("gzip: nosuchfile.gz: No such file or directory", r.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd('\\', '/'), r.Stderr, StringComparison.OrdinalIgnoreCase);
    }

    // GNU coreutils 9.4 names a file with quotef: quoted when the shell would need it, the empty name always. The tools
    // outside coreutils print the bare name.
    [Theory]
    [InlineData("cat", "cat: {0}: No such file or directory")]
    [InlineData("nl", "nl: {0}: No such file or directory")]
    [InlineData("uniq", "uniq: {0}: No such file or directory")]
    [InlineData("fold", "fold: {0}: No such file or directory")]
    [InlineData("expand", "expand: {0}: No such file or directory")]
    [InlineData("unexpand", "unexpand: {0}: No such file or directory")]
    [InlineData("paste", "paste: {0}: No such file or directory")]
    [InlineData("cut -c1", "cut: {0}: No such file or directory")]
    [InlineData("sort", "sort: cannot read: {0}: No such file or directory")]
    [InlineData("od", "od: {0}: No such file or directory")]
    [InlineData("comm f", "comm: {0}: No such file or directory")]
    [InlineData("join f", "join: {0}: No such file or directory")]
    [InlineData("base64", "base64: {0}: No such file or directory")]
    [InlineData("md5sum", "md5sum: {0}: No such file or directory")]
    [InlineData("sha1sum", "sha1sum: {0}: No such file or directory")]
    [InlineData("sha256sum", "sha256sum: {0}: No such file or directory")]
    public void CoreutilsName_IsQuotedWhenTheShellWouldNeedIt(string cmd, string template)
    {
        foreach (var (operand, shown) in new[]
                 { ("'*.zz'", "'*.zz'"), ("'a* b'", "'a* b'"), ("'/psb-no: dir/[x]'", "'/psb-no: dir/[x]'"), ("''", "''"), ("plain", "plain") })
        {
            var r = Run($"{cmd} {operand}");
            Assert.Contains(string.Format(template, shown), r.Stderr, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Wc_NameWithGlobCharacters_IsQuoted()   // `wc ''` has a wording of its own in GNU
    {
        Assert.Contains("wc: '*.zz': No such file or directory", Run("wc '*.zz'").Stderr, StringComparison.Ordinal);
        // "cannot read: " is sort's wording; anywhere else it is part of the name.
        Assert.Contains("wc: 'cannot read': No such file or directory", Run("wc 'cannot read'").Stderr, StringComparison.Ordinal);
        Assert.Contains("wc: 'cannot read: a*': No such file or directory", Run("wc 'cannot read: a*' 'a*'").Stderr, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("grep x", "grep: *.zz: No such file or directory")]
    [InlineData("sed p", "sed: can't read *.zz: No such file or directory")]
    [InlineData("gzip", "gzip: *.zz: No such file or directory")]
    [InlineData("head", "head: cannot open '*.zz' for reading: No such file or directory")]
    [InlineData("jq .", "jq: error: Could not open file *.zz: No such file or directory")]
    [InlineData("stat", "stat: cannot statx '*.zz': No such file or directory")]
    [InlineData("find", "find: ‘*.zz’: No such file or directory")]
    public void OtherNames_KeepTheToolsOwnForm(string cmd, string expected)
        => Assert.Contains(expected, Run($"{cmd} '*.zz'").Stderr, StringComparison.Ordinal);

    [Fact]
    public void Find_MissingRoot_IsNamedAsTyped()
    {
        Assert.Contains("find: ‘nofile’: No such file or directory", Run("find nofile").Stderr, StringComparison.Ordinal);
        Assert.Contains("find: ‘’: No such file or directory", Run("find ''").Stderr, StringComparison.Ordinal);
        string full = _dir.Replace('\\', '/') + "/nofile";
        Assert.Contains($"find: ‘{full}’: No such file or directory", Run($"find '{full}'").Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Tee_AbsoluteOrSpacedOperand_IsShownAsTyped()
    {
        // GNU quotef: the operand as typed, shell-quoted when needed — `/psb-nodir/f` was shown as `C:/psb-nodir/f`
        // (oracle: RuntimeCommandParityDifferentialTests.Tee_UnopenableFile_Exits1).
        var r = Run("echo hi | tee /psb-nodir-7q/f 'no dir/f'");
        Assert.Contains("tee: /psb-nodir-7q/f: No such file or directory", r.Stderr, StringComparison.Ordinal);
        Assert.Contains("tee: 'no dir/f': No such file or directory", r.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void Tee_UnwritablePath_QuotesOperandAsTyped()
    {
        var r = Run("echo hi | tee nodir/x");
        Assert.Contains("tee: nodir/x: No such file or directory", r.Stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(Path.GetTempPath().TrimEnd('\\', '/'), r.Stderr, StringComparison.OrdinalIgnoreCase);
    }
}
