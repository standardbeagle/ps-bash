using PsBash.Core.Runtime.Compaction;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Compaction;

/// <summary>Which filter a command gets, and the stages of a filter.</summary>
[Collection(FilterLibraryCacheCollection.Name)]
public class FilterEngineTests
{
    [Fact]
    public void SelectOverride_MatchingFilter_ReturnsConfiguredArgv()
    {
        var filter = new FilterSpec
        {
            Name = "git/status",
            Match = new FilterMatch { Command = "git", Args = ["status"] },
            Override = ["git", "status", "--porcelain=v1", "-b"]
        };

        var result = FilterEngine.SelectOverride("git status --short", [filter]);

        Assert.Equal(filter.Override, result);
    }

    [Fact]
    public void SelectOverride_NoMatchingFilter_ReturnsNull()
    {
        Assert.Null(FilterEngine.SelectOverride("git push", []));
    }

    [Theory]
    [InlineData("git diff -p")]
    [InlineData("git diff --name-only")]
    [InlineData("git diff HEAD~1")]
    [InlineData("git log feature-branch")]
    [InlineData("git status -- src/file.cs")]
    public void SelectLaunchOverride_ExplicitSemantics_ReturnsNull(string command)
    {
        var subcommand = command.Split(' ')[1];
        var filter = new FilterSpec
        {
            Name = $"git/{subcommand}",
            Match = new FilterMatch { Command = "git", Args = [subcommand] },
            Override = ["git", subcommand, "--compact-shape"]
        };

        Assert.Null(FilterEngine.SelectLaunchOverride(command, [filter]));
    }
    private static OutputFrame Out(string text) => new(StreamTag.Stdout, text);
    private static OutputFrame Err(string text) => new(StreamTag.Stderr, text);

    private static string Apply(string command, int exitCode, bool timedOut, IReadOnlyList<OutputFrame> frames,
        IReadOnlyList<FilterSpec>? filters = null, string? routeKey = null) =>
        FilterEngine.Apply(command, exitCode, timedOut, frames, filters, routeKey: routeKey).Text;

    // ---- Selector ----

    [Fact]
    public void Apply_MatchingCommandAndArgsPrefix_UsesFilter()
    {
        var filters = new[] { GitStatusFilter() };
        var result = Apply("git status", 0, false, new[] { Out("On branch main\nclean\n") }, filters);

        Assert.DoesNotContain("On branch main", result); // skip rule dropped it
    }

    [Fact]
    public void Apply_CommandMatchesOnLeafPath()
    {
        var filters = new[] { GitStatusFilter() };
        var result = Apply("/usr/bin/git status", 0, false, new[] { Out("On branch main\nkeep\n") }, filters);

        Assert.DoesNotContain("On branch main", result);
        Assert.Contains("keep", result);
    }

    [Fact]
    public void Apply_WrongSubcommand_DoesNotMatch()
    {
        var filters = new[] { GitStatusFilter() };
        var frames = new[] { Out("On branch main\n") };

        // git log (not status) must not hit the status filter — falls back, keeps the line.
        var result = Apply("git log", 0, false, frames, filters);
        Assert.Contains("On branch main", result);
    }

    // ---- Stages ----

