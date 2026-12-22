using System.Text;
using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Byte-parity tests for the S2 <c>cat FILE…</c> streaming PRODUCER
/// (<c>CatFileStage</c>), against the real <c>Invoke-BashCat</c>.
///
/// <para>This is the stage that actually delivers S2's headline criterion: with
/// <c>sort</c> cored but <c>cat FILE</c> still declining, <c>cat f | grep x | sort</c>
/// went on falling back all-or-nothing. The last test class here proves that chain now
/// STREAMS and is byte-identical to the unfused pipeline.</para>
///
/// <para>Coverage: empty file, no trailing newline (must DECLINE), CRLF, UTF-8 BOM,
/// unicode, multiple files, missing file (exit code + stderr stay with the cmdlet), and
/// a file plus a declined flag.</para>
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public class LineStreamCatFileParityTests : LineStreamParityHarness, IDisposable
{
    private readonly string _dir;

    public LineStreamCatFileParityTests(SharedPwshFixture fixture) : base(fixture)
    {
        _dir = Path.Combine(Path.GetTempPath(), "psbash-catstage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>Write raw bytes — the point of most of these cases is the exact byte
    /// tail (BOM, CRLF, final newline), which a text helper would normalize away.</summary>
    private string WriteFile(string name, byte[] bytes)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private string WriteUtf8(string name, string content, bool bom = false)
        => WriteFile(name, [.. bom ? Encoding.UTF8.GetPreamble() : [], .. Encoding.UTF8.GetBytes(content)]);

    /// <summary>Core output vs the real cmdlet's, line for line, for `cat FILE…`.</summary>
    private void AssertCatFile(params string[] paths)
        => AssertCoreMatchesCmdlet("cat", "Invoke-BashCat", paths, Array.Empty<string>());

    // ── certified: the file form ─────────────────────────────────────────────

    [Fact]
    public void CatFile_SimpleFile_MatchesCmdlet()
        => AssertCatFile(WriteUtf8("a.txt", "alpha\nbeta\ngamma\n"));

    [Fact]
    public void CatFile_EmptyFile_MatchesCmdlet()
        => AssertCatFile(WriteUtf8("empty.txt", ""));

    [Fact]
    public void CatFile_SingleLine_MatchesCmdlet()
        => AssertCatFile(WriteUtf8("one.txt", "solo\n"));

    [Fact]
    public void CatFile_BlankLines_MatchesCmdlet()
        => AssertCatFile(WriteUtf8("blanks.txt", "a\n\n\nb\n\n"));

    [Fact]
    public void CatFile_CrlfFile_Declines()
        // The cmdlet passes the CR on and the reader behind it drops it; the lane has one text for both.
        => Assert.False(LineStreamRegistry.TryCreate("cat", new[] { WriteUtf8("crlf.txt", "alpha\nbeta\r\ngamma\n") }, out _));

    [Fact]
    public void CatFile_Utf8BomFile_Declines()
        // The cmdlet carries the mark beside the first line; the lane has only text.
        => Assert.False(LineStreamRegistry.TryCreate("cat", new[] { WriteUtf8("bom.txt", "alpha\nbeta\n", bom: true) }, out _));

    [Fact]
    public void CatFile_UnicodeContent_MatchesCmdlet()
        => AssertCatFile(WriteUtf8("u.txt", "café\nnaïve\n🚀 rocket\ncombininǵ\n"));

    [Fact]
    public void CatFile_LoneCarriageReturn_MatchesCmdlet()
        // A lone \r stays IN the line (only \r immediately before \n is dropped).
        => AssertCatFile(WriteUtf8("cr.txt", "a\rb\nc\n"));

    [Fact]
    public void CatFile_MultipleFiles_ConcatenateInOrder_MatchCmdlet()
        => AssertCatFile(
            WriteUtf8("m1.txt", "one\ntwo\n"),
            WriteUtf8("m2.txt", "three\n"),
            WriteUtf8("m3.txt", "four\nfive\n"));

    [Fact]
    public void CatFile_AbsolutePath_IsCertified()
        => Assert.True(LineStreamRegistry.TryCreate(
            "cat", new[] { WriteUtf8("abs.txt", "x\n") }, out _));

    [Fact]
    public void CatFile_RelativePath_ResolvesLikeTheCmdlet()
    {
        // Pins the ONE assumption CatFileStage documents: a relative operand resolves
        // against Environment.CurrentDirectory, which the ps-bash host keeps equal to
        // the PowerShell location (SdkRunspace.cs:126 seeds it; the emitter's cd writes
        // both). The test mirrors that host invariant by setting BOTH, then asserts the
        // core and the cmdlet read the same file.
        WriteUtf8("rel.txt", "r1\nr2\n");
        var q = _dir.Replace("'", "''");
        // The cmdlet side must move the PS location and read in ONE invocation (the
        // harness resets location between invocations, as the host does not).
        var expected = RenderScript($"Set-Location -LiteralPath '{q}'; Invoke-BashCat 'rel.txt'");

        var prevEnv = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = _dir;
            var actual = string.Concat(
                RunCore("cat", new[] { "rel.txt" }, Array.Empty<string>())
                    .Select(l => l + "\n"));
            Assert.Equal(expected, actual);
        }
        finally
        {
            Environment.CurrentDirectory = prevEnv;
        }
    }

    /// <summary>
    /// The relative-path test that can actually FAIL. Its sibling above
    /// (<see cref="CatFile_RelativePath_ResolvesLikeTheCmdlet"/>) sets BOTH locations
    /// before asserting, so it pins the resolution ROOT but is structurally incapable
    /// of catching the two drifting apart — which is exactly how the
    /// <c>pushd</c>/<c>popd</c> divergence survived review.
    ///
    /// <para>Here only the POWERSHELL location moves, and it moves through the real
    /// <c>Invoke-BashPushd</c> — the actual bash builtin a user types, not a test
    /// helper. Both directories hold a <c>data.txt</c> with DIFFERENT content, so a
    /// stage that resolved against a stale <see cref="Environment.CurrentDirectory"/>
    /// would stream the outer file at exit 0: wrong bytes, no error. That is the
    /// failure mode this asserts against, and it fails loudly before the
    /// <c>pushd</c>/<c>popd</c> cwd sync and passes after.</para>
    /// </summary>
    [Fact]
    public void Streamed_CatRelative_AfterBashPushd_ByteIdenticalToUnfused()
    {
        var sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        // Same NAME in both dirs, different bytes — a wrong resolution cannot look right.
        File.WriteAllText(Path.Combine(_dir, "data.txt"), "xouter2\nxouter1\n");
        File.WriteAllText(Path.Combine(sub, "data.txt"), "xinner2\nxinner1\n");

        var q = _dir.Replace("'", "''");
        const string Inner = "Invoke-BashCat 'data.txt' | Invoke-BashGrep x | Invoke-BashSort";
        // One invocation: the harness restores the location between invocations, so the
        // pushd and the pipeline that depends on it must not be split apart.
        var prologue = $"Set-Location -LiteralPath '{q}'; Invoke-BashPushd 'sub'; ";
        const string Epilogue = "; Invoke-BashPopd";

        var prevEnv = Environment.CurrentDirectory;
        try
        {
            // Seed the host invariant the run STARTS from: both locations at _dir.
            // Nothing after this line touches Environment.CurrentDirectory except the
            // production code under test.
            Environment.CurrentDirectory = _dir;
            var unfused = RenderScript(prologue + Inner + Epilogue);

            Environment.CurrentDirectory = _dir;
            var fused = RenderScript(
                prologue
                + "Invoke-BashFusedPipeline -Stages @(@('cat','data.txt'),@('grep','x'),@('sort')) "
                + "-Fallback { throw 'fell back to scriptblock lane' }"
                + Epilogue);

            Assert.Equal(unfused, fused);
        }
        finally
        {
            Environment.CurrentDirectory = prevEnv;
        }
    }

    /// <summary>
    /// The same silent-wrong-file failure as
    /// <see cref="Streamed_CatRelative_AfterBashPushd_ByteIdenticalToUnfused"/>, from a
    /// DIFFERENT source: an ordinary bash SUBSHELL. <c>EmitSubshell</c> wrapped every
    /// subshell in <c>try { Push-Location; … } finally { Pop-Location }</c>; the <c>cd</c>
    /// inside correctly wrote both halves of the working directory, but the bare
    /// <c>Pop-Location</c> restored only the PowerShell half, leaving
    /// <see cref="Environment.CurrentDirectory"/> inside the subshell's directory after it
    /// exited. <c>(cd sub); cat data.txt | grep x | sort</c> is all-literal, so
    /// <c>-Stages</c> IS emitted and <c>CatFileStage</c> streamed <c>sub/data.txt</c> at
    /// exit 0 while the unfused pipeline read the outer one.
    ///
    /// <para>Both the subshell prologue and the fused pipeline come from the REAL emitter
    /// (<see cref="PsEmitter.Transpile(string)"/>) — the bug lived in the emitted text, so
    /// a hand-written stand-in for it could not have caught this.</para>
    /// </summary>
    [Fact]
    public void Streamed_CatRelative_AfterBashSubshellCd_ByteIdenticalToUnfused()
    {
        var sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        // Same NAME in both dirs, different bytes — a wrong resolution cannot look right.
        File.WriteAllText(Path.Combine(_dir, "data.txt"), "xouter2\nxouter1\n");
        File.WriteAllText(Path.Combine(sub, "data.txt"), "xinner2\nxinner1\n");

        var q = _dir.Replace("'", "''");
        // Seed BOTH halves INSIDE the script: the harness's Reset() restores the process
        // cwd right before each invocation, so seeding it from C# would be undone.
        var seed = $"[System.Environment]::CurrentDirectory = '{q}'; Set-Location -LiteralPath '{q}'; ";

        var subshell = PsEmitter.Transpile("(cd sub)")!;
        var fusedScript = PsEmitter.Transpile("(cd sub); cat data.txt | grep x | sort")!;
        // Pin the shape this test is about: all-literal args, so the emitter really does
        // hand the pipeline to the streaming lane rather than the scriptblock lane.
        Assert.Contains("Invoke-BashFusedPipeline -Stages", fusedScript);

        const string Inner = "Invoke-BashCat 'data.txt' | Invoke-BashGrep x | Invoke-BashSort";

        var unfused = RenderScript(seed + subshell + "; " + Inner);
        var fused = RenderScript(seed + fusedScript);

        // Not just "the two agree": pin WHICH file, so a future change that broke both
        // lanes the same way could not pass this.
        Assert.Contains("xouter", unfused);
        Assert.DoesNotContain("xinner", unfused);
        Assert.Equal(unfused, fused);
    }

    /// <summary>
    /// The THIRD instance of the same silent-wrong-file failure, from the last writer
    /// that had it: the MODULE-MODE <c>cd</c> alias. <c>PsBash.psm1</c> aliased <c>cd</c>
    /// straight to <c>Set-Location</c>, so <c>Import-Module PsBash</c> in a plain pwsh
    /// moved only the PowerShell location and left <see cref="Environment.CurrentDirectory"/>
    /// behind — <c>cd sub; cat data.txt | grep x | sort</c> then streamed the OUTER
    /// <c>data.txt</c> at exit 0 while the unfused pipeline read <c>sub/data.txt</c>.
    ///
    /// <para>The exercised path is the alias and ONLY the alias: not
    /// <c>PsEmitter.EmitCd</c> (the transpiled <c>ps-bash</c> lane, already correct) and
    /// not <c>pushd</c> (already covered above). A test that moved both halves itself
    /// could not fail by construction — which is how the first two gaps survived review —
    /// so the directory move here goes through the real user-facing command.</para>
    /// </summary>
    [Fact]
    public void Streamed_CatRelative_AfterModuleModeCdAlias_ByteIdenticalToUnfused()
    {
        var sub = Path.Combine(_dir, "sub");
        Directory.CreateDirectory(sub);
        // Same NAME in both dirs, different bytes — a wrong resolution cannot look right.
        File.WriteAllText(Path.Combine(_dir, "data.txt"), "xouter2\nxouter1\n");
        File.WriteAllText(Path.Combine(sub, "data.txt"), "xinner2\nxinner1\n");

        var q = _dir.Replace("'", "''");
        // Seed BOTH halves INSIDE the script: the harness's Reset() restores the process
        // cwd right before each invocation, so seeding it from C# would be undone.
        var seed = $"[System.Environment]::CurrentDirectory = '{q}'; Set-Location -LiteralPath '{q}'; ";
        const string Cd = "cd sub; ";
        const string Inner = "Invoke-BashCat 'data.txt' | Invoke-BashGrep x | Invoke-BashSort";

        var prevEnv = Environment.CurrentDirectory;
        try
        {
            var unfused = RenderScript(seed + Cd + Inner);
            var fused = RenderScript(
                seed + Cd
                + "Invoke-BashFusedPipeline -Stages @(@('cat','data.txt'),@('grep','x'),@('sort')) "
                + "-Fallback { throw 'fell back to scriptblock lane' }");

            // Pin WHICH file, so a future change breaking both lanes the same way could
            // not pass this.
            Assert.Contains("xinner", unfused);
            Assert.DoesNotContain("xouter", unfused);
            Assert.Equal(unfused, fused);
        }
        finally
        {
            // `cd` leaves the process cwd inside _dir/sub; Windows cannot delete the
            // directory tree a process is sitting in, so Dispose() would silently leak it.
            SharedPwshFixture.RestoreProcessWorkingDirectory(prevEnv);
        }
    }

    // ── decline matrix ───────────────────────────────────────────────────────

    [Fact]
    public void CatFile_NoTrailingNewline_Declines()
    {
        // The lane renders every yielded line as line + NewLine, so a file whose last
        // line has no terminator would GAIN a byte. Must decline, not guess.
        var f = WriteUtf8("nonl.txt", "alpha\nbeta");
        Assert.False(LineStreamRegistry.TryCreate("cat", new[] { f }, out _));
    }

    [Fact]
    public void CatFile_MissingFile_Declines()
        // The cmdlet owns the "No such file or directory" text and exit 1; the streaming
        // lane has no stderr, so it must not take the job.
        => Assert.False(LineStreamRegistry.TryCreate(
            "cat", new[] { Path.Combine(_dir, "nope.txt") }, out _));

    [Fact]
    public void CatFile_Directory_Declines()
        => Assert.False(LineStreamRegistry.TryCreate("cat", new[] { _dir }, out _));

    [Fact]
    public void CatFile_OneMissingAmongPresent_Declines()
    {
        var ok = WriteUtf8("ok.txt", "x\n");
        Assert.False(LineStreamRegistry.TryCreate(
            "cat", new[] { ok, Path.Combine(_dir, "gone.txt") }, out _));
    }

    [Theory]
    [InlineData("-n")]
    [InlineData("-b")]
    [InlineData("-s")]
    [InlineData("-E")]
    [InlineData("-T")]
    [InlineData("--number")]
    [InlineData("--")]
    public void CatFile_WithFlag_Declines(string flag)
    {
        var f = WriteUtf8("flagged.txt", "a\nb\n");
        Assert.False(LineStreamRegistry.TryCreate("cat", new[] { flag, f }, out _),
            $"cat core must DECLINE the flagged form '{flag}'");
    }

    [Fact]
    public void CatFile_MixedStdinMarkerAndFile_Declines()
    {
        var f = WriteUtf8("mixed.txt", "a\n");
        Assert.False(LineStreamRegistry.TryCreate("cat", new[] { "-", f }, out _));
        Assert.False(LineStreamRegistry.TryCreate("cat", new[] { f, "-" }, out _));
    }

    [Theory]
    [InlineData("*.txt")]
    [InlineData("a?.txt")]
    [InlineData("[ab].txt")]
    public void CatFile_GlobOperand_Declines(string pattern)
        // Expansion belongs to the PowerShell provider, which a stage cannot reach.
        => Assert.False(LineStreamRegistry.TryCreate("cat", new[] { pattern }, out _));

    [Fact]
    public void CatStage_BareAndStdinMarker_StillCertified()
    {
        Assert.True(LineStreamRegistry.TryCreate("cat", Array.Empty<string>(), out _));
        Assert.True(LineStreamRegistry.TryCreate("cat", new[] { "-" }, out _));
    }

    // ── THE criterion: cat f | grep x | sort streams, byte-identical ─────────

    [Fact]
    public void Streamed_CatGrepSort_TheNinetyPercentShape_ByteIdenticalToUnfused()
    {
        // S2's headline acceptance criterion. The -Fallback THROWS, so this passing
        // proves the chain took the STREAMING lane — no per-line PSObject — and the
        // equality proves it is byte-for-byte the unfused pipeline.
        var f = WriteUtf8("corpus.txt", BuildCorpus());
        var q = f.Replace("'", "''");
        AssertStreamedMatchesUnfused(
            $"Invoke-BashCat '{q}' | Invoke-BashGrep x | Invoke-BashSort",
            $"@(@('cat','{q}'),@('grep','x'),@('sort'))");
    }

    [Fact]
    public void Streamed_CatGrepSortUniq_ByteIdenticalToUnfused()
    {
        var f = WriteUtf8("corpus2.txt", BuildCorpus());
        var q = f.Replace("'", "''");
        AssertStreamedMatchesUnfused(
            $"Invoke-BashCat '{q}' | Invoke-BashGrep x | Invoke-BashSort -u | Invoke-BashUniq -c",
            $"@(@('cat','{q}'),@('grep','x'),@('sort','-u'),@('uniq','-c'))");
    }

    [Fact]
    public void Streamed_CatSortNumeric_ByteIdenticalToUnfused()
    {
        var sb = new StringBuilder();
        for (int i = 200; i > 0; i -= 7) sb.Append(i).Append('\n');
        var f = WriteUtf8("nums.txt", sb.ToString());
        var q = f.Replace("'", "''");
        AssertStreamedMatchesUnfused(
            $"Invoke-BashCat '{q}' | Invoke-BashSort -n",
            $"@(@('cat','{q}'),@('sort','-n'))");
    }

    [Fact]
    public void Streamed_CatWithNoTrailingNewline_FallsBackAndStaysByteIdentical()
    {
        // The decline path end-to-end: a no-final-newline file must produce the SAME
        // bytes as the unfused pipeline by going through the fallback, which here does
        // the real work.
        var f = WriteUtf8("nonl2.txt", "xb\nxa\nxc");
        var q = f.Replace("'", "''");
        var inner = $"Invoke-BashCat '{q}' | Invoke-BashGrep x | Invoke-BashSort";
        Assert.Equal(
            RenderScript(inner),
            RenderScript($"Invoke-BashFusedPipeline -Stages @(@('cat','{q}'),@('grep','x'),@('sort')) "
                       + $"-Fallback {{ {inner} }}"));
    }

    private static string BuildCorpus()
    {
        var sb = new StringBuilder();
        string[] words = { "xray", "alpha", "xenon", "beta", "xylem", "café", "x🚀", "xray" };
        for (int i = 0; i < words.Length; i++) sb.Append(words[i]).Append('\n');
        return sb.ToString();
    }
}
