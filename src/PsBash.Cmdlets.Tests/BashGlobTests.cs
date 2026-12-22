using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Pathname expansion (the shell's filename-expansion step): the pure <see cref="BashGlob"/> engine and the
/// <c>ConvertTo-BashGlob</c> cmdlet the transpiler emits for every unquoted glob word. Expected values are
/// bash 5.2 in a C.UTF-8 locale (oracle-checked; end to end in <c>PathnameExpansionDifferentialTests</c>).
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public class BashGlobTests : IClassFixture<SharedPwshFixture>, IDisposable
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _dir;

    public BashGlobTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _dir = Path.Combine(Path.GetTempPath(), "psb-g-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(_dir, "sub"));
        foreach (var f in new[] { "x", "y.txt", ".hid", "Zed", "apple", Path.Combine("sub", "a1"),
                     Path.Combine("sub", "a[1]"), Path.Combine("sub", "b1"), Path.Combine("sub", ".dot") })
            File.WriteAllText(Path.Combine(_dir, f), "v\n");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private string Glob(string pattern, bool dotGlob = false) =>
        string.Join("|", BashGlob.Expand(pattern, _dir, dotGlob));

    // ───────────── engine ─────────────

    [Theory]
    [InlineData("*", "Zed|apple|sub|x|y.txt")]                 // ordinal (C locale) order, no hidden files
    [InlineData("*.txt", "y.txt")]
    [InlineData("?.txt", "y.txt")]
    [InlineData("[xy]*", "x|y.txt")]
    [InlineData("[!x]*", "Zed|apple|sub|y.txt")]
    [InlineData("[^x]*", "Zed|apple|sub|y.txt")]
    [InlineData("[[:upper:]]*", "Zed")]
    [InlineData("[[:alpha:]]*", "Zed|apple|sub|x|y.txt")]
    [InlineData("[a-s]*", "apple|sub")]
    [InlineData(".*", ".hid")]                                // `.` and `..` are never matched by a glob
    [InlineData("sub/*", "sub/a1|sub/a[1]|sub/b1")]            // names keep the form the pattern was written in
    [InlineData("sub/a?", "sub/a1")]
    [InlineData("*/", "sub/")]                                 // trailing slash: directories only, slash kept
    [InlineData("*/a1", "sub/a1")]
    [InlineData("s*/*1", "sub/a1|sub/b1")]
    [InlineData("./*.txt", "./y.txt")]
    [InlineData("sub/../*.txt", "sub/../y.txt")]
    [InlineData("*.zz", "")]
    [InlineData("nosuch/*", "")]
    [InlineData("sub/x*", "")]
    public void Expand_MatchesLikeBash(string pattern, string expected) =>
        Assert.Equal(expected, Glob(pattern));

    [Fact]
    public void Expand_RepeatedGlobStarListsEachPathOnce() =>
        Assert.Equal("sub/a1|sub/b1",
            string.Join("|", BashGlob.Expand("**/**/*1", _dir, false, globStar: true)
                .Where(x => x.StartsWith("sub/"))));

    [Fact]
    public void Expand_DotGlobIncludesHiddenNamesButNeverDotOrDotDot() =>
        Assert.Equal(".hid|Zed|apple|sub|x|y.txt", Glob("*", dotGlob: true));

    /// <summary><c>shopt -u globskipdots</c>: a component that starts with a literal dot also matches <c>.</c> and
    /// <c>..</c>, sorted first (bash 5.2: <c>echo .*</c> prints <c>. .. .hid</c>); <c>*</c> still never does.</summary>
    [Fact]
    public void Expand_GlobSkipDotsOff_DotPatternMatchesDotAndDotDot()
    {
        string G(string p, bool dot = false) => string.Join("|", BashGlob.Expand(p, _dir, dot, skipDots: false));
        Assert.Equal(".|..|.hid", G(".*"));
        Assert.Equal("..", G(".?"));
        Assert.Equal("sub/.|sub/..|sub/.dot", G("sub/.*"));
        Assert.Equal(".hid|Zed|apple|sub|x|y.txt", G("*", dot: true));
        Assert.Equal(".hid", Glob(".*"));                     // on (the default): never
    }

    /// <summary>GLOBIGNORE splits at <c>:</c> but not inside a bracket expression (<c>[[:alnum:]]*</c> is one pattern).</summary>
    [Theory]
    [InlineData("[[:alnum:]]*", 0, 10)]
    [InlineData("[![:alnum:]]*:x", 0, 11)]
    [InlineData("[]:]x", 0, 3)]
    [InlineData("[!]a]", 0, 4)]
    [InlineData("[a\\]]", 0, 4)]
    [InlineData("[abc", 0, -1)]
    [InlineData("a:[b]", 2, 4)]
    public void BracketEnd_SkipsClassNamesAndALeadingBracket(string text, int open, int expected) =>
        Assert.Equal(expected, BashGlob.BracketEnd(text, open));

    [Fact]
    public void Expand_HiddenNameNeedsALiteralLeadingDotInThePattern()
    {
        Assert.Equal("", Glob("?hid"));
        Assert.Equal("", Glob("[.]hid"));
        Assert.Equal(".hid", Glob(".h*"));
        Assert.Equal("sub/.dot", Glob("sub/.*"));
    }

    [Fact]
    public void Expand_AbsolutePatternGivesAbsolutePaths()
    {
        string root = _dir.Replace('\\', '/');

        Assert.Equal(root + "/y.txt", Glob(root + "/*.txt"));
        Assert.Equal(root + "/sub/a1|" + root + "/sub/a[1]|" + root + "/sub/b1", Glob(root + "/sub/*"));
    }

    /// <summary>
    /// REGRESSION: <c>S=/c/Users/me/x; ls $S/stk*.txt</c> listed nothing (the word stayed <c>/c/Users/me/x/stk*.txt</c>).
    /// The emitter maps git-bash (<c>/c/</c>), WSL (<c>/mnt/c/</c>) and <c>/tmp</c> spellings only in LITERAL words; a
    /// prefix that arrives by expansion reached the run-time glob as is, which looked for <c>C:\c\Users\...</c>. The
    /// matches are spelled as the literal word's are (<c>echo /c/x/*</c> prints <c>C:/x/...</c>).
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Expand_UnixDriveAndTmpPrefixes_ResolveAsALiteralWordDoes()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "/c/ and /tmp are directories of their own elsewhere");
        string native = _dir.Replace('\\', '/');                                   // C:/Users/.../psb-g-x
        string gitBash = "/" + char.ToLowerInvariant(native[0]) + native[2..];      // /c/Users/.../psb-g-x

        Assert.Equal(native + "/y.txt", Glob(gitBash + "/*.txt"));
        Assert.Equal(native + "/sub/a1|" + native + "/sub/b1", Glob(gitBash + "/sub/?1"));
        Assert.Equal(native + "/y.txt", Glob("/mnt" + gitBash + "/*.txt"));

        // /tmp is the caller's temporary folder (ShellTmp), as `cat /tmp/x` and `> /tmp/x` take it.
        string temp = PsBash.Core.ShellTmp.Dir();
        string name = "psb-gt-" + Guid.NewGuid().ToString("N")[..8];
        Directory.CreateDirectory(Path.Combine(temp, name));
        try
        {
            File.WriteAllText(Path.Combine(temp, name, "stk1.txt"), "v\n");
            Assert.Equal(temp.Replace('\\', '/').TrimEnd('/') + "/" + name + "/stk1.txt", Glob("/tmp/" + name + "/stk*.txt"));
        }
        finally { Directory.Delete(Path.Combine(temp, name), true); }
    }

    /// <summary>
    /// A literal backslash (quoted: <c>'C:\dir\'*.txt</c>, so <c>\\</c> in the pattern) is a separator on Windows: no
    /// file name can hold one. It was matched as a name character, so the word never expanded (and <c>ls</c> then
    /// listed bare names). The matches keep the separators as typed.
    /// </summary>
    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Expand_LiteralBackslashIsASeparatorOnWindows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a backslash is a file name character elsewhere");
        string root = BashGlobText.Escape(_dir);   // C:\\Users\\…  (each backslash literal)

        Assert.Equal(_dir + @"\y.txt", Glob(root + @"\\*.txt"));
        Assert.Equal(@"sub\a1|sub\b1", Glob(@"sub\\?1"));
        Assert.Equal(@"sub\", Glob(@"s*\\"));                       // trailing: directories only, separator kept
        Assert.Equal(@"sub/a1|sub/b1", Glob(@"sub/?1"));            // `/` stays `/`
        Assert.Equal(@"sub\a1|sub\b1", Glob(@"sub\\\\?1"));         // a doubled separator collapses like `//`
        // The drive alone: `C:\` + pattern resolves from the root.
        string drive = _dir[..2];
        Assert.Contains(drive + @"\" + _dir[3..].Split('\\')[0], Glob(drive + @"\\*").Split('|'));
    }

    /// <summary>
    /// REGRESSION (v0.14.3 to v0.15.10, Windows): <c>\\*</c> listed the root of the current drive, and so did <c>$dir\\*</c>
    /// with an empty dir. In bash the backslash begins a file name, which matches nothing: the word stays text. Only a
    /// backslash after a name or a drive letter is a separator. Tested with the Windows reading on every platform; in a
    /// pattern <c>\\</c> is ONE literal backslash.
    /// </summary>
    [Theory]
    [InlineData(@"\\*")]                      // the words \\*, $e\\* and "$e"\\*
    [InlineData(@"\\?")]
    [InlineData(@"\\[a-z]*")]
    [InlineData(@"\\**")]
    [InlineData(@"\\\\*")]                    // the word \\\\*
    [InlineData(@"\\*/x")]
    [InlineData(@"\\*/")]
    [InlineData(@"\\*\\a1")]
    [InlineData(@"\\\\server\\share\\*")]     // UNC is text too: with an empty variable it would reach a server nobody wrote
    [InlineData(@"/\\*")]                     // a name in the root that begins with a backslash
    [InlineData(@"./\\*")]
    [InlineData(@"sub/\\*")]
    [InlineData(@"C:/\\*")]
    public void Expand_ANameThatBeginsWithABackslash_IsNoRoot(string pattern)
    {
        Assert.Empty(BashGlob.Expand(pattern, _dir, dotGlob: true, windows: true));
        Assert.Empty(BashGlob.Expand(pattern, _dir, dotGlob: true, globStar: true, windows: true));
    }

    /// <summary>What the script wrote stays a path: a backslash after a name separates, and <c>/*</c> is the root as in bash.</summary>
    [Fact]
    public void Expand_ABackslashAfterAName_Separates()
    {
        string G(string p) => string.Join("|", BashGlob.Expand(p, _dir, false, windows: true));
        Assert.Equal(@"sub\a1|sub\b1", G(@"sub\\?1"));
        Assert.Equal(@"sub\a1|sub\b1", G(@"sub\\\\?1"));
        Assert.Equal(@".\y.txt", G(@".\\*.txt"));
        Assert.Equal(@"sub\a1", G(@"s*\\a1"));
        Assert.NotEmpty(G("/*"));
    }

    /// <summary>The same rule for a word a command expands itself (a direct module call), where <c>\</c> is a plain character.</summary>
    [Theory]
    [InlineData(@"\*", true)]
    [InlineData(@"\\server\share\*", true)]
    [InlineData(@"sub/\*", true)]
    [InlineData(@"dir\*", false)]
    [InlineData(@"C:\*", false)]
    [InlineData("/*", false)]
    [InlineData("*", false)]
    [InlineData("", false)]
    public void BeginsNameWithBackslash_IsTheRuleForAPlainWord(string word, bool expected) =>
        Assert.Equal(expected, BashGlobText.BeginsNameWithBackslash(word, windows: true));

    /// <summary>Every path into a drive root, on the real system: nothing is listed. The words are only printed.</summary>
    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Cmdlets_LeaveADrivelessBackslashAsText()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a backslash is a file name character elsewhere");
        var r = Run(InDir(@"ConvertTo-BashGlob '\\*'; ConvertTo-BashWords -Prefix '' -Suffix '\\*' -Fields @(''); Resolve-BashGlob '\*'; "
            + @"ConvertTo-BashGlob '\\\\server\\share\\*'; ConvertTo-BashWords 'C:\/\*'")).AssertSuccess();
        Assert.Equal(5, r.Lines.Count);
        Assert.All(r.Lines.Take(4), l => Assert.StartsWith(@"\", l));
        Assert.Equal(@"C:\/\*", r.Lines[4]);
    }

    [Fact]
    public void Expand_EscapedGlobCharactersMatchThemselves()
    {
        // `sub/a\[*` : the bracket is a literal, the star a glob.
        Assert.Equal("sub/a[1]", Glob(@"sub/a\[*"));
        // A quoted star in the middle of a pattern: `a\*` has no glob character left.
        Assert.False(BashGlob.HasPattern(@"a\*"));
        Assert.Equal("a*", BashGlob.Unescape(@"a\*"));
    }

    [Theory]
    [InlineData("*", true)]
    [InlineData("a?c", true)]
    [InlineData("[ab]", true)]
    [InlineData("[a", false)]                                 // an unterminated class is literal
    [InlineData("[]", false)]
    [InlineData(@"\*", false)]
    [InlineData(@"\\*", true)]
    [InlineData("plain", false)]
    [InlineData(@"[hello\]", false)]                          // a quoted ] cannot close the class: [hello"]"
    [InlineData(@"[a\]b]", true)]                             // ...but a later unescaped one does
    public void HasPattern_DetectsUnescapedGlobCharacters(string pattern, bool expected) =>
        Assert.Equal(expected, BashGlob.HasPattern(pattern));

    [Theory]
    [InlineData("plain", "plain")]
    [InlineData("a*b", @"a\*b")]
    [InlineData("a?b[c]", @"a\?b\[c\]")]
    [InlineData("]", @"\]")]
    [InlineData(@"a\b", @"a\\b")]
    [InlineData("+(a)|b", @"+\(a\)\|b")]
    [InlineData("", "")]
    public void Escape_MakesQuotedTextMatchItself(string text, string expected)
    {
        Assert.Equal(expected, BashGlobText.Escape(text));
        Assert.Equal(text, BashGlob.Unescape(BashGlobText.Escape(text)));
        Assert.False(BashGlob.HasPattern(BashGlobText.Escape(text)));
    }

    // ───────────── cmdlet ─────────────

    private CmdResult Run(string script) => CmdResult.Run(_fixture.AcquireFresh(), script);

    private string InDir(string body) =>
        $"Invoke-BashShopt -u nullglob; Invoke-BashShopt -u failglob; Invoke-BashShopt -u dotglob; " +
        $"Push-Location '{_dir}'; [Environment]::CurrentDirectory = '{_dir}'; try {{ {body} }} finally {{ Pop-Location }}";

    [Fact]
    public void Cmdlet_ExpandsRelativeAndSorted()
    {
        var r = Run(InDir("ConvertTo-BashGlob '*'")).AssertSuccess();

        Assert.Equal(new[] { "Zed", "apple", "sub", "x", "y.txt" }, r.Lines);
    }

    [Fact]
    public void Cmdlet_NoMatchKeepsTheLiteralWithEscapesRemoved()
    {
        var r = Run(InDir("ConvertTo-BashGlob '*.zz'; ConvertTo-BashGlob 'a\\*b*'")).AssertSuccess();

        Assert.Equal(new[] { "*.zz", "a*b*" }, r.Lines);
    }

    [Fact]
    public void Cmdlet_NullglobGivesNoWord_DotglobShowsHidden()
    {
        var r = Run(InDir(
            "Invoke-BashShopt -s nullglob; @(ConvertTo-BashGlob '*.zz').Count; " +
            "Invoke-BashShopt -s dotglob; ConvertTo-BashGlob '.*'; ConvertTo-BashGlob '*'")).AssertSuccess();

        Assert.Equal(new[] { "0", ".hid", ".hid", "Zed", "apple", "sub", "x", "y.txt" }, r.Lines);
    }

    [Fact]
    public void Cmdlet_Failglob_ErrorsWithStatus1AndNoOutput()
    {
        var pwsh = _fixture.AcquireFresh();
        pwsh.AddScript(InDir("$global:LASTEXITCODE = 0; Invoke-BashShopt -s failglob; " +
            "try { ConvertTo-BashGlob '*.zz' } catch { $_.Exception.Message }; $global:LASTEXITCODE"));
        var output = pwsh.Invoke().Select(o => o?.ToString() ?? "").ToList();
        pwsh.Commands.Clear();

        Assert.Equal(new[] { "bash: no match: *.zz", "1" }, output);
    }

    [Fact]
    public void Cmdlet_MatchedNameThatLooksLikeAClassIsReturnedAsIs()
    {
        var r = Run(InDir("ConvertTo-BashGlob 'sub/a*'")).AssertSuccess();

        Assert.Equal(new[] { "sub/a1", "sub/a[1]" }, r.Lines);
    }

    /// <summary>What the transpiler emits for <c>ls 'C:\dir\'*.txt</c>: the quoted prefix escaped, each backslash doubled.</summary>
    [SkippableFact]
    [Trait("Platform", "Windows")]
    public void Cmdlet_QuotedWindowsDirectoryPrefixExpands()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a backslash is a file name character elsewhere");
        string pattern = BashGlobText.Escape(_dir + @"\") + "*.txt";

        var r = Run(InDir($"ConvertTo-BashGlob '{pattern}'; ConvertTo-BashGlob '{BashGlobText.Escape(_dir + @"\")}*.zz'")).AssertSuccess();

        Assert.Equal(new[] { _dir + @"\y.txt", _dir + @"\*.zz" }, r.Lines);
    }

    [Fact]
    public void Cmdlet_ShoptStateIsPerRunspace()
    {
        InvokeBashShoptCommand.ResetForTests();
        var r = Run("Invoke-BashShopt -s nullglob; Invoke-BashShopt nullglob").AssertSuccess();
        Assert.Equal("nullglob       \ton", Assert.Single(r.Lines));

        // another session (runspace) starts from the defaults; one command's `shopt -s` must not leak.
        using var other = PwshTestFixture.Create();
        var r2 = CmdResult.Run(other, "Invoke-BashShopt nullglob");
        Assert.Equal("nullglob       \toff", Assert.Single(r2.Lines));
    }
}