    [Fact]
    public void Run_Skip_DropsMatchingLines()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            Skip = ["^drop "],
        };
        var result = Apply("tool", 0, false,
            new[] { Out("drop me\nkeep me\n") }, new[] { filter });

        Assert.DoesNotContain("drop me", result);
        Assert.Contains("keep me", result);
    }

    [Fact]
    public void Run_Keep_AllowlistsOnlyMatching()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            Keep = ["error"],
        };
        var result = Apply("tool", 1, false,
            new[] { Out(string.Concat(Enumerable.Repeat("info noise\n", 20)) + "an error here\nmore noise\n") }, new[] { filter });

        Assert.Contains("an error here", result);
        Assert.DoesNotContain("info noise", result);
        Assert.DoesNotContain("more noise", result);
    }

    [Fact]
    public void Run_Replace_AppliesRegexInOrder()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            Replace = [new ReplaceRule { Pattern = @"\d+", With = "N" }],
        };
        var result = Apply("tool", 0, false,
            new[] { Out("count 1234 done\n") }, new[] { filter });

        Assert.Contains("count N done", result);
        Assert.DoesNotContain("1234", result);
    }

    [Fact]
    public void Run_Dedup_CollapsesConsecutiveDuplicates()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            Dedup = true,
        };
        var result = Apply("tool", 0, false,
            Enumerable.Repeat(Out("a line long enough\n"), 5).ToArray(), new[] { filter });

        Assert.Equal("a line long enough\n[the line above 4 more times]\n", result);
    }

    [Fact]
    public void Run_StripAnsi_RemovesEscapes()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            StripAnsi = true,
        };
        var result = Apply("tool", 0, false,
            new[] { Out("\x1b[31mred\x1b[0m\n") }, new[] { filter });

        Assert.Contains("red", result);
        Assert.DoesNotContain("\x1b[31m", result);
    }

    [Fact]
    public void Run_TrimLines_TrimsWhitespace()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            TrimLines = true, Skip = ["^indented$"],
        };
        var result = Apply("tool", 0, false,
            new[] { Out("   indented   \n") }, new[] { filter });

        // After trim the line becomes "indented" and the skip rule drops it.
        Assert.DoesNotContain("indented", result);
    }

    [Fact]
    public void Run_MatchOutput_ShortCircuitsWithTemplate()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "git", Args = ["status"] },
            MatchOutput = [new MatchOutputRule { Contains = "nothing to commit", Emit = "clean" }],
            Skip = ["."], // would drop everything — proves the short-circuit ran first
        };
        var result = Apply("git status", 0, false,
            new[] { Out("nothing to commit, working tree clean\n") }, new[] { filter });

        Assert.Contains("clean", result);
    }

    [Fact]
    public void Run_OnSuccessTemplate_UsedWhenExitZero()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "git", Args = ["push"] },
            OnSuccess = "ok pushed", OnFailure = "push failed",
        };
        var result = Apply("git push", 0, false, new[] { Out("noise on several\nlines\n") }, new[] { filter });

        Assert.Contains("ok pushed", result);
        Assert.DoesNotContain("push failed", result);
    }

    [Fact]
    public void Run_OnFailureTemplate_UsedWhenExitNonZero()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "git", Args = ["push"] },
            TrimLines = true, Dedup = true, OnSuccess = "ok", OnFailure = "F:\n{{body}}",
        };
        var result = Apply("git push", 1, false, new[] { Out("   rejected   \n"), Err("rejected\n") }, new[] { filter });

        Assert.StartsWith("F:\n", result);
        Assert.Contains("rejected", result);
    }

    [Fact]
    public void Run_FailureTemplateWithoutBody_KeepsTheOutput()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" }, OnFailure = "it failed", Skip = ["^progress"],
        };
        var result = Apply("tool", 1, false, [Out("progress 1 of 99\n"), .. Enumerable.Repeat(Out("progress\n"), 60), Err("disk full\n")], [filter]);

        Assert.Equal("it failed\ndisk full\n", result);
    }

    // ---- Security (Directive 12) ----

    [Fact]
    public void Run_TemplateBodyContainingPlaceholder_NotReExpanded()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            OnSuccess = "{{body}}",
        };
        // Output literally contains the placeholder text; it must survive verbatim,
        // not trigger a second substitution.
        var result = Apply("tool", 0, false,
            new[] { Out("evil {{body}} payload\n") }, new[] { filter });

        Assert.Contains("evil {{body}} payload", result);
    }

    [Fact]
    public void Run_PathologicalRegex_DoesNotThrowOrHang()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            Skip = ["(a+)+$"], // classic catastrophic-backtracking pattern
        };
        var evil = new string('a', 5000) + "!";

        // RegexBudget bounds it; a timeout is swallowed (treated as no-match), never thrown.
        var result = Apply("tool", 0, false, new[] { Out(evil + "\n") }, new[] { filter });
        Assert.Equal(evil + "\n", result);
    }

    [Fact]
    public void Run_InvalidReplacePattern_LeavesLineUnchanged()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            Replace = [new ReplaceRule { Pattern = "(", With = "x" }], // invalid regex
        };
        var result = Apply("tool", 0, false, new[] { Out("keep this\n") }, new[] { filter });

        Assert.Contains("keep this", result);
    }

    // ---- Failure surface (Directive 3) ----

    [Fact]
    public void Run_EmptyOutput_StaysEmptyWhateverTheTemplate()
    {
        var filter = new FilterSpec { Name = "t", Match = new FilterMatch { Command = "tool" }, OnSuccess = "ok" };
        Assert.Equal("", Apply("tool", 0, false, [], [filter]));
    }

    [Fact]
    public void Run_CrlfLines_KeepTheirLineEnds()
    {
        var filter = new FilterSpec { Name = "t", Match = new FilterMatch { Command = "tool" }, Skip = ["^a$"] };
        Assert.Equal("b\r\n", Apply("tool", 0, false, [Out("a\r\nb\r\n")], [filter]));
    }

    [Fact]
    public void Run_UnicodeInput_Preserved()
    {
        var filter = new FilterSpec { Name = "t", Match = new FilterMatch { Command = "tool" } };
        var result = Apply("tool", 0, false, new[] { Out("café 日本語 🚀\n") }, new[] { filter });

        Assert.Contains("café 日本語 🚀", result);
    }

    [Fact]
    public void Apply_NullCommand_Throws()
        => Assert.Throws<ArgumentNullException>(() => Apply(null!, 0, false, []));

    // ---- Branch-coverage closers (P0 QA review) ----

    [Fact]
    public void Run_Replace_SecondRuleTransformsFirstRuleOutput()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            Replace =
            [
                new ReplaceRule { Pattern = "alpha", With = "beta" },  // alpha -> beta
                new ReplaceRule { Pattern = "beta",  With = "g" },     // then beta -> g
            ],
        };
        // Ordered application: alpha -> beta -> g (a result that is not shorter is not used). A wrong order (or single pass) leaves "beta".
        var result = Apply("tool", 0, false, new[] { Out("alpha\n") }, new[] { filter });

        Assert.Contains("g\n", result);
        Assert.DoesNotContain("alpha", result);
        Assert.DoesNotContain("beta", result);
    }

    [Fact]
    public void Run_MatchOutputMisses_PipelineContinues()
    {
        var filter = new FilterSpec
        {
            Name = "t", Match = new FilterMatch { Command = "tool" },
            MatchOutput = [new MatchOutputRule { Contains = "never-present", Emit = "shortcut" }],
            Skip = ["^drop "],
        };
        // matchOutput does NOT hit, so the replace/skip pipeline must still run.
        var result = Apply("tool", 0, false,
            new[] { Out("drop me\nkeep me\n") }, new[] { filter });

        Assert.DoesNotContain("shortcut", result);
        Assert.DoesNotContain("drop me", result);
        Assert.Contains("keep me", result);
    }

    [Fact]
    public void IsMatch_ArgvShorterThanRequiredArgs_DoesNotMatch()
    {
        var filters = new[] { GitStatusFilter() }; // requires Args ["status"]
        var frames = new[] { Out("On branch main\n") };

        // bare "git" has no subcommand -> args-too-short branch -> no match -> fallback keeps the line.
        var result = Apply("git", 0, false, frames, filters);
        Assert.Contains("On branch main", result);
    }

    [Theory]
    [InlineData("git status")]
    [InlineData("cd /some/dir && git status")]
    [InlineData("cd a && cd b && git -C c status 2>&1")]
    [InlineData("git --no-pager -c x.y=z status -s")]
    [InlineData("LC_ALL=C git status \"$dir\"")]
    public void AFilter_ClaimsItsProgramAlone(string command) =>
        Assert.Equal("keep\n", Apply(command, 0, false, [Out("On branch main\nkeep\n")], [GitStatusFilter()]));

    [Theory]
    [InlineData("")]
    [InlineData("git")]
    [InlineData("git status; cat notes")]
    [InlineData("git status && cat notes")]
    [InlineData("cat notes && git status")]
    [InlineData("git status | head")]
    [InlineData("git status > f")]
    [InlineData("git status 2>/dev/null")]
    [InlineData("echo \"$(git status)\"")]
    [InlineData("$git status")]
    [InlineData("git 'unclosed status")]
    public void AFilter_DoesNotClaimWhatOtherProgramsPrint(string command) =>
        Assert.Equal("On branch main\nkeep\n", Apply(command, 0, false, [Out("On branch main\nkeep\n")], [GitStatusFilter()]));

    private static FilterSpec GitStatusFilter() => new()
    {
        Name = "git/status",
        Match = new FilterMatch { Command = "git", Args = ["status"] },
        Skip = ["^On branch "],
    };
}
