using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Word splitting of an unquoted expansion (bash "Word Splitting"): the pure splitter, the
/// <c>ConvertTo-BashWords</c> cmdlet the transpiler emits for <c>for f in $(cmd)</c> / <c>cmd $(cmd)</c>,
/// and the <c>Invoke-BashRedirect</c> / <c>Invoke-BashEnv</c> behaviours the same change relies on.
/// Expected values are bash 5.2 (oracle-checked; end to end in
/// <c>ExpansionRedirectEnvDifferentialTests</c>).
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public class ConvertToBashWordsTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public ConvertToBashWordsTests(SharedPwshFixture fixture) => _fixture = fixture;

    // Some scripts set $env:IFS / $env:PSB_ENVTEST (the class runs alone in the cwd collection); the scope restores them.
    private CmdResult Run(string script)
    {
        using var env = PsBash.Testing.ProcessEnv.Preserve("IFS", "PSB_ENVTEST");
        return CmdResult.Run(_fixture.AcquireFresh(), script);
    }

    // ───────────── pure splitter ─────────────

    [Theory]
    [InlineData("a b c", null, "a|b|c")]
    [InlineData("  a   b  ", null, "a|b")]
    [InlineData("a\nb\tc", null, "a|b|c")]
    [InlineData("", null, "")]
    [InlineData("   ", null, "")]
    [InlineData("a:b c", ":", "a|b c")]
    [InlineData("a::b:", ":", "a||b")]
    [InlineData(":a", ":", "|a")]
    [InlineData(" a : b ", " :", "a|b")]
    [InlineData("a b", "", "a b")]
    [InlineData("a, b", ", ", "a|b")]
    public void Split_FollowsBashIfsRules(string text, string? ifs, string expectedJoined)
    {
        var words = BashWordSplitter.Split(text, ifs);

        Assert.Equal(expectedJoined, string.Join("|", words));
    }

    // Unquoted $* / $@ / `=$*=` / `a$x` (bash 5.2, oracle-checked): values joined with IFS[0], affixes glued, then split.
    // `[]` is the empty-field marker, `#` separates fields.
    [Theory]
    [InlineData("", "", "a b|c", null, "a#b#c")]
    [InlineData("=", "=", "a b|c", null, "=a#b#c=")]
    [InlineData("=", "=", "|", null, "=#=")]
    [InlineData("", "", "|", null, "")]
    [InlineData("", "", "|", "x", "[]")]
    [InlineData("=", "=", "|", "x", "=#=")]
    [InlineData("", "", "a||b", "x", "a#[]#b")]
    [InlineData("", "", "a||b", "", "a#b")]
    [InlineData("=", "=", "a||b", "", "=a#b=")]
    [InlineData("=", "=", "|", "", "=#=")]
    [InlineData("", "", "|", "", "")]
    [InlineData("=", "=", "a b|", null, "=a#b#=")]
    [InlineData("=", "=", null, null, "==")]
    [InlineData("a", "", "1 2", " ", "a1#2")]
    public void AffixFields_JoinsWithFirstIfsCharThenSplits(string prefix, string suffix, string? values, string? ifs, string expected)
    {
        var list = values is null ? Array.Empty<string?>() : values.Split('|');

        var fields = BashWordSplitter.AffixFields(prefix, suffix, list, ifs);

        Assert.Equal(expected, string.Join("#", fields.Select(f => f.Length == 0 ? "[]" : f)));
    }

    // The prefix and suffix are text glued on, never split (`"a b"$x`, `"$d"/$x` with d='My Files'); a quoted affix starts a
    // field even when empty (`""$A""` with A='  abc  def  ' is "", abc, def, ""). Oracle-checked against bash 5.2.
    [Theory]
    [InlineData("a b", "", "c", null, false, false, "a bc")]
    [InlineData("My Files", "/c", "", null, false, false, "My Files/c")]
    [InlineData("", "My Files", "c", null, false, false, "cMy Files")]
    [InlineData("x:y", "", "1:2", ":", false, false, "x:y1#2")]
    [InlineData("", "", "  abc  def  ", null, true, true, "[]#abc#def#[]")]
    [InlineData("", "", "abc", null, true, true, "abc")]
    [InlineData("", "", "", null, true, false, "[]")]
    [InlineData("", "", "", null, false, false, "")]
    [InlineData("", "", " ", null, true, false, "[]")]
    [InlineData("", "", ",a", " ,", true, false, "[]#a")]
    [InlineData("", "", "", "", true, false, "[]")]
    [InlineData("", "", "", "", false, false, "")]
    public void AffixFields_AffixesAreNotSplitAndQuotedOnesAnchor(string prefix, string suffix, string value, string? ifs,
        bool anchorPrefix, bool anchorSuffix, string expected)
    {
        var fields = BashWordSplitter.AffixFields(prefix, suffix, new[] { value }, ifs, anchorPrefix, anchorSuffix);

        Assert.Equal(expected, string.Join("#", fields.Select(f => f.Length == 0 ? "[]" : f)));
    }

    // Pattern text: what the script quoted arrives escaped and matches itself (null pattern when no active glob char
    // remains), while the value and unquoted text beside it stay active. `Text` is the word when nothing matches.
    [Theory]
    [InlineData(@"a\[b\]", "", "", "a[b]", null)]                       // "a[b]"$e
    [InlineData(@"\*", "", "", "*", null)]                              // '*'$e
    [InlineData(@"photo\[1\]", "", ".jpg", "photo[1].jpg", null)]
    [InlineData(@"\*", "", "*.txt", "**.txt", @"\**.txt")]              // '*'$pat
    [InlineData("[", "]", "ab", "[ab]", "[ab]")]                        // [$set]
    [InlineData("", @"\*", @"a\", @"a\*", null)]                        // a value that ends in a backslash escapes nothing quoted
    [InlineData("", "", @"a\*b", @"a\*b", @"a\*b")]                     // inside a value it escapes, as in bash
    [InlineData("", "", @"a\", @"a\", null)]
    public void AffixFields_QuotedTextMatchesItself(string prefix, string suffix, string value, string text, string? pattern)
    {
        var field = Assert.Single(BashWordFields.Expand(
            BashWordSplitter.AffixParts(prefix, suffix, new object?[] { value }, false, false), null, extglob: false));

        Assert.Equal(text, field.Text);
        Assert.Equal(pattern, field.Pattern);
    }

    // Windows: in a path that starts with a drive every backslash separates, whoever wrote it.
    [InlineData(@"C:\dir\", @"*.txt", @"C:\dir\*.txt", "C:/dir/*.txt")]
    [InlineData(@"C:\d[1]\", "*", @"C:\d[1]\*", @"C:/d\[1\]/*")]
    [InlineData("", @"C:\dir\*", @"C:\dir\*", "C:/dir/*")]
    [SkippableTheory]
    [Trait("Platform", "Windows")]
    public void AffixFields_WindowsDrivePath_KeepsItsSeparators(string prefix, string value, string text, string pattern)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a backslash is a file name character elsewhere");
        object?[] parts = prefix.Length > 0
            ? new object?[] { BashWordFields.Quoted, prefix, BashWordFields.Split, value }
            : new object?[] { BashWordFields.Split, value };
        var field = Assert.Single(BashWordFields.Expand(parts, null, extglob: false));

        Assert.Equal(text, field.Text);
        Assert.Equal(pattern, field.Pattern);
    }

    [Fact]
    public void Cmdlet_PrefixSuffixFields_SplitsLikeBash()
    {
        // Default IFS (the test runspace leaves it unset; it is process-wide, so tests do not change it).
        var r = Run("(@(ConvertTo-BashWords -Prefix '=' -Suffix '=' -Fields @('a b', '')) | ForEach-Object { '<' + $_ + '>' }) -join ''").AssertSuccess();

        Assert.Equal("<=a><b><=>", r.Stdout);
    }

    [Fact]
    public void Cmdlet_NoFields_IsTheAffixesAlone()
    {
        var r = Run("@(ConvertTo-BashWords -Prefix '=' -Suffix '=' -Fields @()) -join '|'").AssertSuccess();

        Assert.Equal("==", r.Stdout);
    }

    [Theory]
    [InlineData("*", true)]
    [InlineData("a?c", true)]
    [InlineData("[ab]", true)]
    [InlineData("plain", false)]
    public void HasGlobChars_DetectsPatternCharacters(string word, bool expected) =>
        Assert.Equal(expected, BashWordSplitter.HasGlobChars(word));

    // An extglob group in an expansion's value globs only under `shopt -s extglob` (bash: `${undef:-@(foo|bar).py}`).
    [Theory]
    [InlineData("@(foo|bar).py", true, true)]
    [InlineData("+(a)", true, true)]
    [InlineData("!(x)", true, true)]
    [InlineData("@(foo|bar).py", false, false)]
    [InlineData("a@b(c", true, false)]
    public void HasGlobChars_ExtglobGroup_OnlyWithExtglob(string word, bool extglob, bool expected) =>
        Assert.Equal(expected, BashWordSplitter.HasGlobChars(word, extglob));

    [Theory]
    [InlineData("*", @"C:\work\x", @"C:\work", "x")]
    [InlineData("d/*", @"C:\work\d\y", @"C:\work", "d/y")]
    [InlineData("/c/*", @"C:\other\z", @"C:\work", @"C:\other\z")]
    [InlineData("C:\\*", @"C:\other\z", @"C:\work", @"C:\other\z")]
    public void RelativizeMatch_RelativePatternGivesRelativePath(string pattern, string match, string cwd, string expected)
    {
        if (!OperatingSystem.IsWindows()) return; // drive-letter forms only exist on Windows
        Assert.Equal(expected, BashWordSplitter.RelativizeMatch(pattern, match, cwd));
    }

    // ───────────── cmdlet ─────────────

    [Fact]
    public void Cmdlet_SplitsOnWhitespaceByDefault()
    {
        var r = Run("@(ConvertTo-BashWords 'a b  c').Count; ConvertTo-BashWords 'a b  c'").AssertSuccess();

        Assert.Equal(new[] { "3", "a", "b", "c" }, r.Lines);
    }

    [Fact]
    public void Cmdlet_EmptyOrBlankTextYieldsNoWord()
    {
        var r = Run("@(ConvertTo-BashWords '').Count; @(ConvertTo-BashWords '   ').Count; @(ConvertTo-BashWords $null).Count")
            .AssertSuccess();

        Assert.Equal(new[] { "0", "0", "0" }, r.Lines);
    }

    [Fact]
    public void Cmdlet_HonoursIfsFromTheBashVariableStore()
    {
        var r = Run("$env:IFS = ':'; try { ConvertTo-BashWords 'a:b c' } finally { $env:IFS = $null }").AssertSuccess();

        Assert.Equal(new[] { "a", "b c" }, r.Lines);
    }

    [Fact]
    public void Cmdlet_GlobWordWithoutMatchStaysLiteral()
    {
        var r = Run("ConvertTo-BashWords 'no_such_prefix_*'").AssertSuccess();

        Assert.Equal(new[] { "no_such_prefix_*" }, r.Lines);
    }

    [Fact]
    public void Cmdlet_GlobWordExpandsToRelativeMatches()
    {
        var previousCwd = Environment.CurrentDirectory;
        var dir = Path.Combine(Path.GetTempPath(), "psb-w-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "x"), "1");
            File.WriteAllText(Path.Combine(dir, "y"), "2");
            var r = Run($"Push-Location '{dir}'; [Environment]::CurrentDirectory = '{dir}'; try {{ ConvertTo-BashWords '*' }} finally {{ Pop-Location }}")
                .AssertSuccess();

            Assert.Equal(new[] { "x", "y" }, r.Lines);
        }
        finally { Environment.CurrentDirectory = previousCwd; Directory.Delete(dir, true); }
    }

    // ───────────── Invoke-BashRedirect: a target that cannot be opened ─────────────

    [Fact]
    public void Redirect_MissingDirectory_FailsWithBashMessageAndStatus1()
    {
        // Non-terminating (outside `set -e`): a terminating error would abort every later
        // statement in an emitted `try { }`. Upstream is stopped instead, so status 1 + stderr.
        Run("@() | Invoke-BashRedirect -Path 'nodir_psb/f'")
            .AssertFailed(1, "bash: nodir_psb/f: No such file or directory");
    }

    [Fact]
    public void Redirect_NoRecords_StillCreatesAndTruncatesTarget()
    {
        var file = Path.Combine(Path.GetTempPath(), "psb-r-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(file, "old content");
        try
        {
            Run($"@() | Invoke-BashRedirect -Path '{file}'").AssertSuccess();
            Assert.Equal("", File.ReadAllText(file));

            Run($"@() | Invoke-BashRedirect -Path '{file}.new' -Append").AssertSuccess();
            Assert.True(File.Exists(file + ".new"));
        }
        finally
        {
            File.Delete(file);
            File.Delete(file + ".new");
        }
    }

    // ───────────── Invoke-BashEnv: stdin is bound and ignored ─────────────

    [Fact]
    public void Env_AcceptsAndIgnoresPipelineInput()
    {
        var r = Run("$env:PSB_ENVTEST = 'v'; try { 'ignored' | Invoke-BashEnv | Where-Object { $_.BashText -eq 'PSB_ENVTEST=v' } } finally { $env:PSB_ENVTEST = $null }")
            .AssertSuccess();

        Assert.Single(r.Lines);
    }

    [Fact]
    public void Env_RunsOnceWithoutInput()
    {
        var r = Run("$env:PSB_ENVTEST = 'v'; try { @(Invoke-BashEnv | Where-Object { $_.BashText -eq 'PSB_ENVTEST=v' }).Count } finally { $env:PSB_ENVTEST = $null }")
            .AssertSuccess();

        Assert.Equal("1", Assert.Single(r.Lines));
    }

    [Fact]
    public void Env_WithManyInputRecords_StillRunsOnce()
    {
        var r = Run("$env:PSB_ENVTEST = 'v'; try { @(1..5 | Invoke-BashEnv | Where-Object { $_.BashText -eq 'PSB_ENVTEST=v' }).Count } finally { $env:PSB_ENVTEST = $null }")
            .AssertSuccess();

        Assert.Equal("1", Assert.Single(r.Lines));
    }

    // Runs a script whose pipeline is expected to end in a terminating error; returns exit status + message.
}
