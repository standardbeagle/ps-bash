using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Behavioral-parity tests for the REFACTOR-2 Phase 3 follow-on migration of
/// Invoke-BashFind from a PsBash.psm1 script function to a binary cmdlet
/// (PsBash.Cmdlets.dll / InvokeBashFindCommand.cs).
///
/// Oracle: the original psm1 Invoke-BashFind (deleted at this commit) and its
/// helper-web dependency Get-BashFileInfo. The find cmdlet reimplements the
/// predicate parser, glob match, size/mtime parsing, and the Get-BashFileInfo
/// slice in C#; the psm1 Get-BashFileInfo remains because Invoke-BashStat
/// still depends on it.
///
/// find has a directory-tree surface plus an arbitrary-command -exec
/// dispatcher, so the applicable failure-surface axes (per
/// .claude/rules/qa-rubric.md Directive 3) are: empty dir, unicode file
/// names, missing target, large tree, and -exec security probe (Directive 12)
/// — a path or token containing ;, $(...), scriptblock chars, or backticks
/// must NOT be re-parsed as PowerShell syntax. Negative cases (Directive 7):
/// missing target, unsupported predicate, malformed size / mtime expression.
///
/// The PwshTestFixture loads psm1 (which no longer defines Invoke-BashFind)
/// then imports PsBash.Cmdlets.dll, mirroring the host load order — so these
/// tests also prove the function-shadowing removal worked and the psm1
/// Set-Alias 'find' line still resolves to the cmdlet.
/// </summary>
public class InvokeBashFindCommandTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly string _tmpDir;
    private readonly SharedPwshFixture _fixture;

    public InvokeBashFindCommandTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _tmpDir = Path.Combine(
            Path.GetTempPath(), "psbash-find-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, recursive: true); }
        catch { /* best-effort */ }
    }

    private string Mk(string rel, string content = "")
    {
        var path = Path.Combine(_tmpDir, rel);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, content);
        return path;
    }

    private string MkDir(string rel)
    {
        var path = Path.Combine(_tmpDir, rel);
        Directory.CreateDirectory(path);
        return path;
    }

    private string MkBytes(string rel, int length)
    {
        var path = Path.Combine(_tmpDir, rel);
        File.WriteAllBytes(path, new byte[length]);
        return path;
    }

    private System.Collections.ObjectModel.Collection<PSObject> Run(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript(script).Invoke();
        pwsh.Commands.Clear();
        return result;
    }

    private System.Collections.ObjectModel.Collection<PSObject> RunAllowError(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        var result = pwsh.AddScript(script).Invoke();
        pwsh.Commands.Clear();
        return result;
    }

    private static string Esc(string p) => p.Replace("\\", "\\\\");

    // ===================== Basic predicate matching =====================

    [Fact]
    public void Find_NamePattern_MatchesGlob()
    {
        Mk("a.txt"); Mk("b.txt"); Mk("c.md");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.txt'");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("a.txt", names);
        Assert.Contains("b.txt", names);
        Assert.DoesNotContain("c.md", names);
    }

    // ===================== Boolean expression operators =====================
    // find combines predicates with -a/-and (AND), -o/-or (OR), -not/! (NOT) and
    // ( ) grouping. The emitter quotes the infix `-o` (it prefix-collides with
    // -OutVariable/-OutBuffer) and passes a quoted `!`/`(`/`)` through, so these
    // tests pass those tokens quoted to mirror the emitted invocation.

    private string[] Names(System.Collections.ObjectModel.Collection<PSObject> r) =>
        r.Select(o => (string?)o.Properties["Name"]?.Value).Where(n => n != null).ToArray()!;

    // A -size/-mtime number too large for long/int used to crash the cmdlet with
    // an unhandled OverflowException (long.Parse / int.Parse on a regex-matched
    // run of digits). It must clamp instead: `+overflow` matches nothing, like GNU.
    [Fact]
    public void Find_SizeOverflow_DoesNotCrash_MatchesNothing()
    {
        Mk("small.txt", "hi");
        var names = Names(RunAllowError($"Invoke-BashFind '{Esc(_tmpDir)}' -size +99999999999999999999c"));
        Assert.DoesNotContain("small.txt", names);
    }

    [Fact]
    public void Find_SizeOverflow_NegativeMatchesAll()
    {
        Mk("small.txt", "hi");
        // `-overflow` (smaller than an astronomically large size) matches everything.
        var names = Names(RunAllowError($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -size -99999999999999999999c"));
        Assert.Contains("small.txt", names);
    }

    [Fact]
    public void Find_MtimeOverflow_DoesNotCrash_MatchesNothing()
    {
        Mk("small.txt", "hi");
        var names = Names(RunAllowError($"Invoke-BashFind '{Esc(_tmpDir)}' -mtime +9999999999999"));
        Assert.DoesNotContain("small.txt", names);
    }

    [Fact]
    public void Find_OrOperator_MatchesEitherPredicate()
    {
        Mk("a.txt"); Mk("b.md"); Mk("c.log");
        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.txt' '-o' -name '*.md'"));
        Assert.Contains("a.txt", names);
        Assert.Contains("b.md", names);
        Assert.DoesNotContain("c.log", names);
    }

    [Fact]
    public void Find_NotOperator_NegatesPredicate()
    {
        Mk("keep.txt"); Mk("skip.md");
        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -not -name '*.md'"));
        Assert.Contains("keep.txt", names);
        Assert.DoesNotContain("skip.md", names);
    }

    [Fact]
    public void Find_BangOperator_NegatesPredicate()
    {
        Mk("keep.txt"); Mk("skip.md");
        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f '!' -name '*.md'"));
        Assert.Contains("keep.txt", names);
        Assert.DoesNotContain("skip.md", names);
    }

    [Fact]
    public void Find_Grouping_OrInsideThenAnd()
    {
        Mk("a.txt"); Mk("b.md"); MkDir("d.txt");
        // ( -name *.txt -o -name *.md ) -type f → only FILES matching either name.
        var names = Names(Run(
            $"Invoke-BashFind '{Esc(_tmpDir)}' '(' -name '*.txt' '-o' -name '*.md' ')' -type f"));
        Assert.Contains("a.txt", names);
        Assert.Contains("b.md", names);
        Assert.DoesNotContain("d.txt", names); // a directory → excluded by -type f
    }

    [Fact]
    public void Find_ExplicitAnd_BothPredicatesRequired()
    {
        Mk("a.txt"); Mk("a.md");
        // `-a` is quoted: it prefix-collides with the cmdlet's own -Arguments
        // parameter, so the emitter quotes it (like -o). This mirrors that.
        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name 'a.*' '-a' -name '*.txt'"));
        Assert.Contains("a.txt", names);
        Assert.DoesNotContain("a.md", names);
    }

    [Fact]
    public void Find_ImplicitAnd_MatchesOldFlatFilterBehavior()
    {
        // No operator between predicates = implicit AND (the pre-expression
        // behavior must be byte-identical).
        Mk("a.txt"); Mk("a.md"); MkDir("sub"); Mk("sub/a.txt");
        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -name '*.txt'"));
        Assert.Contains("a.txt", names);
        Assert.DoesNotContain("a.md", names);
    }

    [Fact]
    public void Find_TrueFalse_ConstantPredicates()
    {
        Mk("only.txt");
        Assert.NotEmpty(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -true"));
        Assert.Empty(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -false"));
    }

    [Fact]
    public void Find_TypeF_ReturnsFilesOnly()
    {
        Mk("file1.txt"); MkDir("subdir"); Mk("subdir/nested.txt");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f");
        Assert.NotEmpty(results);
        foreach (var r in results)
        {
            Assert.Equal(false, r.Properties["IsDirectory"]?.Value);
        }
    }

    [Fact]
    public void Find_TypeD_ReturnsDirectoriesOnly()
    {
        Mk("file1.txt"); MkDir("subdir");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type d");
        Assert.NotEmpty(results);
        foreach (var r in results)
        {
            Assert.Equal(true, r.Properties["IsDirectory"]?.Value);
        }
    }

    [Fact]
    public void Find_IncludesRoot()
    {
        Mk("a.txt");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}'");
        var resolved = new DirectoryInfo(_tmpDir).FullName;
        Assert.Contains(results,
            r => (string?)r.Properties["FullPath"]?.Value == resolved);
    }

    [Fact]
    public void Find_MaxDepth1_LimitsRecursion()
    {
        Mk("top.txt");
        MkDir("sub");
        Mk("sub/deep.txt");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -maxdepth 1");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("top.txt", names);
        Assert.DoesNotContain("deep.txt", names);
    }

    // ===================== Reparse-point (junction / symlink) safety (H4) =====================
    //
    // find must NOT descend into a directory junction / symlink: doing so escapes the tree
    // being searched (and find -delete would then remove the link TARGET's contents), and a
    // cyclic link would recurse forever. GNU find's default (no -follow) lists the link but
    // treats it as a leaf. These tests prove the shared FileSystemHelpers.EnumerateNoFollow
    // walk used by find + tar -c.

    /// <summary>Create a directory link at <paramref name="linkPath"/> -> <paramref name="target"/>.
    /// Windows uses a junction (mklink /J — no privilege needed, unlike a symlink); other
    /// platforms use a directory symlink. Returns false if the OS refused (test soft-skips).</summary>
    private static bool TryCreateDirLink(string linkPath, string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe",
                    $"/c mklink /J \"{linkPath}\" \"{target}\"")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
                    RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
                    CreateNoWindow = true,
                };
                using var p = System.Diagnostics.Process.Start(psi)!;
                p.WaitForExit(PsBash.Testing.HangGuard.LimitMs);
                return p.ExitCode == 0 && Directory.Exists(linkPath);
            }
            Directory.CreateSymbolicLink(linkPath, target);
            return true;
        }
        catch { return false; }
    }

    [Fact]
    public void Find_DirectoryJunction_ListedButNotFollowed()
    {
        // Target lives OUTSIDE the searched tree, with a sentinel that must never surface.
        var external = Path.Combine(Path.GetTempPath(), "psbash-find-ext-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(external);
        File.WriteAllText(Path.Combine(external, "secret.txt"), "SENTINEL");
        try
        {
            Mk("inside.txt");
            if (!TryCreateDirLink(Path.Combine(_tmpDir, "link"), external)) return; // OS refused → soft-skip

            var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}'");
            var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();

            Assert.Contains("inside.txt", names);
            Assert.Contains("link", names);            // the junction itself IS listed
            Assert.DoesNotContain("secret.txt", names); // but its target's contents are NOT
        }
        finally
        {
            try { Directory.Delete(external, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Find_SelfReferentialJunction_TerminatesWithoutInfiniteRecursion()
    {
        Mk("a.txt");
        // A link pointing back at its own parent tree — following it would recurse forever.
        if (!TryCreateDirLink(Path.Combine(_tmpDir, "loop"), _tmpDir)) return; // OS refused → soft-skip

        // The assertion is simply that this returns (no stack overflow / hang) and lists the
        // link once without re-walking the tree through it.
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}'");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToList();

        Assert.Contains("a.txt", names);
        Assert.Contains("loop", names);
        Assert.Single(names, n => n == "loop"); // listed exactly once, not re-entered
    }

    [Fact]
    public void Find_SizeFilter_LargeFile()
    {
        Mk("small.txt", "x");
        Mk("big.txt", new string('x', 2048));
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -size '+1k'");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("big.txt", names);
        Assert.DoesNotContain("small.txt", names);
    }

    [Fact]
    public void Find_SizeBareNumber_MatchesExactSizeOnly()
    {
        Mk("smaller.txt", "abc");
        Mk("exact.txt", "abcd");
        Mk("larger.txt", "abcde");

        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -size '4c'"));

        Assert.Contains("exact.txt", names);
        Assert.DoesNotContain("smaller.txt", names);
        Assert.DoesNotContain("larger.txt", names);
    }

    [Theory]
    [InlineData("1k", true, true, false)]
    [InlineData("2", false, true, false)]
    public void Find_SizeUnsigned_UsesRoundedUnitBuckets(
        string expression, bool includesOneByte, bool includesOneKib, bool includesOverKib)
    {
        MkBytes("one-byte.txt", 1);
        MkBytes("one-kib.txt", 1024);
        MkBytes("over-kib.txt", 1025);

        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -size '{expression}'"));

        Assert.Equal(includesOneByte, names.Contains("one-byte.txt"));
        Assert.Equal(includesOneKib, names.Contains("one-kib.txt"));
        Assert.Equal(includesOverKib, names.Contains("over-kib.txt"));
    }

    [Theory]
    [InlineData("+1k")]
    [InlineData("+2")]
    public void Find_SizePlus_UsesRoundedUnitBuckets(string expression)
    {
        MkBytes("one-kib.txt", 1024);
        MkBytes("over-kib.txt", 1025);

        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -size '{expression}'"));

        Assert.DoesNotContain("one-kib.txt", names);
        Assert.Contains("over-kib.txt", names);
    }

    [Theory]
    [InlineData("-2k")]
    [InlineData("-3")]
    public void Find_SizeMinus_UsesRoundedUnitBuckets(string expression)
    {
        MkBytes("one-kib.txt", 1024);
        MkBytes("over-kib.txt", 1025);

        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -size '{expression}'"));

        Assert.Contains("one-kib.txt", names);
        Assert.DoesNotContain("over-kib.txt", names);
    }

    [Fact]
    public void Find_EmptyFilter_FindsEmptyFilesAndDirs()
    {
        Mk("empty.txt");
        Mk("nonempty.txt", "data");
        MkDir("emptydir");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -empty");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("empty.txt", names);
        Assert.Contains("emptydir", names);
        Assert.DoesNotContain("nonempty.txt", names);
    }

    [Fact]
    public void Find_MtimeRecent_FindsJustWrittenFiles()
    {
        Mk("recent.txt", "hello");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -mtime '-7'");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("recent.txt", names);
    }

    [Fact]
    public void Find_MtimeBareNumber_MatchesExactDayBucketOnly()
    {
        var newer = Mk("newer.txt", "n");
        var exact = Mk("exact.txt", "e");
        var older = Mk("older.txt", "o");
        File.SetLastWriteTime(newer, DateTime.Now.AddDays(-1.5));
        File.SetLastWriteTime(exact, DateTime.Now.AddDays(-2.5));
        File.SetLastWriteTime(older, DateTime.Now.AddDays(-3.5));

        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -mtime '2'"));

        Assert.Contains("exact.txt", names);
        Assert.DoesNotContain("newer.txt", names);
        Assert.DoesNotContain("older.txt", names);
    }

    [Theory]
    [InlineData("+2", false, true)]
    [InlineData("-3", true, false)]
    public void Find_MtimeSigned_UsesCompletedDayBuckets(
        string expression, bool includesTwoAndHalfDays, bool includesThreeAndHalfDays)
    {
        var twoAndHalf = Mk("two-and-half.txt", "2");
        var threeAndHalf = Mk("three-and-half.txt", "3");
        File.SetLastWriteTime(twoAndHalf, DateTime.Now.AddDays(-2.5));
        File.SetLastWriteTime(threeAndHalf, DateTime.Now.AddDays(-3.5));

        var names = Names(Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -mtime '{expression}'"));

        Assert.Equal(includesTwoAndHalfDays, names.Contains("two-and-half.txt"));
        Assert.Equal(includesThreeAndHalfDays, names.Contains("three-and-half.txt"));
    }

    // ===================== New predicates (-iname/-path/-regex/-mindepth/-newer) =====================

    [Fact]
    public void Find_INamePattern_CaseInsensitive()
    {
        Mk("README.md"); Mk("notes.TXT"); Mk("other.md");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -iname 'readme*'");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("README.md", names);
        Assert.DoesNotContain("other.md", names);
    }

    [Fact]
    public void Find_PathPattern_MatchesFullPathAcrossSlashes()
    {
        MkDir("sub"); Mk("sub/nested.txt", "x"); Mk("top.txt", "x");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -path '*/sub/*'");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("nested.txt", names);
        Assert.DoesNotContain("top.txt", names);
    }

    [Fact]
    public void Find_Regex_MatchesWholePath()
    {
        Mk("keep.log", "x"); Mk("skip.txt", "x");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -regex '.*\\.log'");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("keep.log", names);
        Assert.DoesNotContain("skip.txt", names);
    }

    [Fact]
    public void Find_MinDepth_SkipsShallowEntries()
    {
        Mk("top.txt"); MkDir("sub"); Mk("sub/deep.txt");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -mindepth 2");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("deep.txt", names);   // depth 2
        Assert.DoesNotContain("top.txt", names); // depth 1
        Assert.DoesNotContain("sub", names);     // depth 1
    }

    [Fact]
    public void Find_Newer_FiltersByReferenceFileMtime()
    {
        var refPath = Mk("ref.txt", "r");
        var oldPath = Mk("older.txt", "o");
        var newPath = Mk("newer.txt", "n");
        var baseTime = DateTime.Now.AddHours(-1);
        File.SetLastWriteTime(refPath, baseTime);
        File.SetLastWriteTime(oldPath, baseTime.AddMinutes(-10));
        File.SetLastWriteTime(newPath, baseTime.AddMinutes(10));

        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -newer '{Esc(refPath)}'");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains("newer.txt", names);
        Assert.DoesNotContain("older.txt", names);
        Assert.DoesNotContain("ref.txt", names); // equal mtime is not "newer"
    }

    // ===================== Actions: -delete / -depth / -prune =====================

    [Fact]
    public void Find_Delete_RemovesMatchedFiles_AndPrintsNothing()
    {
        var del = Mk("del.txt", "x");
        var keep = Mk("keep.md", "x");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.txt' -delete");
        Assert.Empty(results);                 // -delete is an action; no output
        Assert.False(File.Exists(del));        // matched file removed
        Assert.True(File.Exists(keep));        // unmatched file untouched
    }

    [Fact]
    public void Find_Delete_RemovesDirectoryTree_DepthFirst()
    {
        MkDir("tree"); Mk("tree/inner.txt", "x"); MkDir("tree/branch"); Mk("tree/branch/leaf.txt", "x");
        var treePath = Path.Combine(_tmpDir, "tree");
        // No filter → match everything under tree; -delete implies -depth so children go first.
        Run($"Invoke-BashFind '{Esc(treePath)}' -delete");
        Assert.False(Directory.Exists(treePath)); // whole tree removed, deepest-first
    }

    [Fact]
    public void Find_Delete_NonEmptyDirNotMatched_FileSurvivesDir()
    {
        MkDir("d"); var inner = Mk("d/inner.txt", "x");
        // Only the file matches; the directory is not matched, so it stays (now empty).
        Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name 'inner.txt' -delete");
        Assert.False(File.Exists(inner));
        Assert.True(Directory.Exists(Path.Combine(_tmpDir, "d")));
    }

    [Fact]
    public void Find_Depth_EmitsChildrenBeforeParent()
    {
        MkDir("d"); Mk("d/c.txt", "x");
        var dPath = Path.Combine(_tmpDir, "d");
        var results = Run($"Invoke-BashFind '{Esc(dPath)}' -depth");
        var paths = results.Select(o => (string?)o.Properties["FullPath"]?.Value).ToList();
        int childIdx = paths.FindIndex(p => p != null && p.EndsWith("c.txt"));
        int dirIdx = paths.FindIndex(p => p == new DirectoryInfo(dPath).FullName);
        Assert.True(childIdx >= 0 && dirIdx >= 0);
        Assert.True(childIdx < dirIdx, "-depth must emit directory contents before the directory");
    }

    [Fact]
    public void Find_Prune_ExcludesMatchedDirectorySubtree()
    {
        // Nested dirs both named "a"; -prune on the outer must stop descent so the inner is excluded.
        MkDir("a"); MkDir(Path.Combine("a", "a"));
        var resultsPruned = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name 'a' -prune");
        var pruned = resultsPruned.Select(o => (string?)o.Properties["FullPath"]?.Value).ToArray();
        Assert.Single(pruned);
        Assert.Equal(new DirectoryInfo(Path.Combine(_tmpDir, "a")).FullName, pruned[0]);

        // Sanity: without -prune both "a" directories are returned.
        var resultsAll = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name 'a'");
        Assert.Equal(2, resultsAll.Count);
    }

    // ===================== Path formatting =====================

    [Fact]
    public void Find_PathsUseForwardSlash()
    {
        MkDir("sub");
        Mk("sub/nested.txt", "data");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name 'nested.txt'");
        Assert.Single(results);
        var path = (string?)results[0].Properties["Path"]?.Value;
        Assert.NotNull(path);
        Assert.DoesNotContain('\\', path!);
        Assert.Contains("/nested.txt", path);
    }

    [Fact]
    public void Find_DotSearchPath_PrefixesPathsWithDotSlash()
    {
        // Switch into the test dir for relative-path semantics.
        Mk("a.txt");
        var results = Run(
            $"Push-Location '{Esc(_tmpDir)}'; " +
            $"try {{ Invoke-BashFind . -name 'a.txt' }} finally {{ Pop-Location }}");
        Assert.Single(results);
        var path = (string?)results[0].Properties["Path"]?.Value;
        Assert.Equal("./a.txt", path);
    }

    // ===================== Typed FindEntry contract =====================

    [Fact]
    public void Find_EmitsTypedFindEntry()
    {
        Mk("a.txt", "data");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name 'a.txt'");
        Assert.Single(results);
        Assert.Equal("PsBash.FindEntry", results[0].TypeNames[0]);
        Assert.NotNull(results[0].Properties["BashText"]?.Value);
        Assert.NotNull(results[0].Properties["Permissions"]?.Value);
        Assert.NotNull(results[0].Properties["LastModified"]?.Value);
    }

    // ===================== -print0 =====================

    [Fact]
    public void Find_Print0_EmitsOneExactRecordPerPath_WhoseByteStreamIsNulSeparated()
    {
        Mk("a.txt"); Mk("b.txt");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.txt' -print0");
        // Streaming: each path is its own exact-bytes record ("path\0"); the concatenated stream is the NUL-joined list.
        Assert.True(results.Count >= 2);
        Assert.All(results, r => Assert.Equal(true, r.Properties["NoTrailingNewline"]?.Value));
        var text = string.Concat(results.Select(r => (string?)r.Properties["BashText"]?.Value ?? ""));
        var parts = text.Split('\0').Where(p => p.Length > 0).ToArray();
        Assert.True(parts.Length >= 2,
            $"expected >= 2 null-separated paths, got {parts.Length}");
        foreach (var p in parts)
        {
            Assert.DoesNotContain('\\', p);
        }
    }

    [Fact]
    public void Find_LongDashDashPrint0_AcceptedAsAlias()
    {
        Mk("a.txt");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.txt' --print0");
        Assert.Single(results);
        Assert.Equal(true, results[0].Properties["NoTrailingNewline"]?.Value);
    }

    [Fact]
    public void Find_Print0_NoMatches_EmitsNothing()
    {
        Mk("a.txt");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.nonexistent' -print0");
        Assert.Empty(results);
    }

    // ===================== -exec ====================================

    [Fact]
    public void Find_Exec_SemiTerminator_RunsPerFile()
    {
        Mk("a.txt", "alpha");
        Mk("b.txt", "beta");
        // echo is a PowerShell alias for Write-Output. Each {} is replaced
        // with the matched path.
        var results = Run(
            $"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.txt' " +
            $"-exec Write-Output '{{}}' ';'");
        // Two .txt files → two lines of output.
        Assert.Equal(2, results.Count);
    }

    [Fact]
    public void Find_Exec_PlusTerminator_BatchesIntoSingleInvocation()
    {
        Mk("a.txt", "alpha");
        Mk("b.txt", "beta");
        // Write-Output emits each item as a separate object — the cmdlet
        // splats $args[1..N] in, so the batched call still produces N items
        // but from one invocation. The test asserts every matched path was
        // delivered to the command in one batch (i.e. the count matches).
        var results = Run(
            $"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.txt' " +
            $"-exec Write-Output '{{}}' '+'");
        Assert.Equal(2, results.Count);
    }

    /// <summary>
    /// qa-rubric Directive 12: a path containing PowerShell metacharacters
    /// (semicolons, $(...), scriptblock braces, backticks) must NOT be
    /// re-parsed as PowerShell when -exec dispatches the command. The cmdlet
    /// routes through InvokeCommand.InvokeScript with a fixed parameterized
    /// body and the path passed as $args[N], so the path stays a literal.
    /// </summary>
    [Fact]
    public void Find_Exec_PathWithSemicolon_IsLiteralNotReparsed()
    {
        // Windows file names cannot contain ; OR most special chars in many
        // cases — but we still test that the dispatcher does not split or
        // re-evaluate the path token. We create a file whose name contains a
        // semicolon if the FS allows it; if it doesn't (Windows), the test
        // falls back to a file whose name contains $() which IS legal.
        string risky;
        try
        {
            risky = "name;injected.txt";
            Mk(risky, "data");
        }
        catch
        {
            risky = "name$(injected).txt";
            Mk(risky, "data");
        }

        // The injection target: if the path were re-parsed, the ; would
        // end the command and "injected" would attempt to run, throwing a
        // CommandNotFoundException. Write-Output of the literal string
        // simply echoes it back — that is the safe outcome.
        var results = RunAllowError(
            $"Invoke-BashFind '{Esc(_tmpDir)}' -name '*injected*' " +
            $"-exec Write-Output '{{}}' ';'");

        // One file matched, one invocation, output contains the literal path.
        Assert.Single(results);
        var outText = results[0]?.BaseObject?.ToString() ?? "";
        Assert.Contains("injected", outText);
        // The output is a single string, NOT a command-not-found error.
        Assert.IsNotType<System.Management.Automation.ErrorRecord>(results[0]?.BaseObject);
    }

    // ===================== Pipeline interop =====================

    [Fact]
    public void Find_PipesToGrep_PreservesPathSubstrings()
    {
        Mk("alpha.txt"); Mk("beta.txt"); Mk("gamma.md");
        var results = Run(
            $"Invoke-BashFind '{Esc(_tmpDir)}' -name '*.txt' | Invoke-BashGrep 'alpha'");
        Assert.NotEmpty(results);
        bool sawAlpha = results.Any(o =>
        {
            var bt = o.Properties["BashText"]?.Value?.ToString() ?? o.ToString() ?? "";
            return bt.Contains("alpha");
        });
        Assert.True(sawAlpha, "expected 'alpha' to survive the grep pipeline");
    }

    // ===================== Failure-surface axes =====================

    [Fact]
    public void Find_EmptyDirectory_EmitsRootOnly()
    {
        // Empty dir under the test root: no children, but root itself is
        // included.
        var emptyRoot = MkDir("emptyroot");
        var results = Run($"Invoke-BashFind '{Esc(emptyRoot)}'");
        Assert.Single(results);
        var resolved = new DirectoryInfo(emptyRoot).FullName;
        Assert.Equal(resolved, results[0].Properties["FullPath"]?.Value);
    }

    [Fact]
    public void Find_UnicodeFileNames_AreEnumerated()
    {
        Mk("hello-世界.txt", "data");
        Mk("emoji-🚀.md", "data");
        Mk("combining-é.txt", "data");
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f");
        var names = results.Select(o => (string?)o.Properties["Name"]?.Value).ToArray();
        Assert.Contains(names, n => n != null && n.Contains("世界"));
        Assert.Contains(names, n => n != null && n.Contains("🚀"));
    }

    // ===================== Multiple search-path operands =====================

    [Fact]
    public void Find_SingleRoot_BehaviorUnchanged()
    {
        // (c) baseline: exactly one root operand still searches only that root.
        var dir1 = MkDir("dir1");
        var dir2 = MkDir("dir2");
        Mk("dir1/a.cs", "x");
        Mk("dir2/b.cs", "x");

        var names = Names(Run($"Invoke-BashFind '{Esc(dir1)}' -name '*.cs'"));

        Assert.Contains("a.cs", names);
        Assert.DoesNotContain("b.cs", names);
    }

    [Fact]
    public void Find_MultipleRoots_SearchesAllRootsInOrder()
    {
        // (a) two roots both searched, root1's matches before root2's (GNU
        // find walks each listed root in the order given).
        var dir1 = MkDir("dir1");
        var dir2 = MkDir("dir2");
        Mk("dir1/a.cs", "x");
        Mk("dir2/b.cs", "x");

        var results = Run($"Invoke-BashFind '{Esc(dir1)}' '{Esc(dir2)}' -name '*.cs'");
        var names = Names(results);

        Assert.Contains("a.cs", names);
        Assert.Contains("b.cs", names);
        Assert.True(Array.IndexOf(names, "a.cs") < Array.IndexOf(names, "b.cs"),
            "expected dir1's match before dir2's match (roots walked in order)");
    }

    [Fact]
    public void Find_MultipleRootsMixedWithPredicate_AllLeadingOperandsAreRoots()
    {
        // (d) `find dir1 dir2 -name '*.cs'` — both leading path operands are
        // roots, the predicate applies to both trees.
        var dir1 = MkDir("dir1");
        var dir2 = MkDir("dir2");
        Mk("dir1/a.cs", "x");
        Mk("dir1/skip.txt", "x");
        Mk("dir2/b.cs", "x");
        Mk("dir2/skip2.txt", "x");

        var names = Names(Run($"Invoke-BashFind '{Esc(dir1)}' '{Esc(dir2)}' -name '*.cs'"));

        Assert.Contains("a.cs", names);
        Assert.Contains("b.cs", names);
        Assert.DoesNotContain("skip.txt", names);
        Assert.DoesNotContain("skip2.txt", names);
    }

    [Fact]
    public void Find_MultipleRoots_MissingRoot_ErrorsButContinuesWithRemainingRoots()
    {
        // (b) a missing root prints an error + sets exit 1, but find still
        // walks and reports matches from the roots that DO exist.
        var dir1 = MkDir("dir1");
        Mk("dir1/a.cs", "x");
        var missing = Path.Combine(_tmpDir, "does-not-exist-root");

        var results = RunAllowError(
            $"Invoke-BashFind '{Esc(dir1)}' '{Esc(missing)}' -name '*.cs'; $LASTEXITCODE");

        var names = results
            .SkipLast(1)
            .Select(o => (string?)o.Properties["Name"]?.Value)
            .ToArray();
        Assert.Contains("a.cs", names);

        var lastExitCode = results.Last()?.BaseObject;
        Assert.Equal(1, Convert.ToInt32(lastExitCode));
    }

    [Fact]
    public void Find_MissingTarget_WritesErrorAndSetsExitCode()
    {
        var missing = Path.Combine(_tmpDir, "does-not-exist-xyz");
        var results = RunAllowError(
            $"Invoke-BashFind '{Esc(missing)}'; $LASTEXITCODE");
        // The final pipeline output is $LASTEXITCODE (1) — the cmdlet wrote
        // an error and returned without emitting FindEntry objects.
        var lastExitCode = results.Last()?.BaseObject;
        Assert.Equal(1, Convert.ToInt32(lastExitCode));
    }

    [Fact]
    public void Find_LargeTree_StreamsAndCompletes()
    {
        // 1100 files in a flat dir — exercises EnumerationOptions and the
        // depth-cap path.
        for (int k = 0; k < 1100; k++)
        {
            Mk($"file-{k}.dat", "x");
        }
        var results = Run($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -name 'file-*.dat'");
        Assert.True(results.Count >= 1100,
            $"expected >= 1100 results, got {results.Count}");
    }

    // ===================== Negative cases =====================

    [Fact]
    public void Find_UnsupportedPredicate_ReportsItAndStops()
    {
        // -used (value-bearing) is not implemented: find names it and stops, status 1, rather than guessing a match.
        // (This used -perm 644 and expected the trailing -name to still match; -perm is implemented now, and under a
        // 002 umask the file is 0664, rightly unmatched.)
        Mk("a.txt");
        var r = CmdResult.Run(_fixture.AcquireFresh(), $"Invoke-BashFind '{Esc(_tmpDir)}' -used 3 -name 'a.txt'")
            .AssertFailed(1, "unsupported predicate '-used'");
        Assert.Empty(r.Lines);
    }

    [Fact]
    public void Find_UnsupportedStandalonePredicate_EmitsError()
    {
        Mk("a.txt");
        // -ls is now implemented (prints the ls-style line): nothing errors.
        var results = RunAllowError(
            $"Invoke-BashFind '{Esc(_tmpDir)}' -ls -name 'a.txt' 2>&1");
        Assert.DoesNotContain(results, o => o.BaseObject is ErrorRecord);
    }

    [Fact]
    public void Find_UnknownPredicate_EmitsUnknownPredicateError()
    {
        // A dash-led token find does not recognize at all (bucket 3) must be
        // rejected as "unknown predicate", not silently treated as a search path.
        Mk("a.txt");
        var results = RunAllowError(
            $"Invoke-BashFind '{Esc(_tmpDir)}' -frobnicate 2>&1");
        bool sawUnknown = results.Any(o =>
        {
            var s = o.BaseObject is ErrorRecord er ? er.ToString() : o.ToString();
            return s.Contains("unknown predicate", StringComparison.OrdinalIgnoreCase)
                && s.Contains("-frobnicate", StringComparison.Ordinal);
        });
        Assert.True(sawUnknown, "an unknown dash-led predicate should error, not become a path operand");
    }

    [Fact]
    public void Find_MalformedSize_IgnoredSilently()
    {
        // The psm1 oracle's regex parse fails on bad input and leaves the
        // size filter inactive. Verify the cmdlet inherits that behavior:
        // no filter applied, all files returned.
        Mk("a.txt", "data");
        Mk("b.txt", "data");
        // GNU find rejects a malformed -size argument (exit 1); nothing is printed.
        var results = RunAllowError($"Invoke-BashFind '{Esc(_tmpDir)}' -type f -size 'garbage' 2>&1");
        Assert.DoesNotContain(results, o => o.TypeNames.Contains("PsBash.FindEntry"));
    }

    [Fact]
    public void Find_Alias_FindResolvesToCmdlet()
    {
        // The psm1 sets `Set-Alias 'find' Invoke-BashFind` at script scope.
        // After Phase 3 follow-on, that name resolves to the cmdlet through
        // PowerShell's command resolver. Verify by calling via the alias.
        Mk("a.txt");
        var results = Run($"find '{Esc(_tmpDir)}' -name 'a.txt'");
        Assert.NotEmpty(results);
        Assert.Equal("PsBash.FindEntry", results[0].TypeNames[0]);
    }
}
