using System.Management.Automation;
using System.Text.RegularExpressions;
using PsBash.Core.Transpiler;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Format-Styled / Show-Styled driven the way the ps-bash shell drives them: a BASH pipeline, transpiled, run in a
/// runspace. Before these existed every styled test called the cmdlets with objects directly, so the shell's
/// <c>ConvertTo-BashNativeStdin</c> stage (which turned every record into a string) went unnoticed: <c>ls -la |
/// Format-Styled</c> printed one <c>Length</c> column of line lengths. Also covers what those cmdlets do with what
/// they receive: mixed records, scalars, wide tables, colour policy, hostile text and sheet choice by kind.
/// </summary>
[Collection(WallClockBoundCollection.Name)]
public class StyledShellPipelineTests : IClassFixture<SharedPwshFixture>
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);
    private readonly SharedPwshFixture _fixture;

    public StyledShellPipelineTests(SharedPwshFixture fixture) => _fixture = fixture;

    private static string StripAnsi(string s) => Regex.Replace(s, "\u001b\\[[0-9;]*m", string.Empty);

    /// <summary>Runs a bash line through the transpiler; returns the output records' text, one per element.</summary>
    private string[] RunBash(string bash, out PowerShell pwsh)
    {
        pwsh = _fixture.AcquireFresh();
        var output = BoundedPipeline.Invoke(pwsh, BashTranspiler.Transpile(bash)!, Bound, $"`{bash}` did not finish");
        return output.Select(o => o?.ToString() ?? "").ToArray();
    }

    private string[] RunBash(string bash)
    {
        var lines = RunBash(bash, out var pwsh);
        Assert.True(pwsh.Streams.Error.Count == 0, string.Join(" | ", pwsh.Streams.Error.Select(e => e.ToString())));
        return lines;
    }

    private string[] RunPs(string script, out PowerShell pwsh)
    {
        pwsh = _fixture.AcquireFresh();
        var output = BoundedPipeline.Invoke(pwsh, script, Bound, "script did not finish");
        return output.Select(o => o?.ToString() ?? "").ToArray();
    }

    private PSObject[] RunPsObjects(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        return BoundedPipeline.Invoke(pwsh, script, Bound, "script did not finish").ToArray();
    }

    private string[] RunPs(string script)
    {
        var lines = RunPs(script, out var pwsh);
        Assert.True(pwsh.Streams.Error.Count == 0, string.Join(" | ", pwsh.Streams.Error.Select(e => e.ToString())));
        return lines;
    }

    private static string TempDirWith(params (string Name, int Bytes)[] files)
    {
        var dir = Path.Combine(Path.GetTempPath(), "psb-styled-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        foreach (var (name, bytes) in files)
        {
            if (name.EndsWith('/')) Directory.CreateDirectory(Path.Combine(dir, name.TrimEnd('/')));
            else File.WriteAllBytes(Path.Combine(dir, name), new byte[bytes]);
        }
        return dir;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, true); } catch { /* best effort */ }
    }

    private static string ShellPath(string p) => p.Replace('\\', '/');

    // ── The shell hands ps-bash's own cmdlets the objects ────────────────────────────────────────────────────

    [SkippableFact]
    public void Converter_OwnCmdlet_ReceivesTheObjectUnchanged()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var pwsh = _fixture.AcquireFresh();
        var result = BoundedPipeline.Invoke(pwsh,
            "[pscustomobject]@{ A = 1 } | ConvertTo-BashNativeStdin 'Format-Styled'", Bound, "converter");
        Assert.Single(result);
        Assert.Equal(1, result[0].Properties["A"]?.Value);
    }

    [Fact]
    public void Converter_ForeignCmdlet_StillReceivesText()
    {
        // The shell-mode rule for everything that is not ps-bash's: a PowerShell cmdlet at the end of a bash pipe
        // reads lines, exactly as a program would (core-concepts "Where objects become text").
        var pwsh = _fixture.AcquireFresh();
        var result = BoundedPipeline.Invoke(pwsh,
            "[pscustomobject]@{ A = 1 } | ConvertTo-BashNativeStdin 'Select-Object'", Bound, "converter");
        Assert.Single(result);
        Assert.IsType<string>(result[0].BaseObject);
    }

    [SkippableFact]
    public void Shell_LsLong_IntoFormatStyled_IsTheFsView()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var dir = TempDirWith(("app.cs", 4400), ("notes.txt", 10), ("sub/", 0));
        try
        {
            var lines = RunBash($"ls -la '{ShellPath(dir)}' | Format-Styled").Select(StripAnsi).ToArray();
            var text = string.Join("\n", lines);
            Assert.DoesNotContain("Length", text);
            Assert.Contains(lines, l => l.StartsWith("total "));     // the non-entry record keeps its place
            Assert.Contains(lines, l => l.Contains("Name") && l.Contains("Size") && l.Contains("Modified"));
            Assert.Contains(lines, l => l.Contains("src  app.cs"));
            Assert.Contains(lines, l => l.Contains("dir  sub/"));
        }
        finally { TryDelete(dir); }
    }

    [SkippableFact]
    public void Shell_LsLong_IntoFormatStyledLsSheet_IsTheFsViewInTheLsColours()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var dir = TempDirWith(("app.cs", 4400), ("sub/", 0));
        try
        {
            var lines = RunBash($"ls -la '{ShellPath(dir)}' | Format-Styled -Style ls -Color always");
            var plain = string.Join("\n", lines.Select(StripAnsi));
            Assert.Contains("dir  sub/", plain);
            // ls.pcss: `.dir { color: blue; font-weight: bold }` — blue (34) + bold (1) on the directory row.
            Assert.Contains(lines, l => l.Contains("sub/") && Regex.IsMatch(l, "\u001b\\[(?:[0-9;]*;)?34m"));
        }
        finally { TryDelete(dir); }
    }

    [SkippableFact]
    public void Shell_GetChildItem_IntoFormatStyledProperty_CommaListIsColumns()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var dir = TempDirWith(("a.txt", 3), ("b.txt", 5));
        try
        {
            // `Name,Length` is one bash word: the cmdlet splits it, as Format-Table's binder would split `Name, Length`.
            var lines = RunBash($"Get-ChildItem '{ShellPath(dir)}' | Format-Styled -Property Name,Length").Select(StripAnsi).ToArray();
            Assert.Matches("^Name\\s+Length$", lines[0].TrimEnd());
            Assert.Contains(lines, l => Regex.IsMatch(l, "^a\\.txt\\s+3$"));
            Assert.Contains(lines, l => Regex.IsMatch(l, "^b\\.txt\\s+5$"));
        }
        finally { TryDelete(dir); }
    }

    [SkippableFact]
    public void Shell_Seq_IntoFormatStyled_PrintsTheLines()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        Assert.Equal(new[] { "1", "2", "3" }, RunBash("seq 3 | Format-Styled").Select(StripAnsi).ToArray());
    }

    [SkippableFact]
    public void Shell_Printf_IntoFormatStyled_PrintsTheLines()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        Assert.Equal(new[] { "alpha", "beta" }, RunBash("printf '%s\\n' alpha beta | Format-Styled").Select(StripAnsi).ToArray());
    }

    [SkippableFact]
    public void Shell_ShowStyled_NotATerminal_PassesTheObjectsThrough()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var dir = TempDirWith(("app.cs", 4400), ("sub/", 0));
        try
        {
            var lines = RunBash($"ls '{ShellPath(dir)}' | Show-Styled").Select(StripAnsi).ToArray();
            Assert.DoesNotContain(lines, l => l.Contains("headless"));
            Assert.Contains(lines, l => l.Contains("app.cs"));
            Assert.Contains(lines, l => l.Contains("sub"));
        }
        finally { TryDelete(dir); }
    }

    [SkippableFact]
    public void Shell_FormatStyled_SucceedsWithStatusZero()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunBash("seq 2 | Format-Styled; echo \"rc=$?\"");
        Assert.Equal("rc=0", lines[^1]);
    }

    [SkippableFact]
    public void Shell_BadStylesheet_IsStatusOne_AndNamesTheProblem()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunBash("seq 2 | Format-Styled 'X { colour: red }'; echo \"rc=$?\"", out var pwsh);
        Assert.Equal("rc=1", lines[^1]);
        var err = string.Join("\n", pwsh.Streams.Error.Select(e => e.ToString()));
        Assert.Contains("colour", err);
    }

    [SkippableFact]
    public void UnclosedRule_ErrorDoesNotQuoteTheBuiltInSheet()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        RunPs("1,2 | Format-Styled 'X { color: red'", out var pwsh);
        var err = string.Join("\n", pwsh.Streams.Error.Select(e => e.ToString()));
        Assert.NotEmpty(err);
        Assert.DoesNotContain("Grid-table STRUCTURE", err);
        Assert.DoesNotContain(".header", err);
    }

    // ── What Format-Styled makes of what it receives ─────────────────────────────────────────────────────────

    [SkippableFact]
    public void Scalars_PrintOnePerLine()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        Assert.Equal(new[] { "1", "2", "3" }, RunPs("1,2,3 | Format-Styled").Select(StripAnsi).ToArray());
        Assert.Equal(new[] { "alpha", "beta" }, RunPs("'alpha','beta' | Format-Styled").Select(StripAnsi).ToArray());
    }

    [SkippableFact]
    public void Hashtable_RendersItsKeysAndValues()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunPs("[ordered]@{ alpha = 1; beta = 2 } | Format-Styled").Select(StripAnsi).ToArray();
        var text = string.Join("\n", lines);
        Assert.DoesNotContain("IsReadOnly", text);
        Assert.Contains(lines, l => Regex.IsMatch(l, "^alpha\\s+1$"));
        Assert.Contains(lines, l => Regex.IsMatch(l, "^beta\\s+2$"));
    }

    [SkippableFact]
    public void MixedRecords_ColumnsAreTheUnion_AndTextRecordsKeepTheirPlace()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunPs("""
            'total 8', [pscustomobject]@{ A = 1; B = 2 }, [pscustomobject]@{ A = 3; C = 4 } | Format-Styled
            """).Select(StripAnsi).ToArray();
        Assert.Equal("total 8", lines[0]);
        Assert.Matches("^A\\s+B\\s+C$", lines[1].TrimEnd());
        Assert.Contains(lines, l => Regex.IsMatch(l.TrimEnd(), "^1\\s+2$"));
        Assert.Contains(lines, l => Regex.IsMatch(l.TrimEnd(), "^3\\s+4$"));
    }

    [SkippableFact]
    public void ManyColumns_FitTheWidth_HeadersAreNeverSplitPerLetter()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var props = string.Join("; ", Enumerable.Range(1, 30).Select(i => $"Column{i:00} = 'value-{i}'"));
        var lines = RunPs($"1..3 | ForEach-Object {{ [pscustomobject]@{{ {props} }} }} | Format-Styled -Width 80")
            .Select(StripAnsi).ToArray();
        Assert.Equal(5, lines.Length);                          // header + rule + 3 rows: nothing wraps
        Assert.All(lines, l => Assert.True(TextWidth.Of(l) <= 80, $"{TextWidth.Of(l)} cells: {l}"));
        Assert.StartsWith("Column01", lines[0]);
    }

    [SkippableFact]
    public void NoTerminal_NoColour_NoCarriageReturns_OneRecordPerLine()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunPs("""
            [pscustomobject]@{ PSTypeName = 'Proc'; Name = 'a'; class = 'busy' },
            [pscustomobject]@{ PSTypeName = 'Proc'; Name = 'b'; class = 'busy' } | Format-Styled '.busy { color: red }'
            """);
        Assert.All(lines, l => Assert.DoesNotContain('\u001b', l));
        Assert.All(lines, l => Assert.DoesNotContain('\r', l));
        Assert.All(lines, l => Assert.DoesNotContain('\n', l));
        Assert.Equal(new[] { "Name", "----", "a", "b" }, lines.Select(l => l.TrimEnd()).ToArray());
    }

    [SkippableFact]
    public void ColorAlways_EmitsAnsi()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunPs("""
            [pscustomobject]@{ PSTypeName = 'Proc'; Name = 'a'; class = 'busy' } | Format-Styled '.busy { color: red }' -Color always -Table
            """);
        // red = SGR 31 on the data cell (bold too: the first column is the primary one).
        Assert.Contains(lines, l => Regex.IsMatch(l, "\u001b\\[(1;)?31ma\u001b\\[0m"));
    }

    [SkippableTheory]
    [InlineData(true, null, null, null, null, true)]
    [InlineData(false, null, null, null, null, false)]
    [InlineData(true, "1", null, null, null, false)]       // NO_COLOR (any non-empty value)
    [InlineData(true, null, "0", null, null, false)]       // FORCE_COLOR=0 turns colour off
    [InlineData(false, null, "1", null, null, true)]       // FORCE_COLOR=1 forces it into a pipe
    [InlineData(true, null, null, "dumb", null, false)]    // TERM=dumb
    [InlineData(true, null, null, null, "never", false)]
    [InlineData(false, null, null, null, "always", true)]
    [InlineData(true, "1", null, null, "always", true)]    // an explicit -Color beats the environment
    public void ColorPolicy_FollowsTheTerminalAndTheConventions(bool tty, string? noColor, string? forceColor, string? term,
        string? colorParam, bool expected)
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var env = new Dictionary<string, string?> { ["NO_COLOR"] = noColor, ["FORCE_COLOR"] = forceColor, ["TERM"] = term ?? "xterm" };
        Assert.Equal(expected, StyledColor.Enabled(colorParam, tty, n => env.GetValueOrDefault(n)));
    }

    [SkippableFact]
    public void HostileText_CannotDriveTheTerminal()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        // A file name or process title holding OSC (retitle) and CSI (clear screen) sequences.
        var lines = RunPs("""
            [pscustomobject]@{ Name = "evil`e]0;pwned`a`e[2Jname"; Size = 1 },
            [pscustomobject]@{ Name = "ok"; Size = 2 } | Format-Styled -Color always
            """);
        var all = string.Join("\n", lines);
        // Ordinal: a culture-aware search ignores control characters, so "\e]" would "match" any ']'.
        Assert.False(all.Contains("\u001b]", StringComparison.Ordinal), all);
        Assert.False(all.Contains("\u001b[2J", StringComparison.Ordinal), all);
        Assert.False(all.Contains('\a'), all);
        Assert.Contains("evil?]0;pwned??[2Jname", StripAnsi(all));
        // The text-line path too.
        var plain = RunPs("\"bad`e[2Jline\" | Format-Styled");
        Assert.Equal(new[] { "bad?[2Jline" }, plain);
    }

    [SkippableFact]
    public void IdSelector_MatchesTheRowsIdOrName()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunPs("""
            [pscustomobject]@{ PSTypeName = 'T'; Name = 'aa' }, [pscustomobject]@{ PSTypeName = 'T'; Name = 'bb' } |
                Format-Styled '#bb { color: red } T { color: #88ccff }' -Color always
            """);
        Assert.Contains(lines, l => l.Contains("bb") && Regex.IsMatch(l, "\u001b\\[(1;)?31m"));
        Assert.Contains(lines, l => l.Contains("aa") && !l.Contains("31m"));
    }

    [SkippableFact]
    public void HexColour_PicksTheNearestTerminalColour()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunPs("""
            [pscustomobject]@{ PSTypeName = 'Proc'; Name = 'a' } | Format-Styled 'Proc { color: #88ccff }' -Color always -Table
            """);
        // The depth follows TERM/COLORTERM/WT_SESSION, read as the cmdlet reads them (module mode: every variable
        // counts as exported). 16 colours: the nearest is bright cyan (96), not white (37); 256: an xterm index;
        // truecolor: the exact RGB.
        string sgr = StyledColor.Depth(Environment.GetEnvironmentVariable) switch
        {
            StyledColorDepth.TrueColor => "38;2;136;204;255",
            StyledColorDepth.Ansi256 => "38;5;(?!(?:7|15|231|255)m)[0-9]+",
            _ => "96",
        };
        Assert.Contains(lines, l => Regex.IsMatch(l, "\u001b\\[(1;)?" + sgr + "ma\u001b\\[0m"));
    }

    // Each depth checked with a stand-in environment, so the codes for every terminal are pinned whatever the box
    // running the tests sets in TERM / COLORTERM / WT_SESSION.
    [SkippableTheory]
    [InlineData(null, null, null, "Standard16")]
    [InlineData("dumb", null, null, "Standard16")]
    [InlineData("xterm-256color", null, null, "Ansi256")]
    [InlineData("xterm-256color", "truecolor", null, "TrueColor")]
    [InlineData("dumb", "24bit", null, "TrueColor")]
    [InlineData(null, null, "{guid}", "TrueColor")]
    public void Depth_FollowsTermColortermAndWindowsTerminal(string? term, string? colorTerm, string? wt, string expected)
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var env = new Dictionary<string, string?> { ["TERM"] = term, ["COLORTERM"] = colorTerm, ["WT_SESSION"] = wt };
        Assert.Equal(expected, StyledColor.Depth(n => env.GetValueOrDefault(n)).ToString());
    }

    [SkippableTheory]
    [InlineData("Standard16", "\u001b[96m")]          // nearest of the 16: bright cyan, not white
    [InlineData("Ansi256", "\u001b[38;5;117m")]       // xterm cube (2,4,5)
    [InlineData("TrueColor", "\u001b[38;2;136;204;255m")]
    public void HexColour_SgrAtEachDepth(string depth, string expected)
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var style = new StyledCellStyle(new Strata.Properties.Styling.ColorValue(0x88, 0xcc, 0xff), null,
            false, false, false, false, false);
        Assert.Equal(expected, StyledColor.Sgr(style, Enum.Parse<StyledColorDepth>(depth)));
    }

    // ── Sheets chosen by the kind of object ──────────────────────────────────────────────────────────────────

    private const string PingRows = """
        function New-Reply($seq, $ms, $cls) {
            $o = [pscustomobject]@{ Seq = $seq; Target = 'h'; Address = '10.0.0.1'; Time = $ms; Ttl = 64; Status = 'ok'; class = $cls;
                                    BashText = "reply from 10.0.0.1: icmp_seq=$seq ttl=64 time=$ms ms" }
            $o.PSObject.TypeNames.Insert(0, 'PsBash.PingReply'); $o
        }
        """;

    [SkippableFact]
    public void PingReplies_AreATable_ColouredByLatency()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunPs(PingRows + "\n@(New-Reply 1 12 ok; New-Reply 2 450 high) | Format-Styled -Color always");
        var plain = lines.Select(StripAnsi).ToArray();
        Assert.Contains(plain, l => l.Contains("Seq") && l.Contains("Time") && l.Contains("Ttl"));
        Assert.Contains(lines, l => l.Contains("\u001b[92m"));      // .ok   brightgreen
        Assert.Contains(lines, l => l.Contains("\u001b[1;91m"));    // .high brightred bold
    }

    [SkippableFact]
    public void PsEntries_AreTheCuratedProcessView()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var lines = RunPs("""
            function New-Ps($procId, $cpu, $cmd) {
                $o = [pscustomobject]@{ PID = $procId; PPID = 1; User = 'me'; CPU = $cpu; MemoryMB = 12; Command = $cmd;
                                        BashText = "me $procId $cpu $cmd" }
                $o.PSObject.TypeNames.Insert(0, 'PsBash.PsEntry'); $o
            }
            @(New-Ps 10 1.5 bash; New-Ps 11 80 hog) | Format-Styled
            """).Select(StripAnsi).ToArray();
        Assert.Matches("^\\s*PID\\s+User\\s+%CPU\\s+MemMB\\s+Command$", lines[0].TrimEnd());
        Assert.Contains(lines, l => Regex.IsMatch(l, "^\\s*11\\s+me\\s+80\\s+12\\s+hog$"));
    }

    private const string GitRows = """
        function New-Status($path, $cls) {
            $o = [pscustomobject]@{ State = $cls; Path = $path; class = $cls; BashText = " M $path" }
            $o.PSObject.TypeNames.Insert(0, 'PsBash.GitStatusEntry')
            $o.PSObject.Members.Add([System.Management.Automation.PSMemberSet]::new('PSStandardMembers',
                [System.Management.Automation.PSMemberInfo[]]@([System.Management.Automation.PSPropertySet]::new('DefaultDisplayPropertySet', [string[]]@('State','Path')))))
            $o
        }
        """;

    [SkippableFact]
    public void GitRows_PickTheGitSheetWithoutBeingNamed()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var auto = RunPs(GitRows + "\n@(New-Status a.txt modified; New-Status b.txt staged) | Format-Styled -Color always");
        var named = RunPs(GitRows + "\n@(New-Status a.txt modified; New-Status b.txt staged) | Format-Styled git -Color always");
        Assert.Equal(named, auto);
        Assert.Contains(auto, l => l.Contains("\u001b[93m"));    // .modified brightyellow
        Assert.Contains(auto.Select(StripAnsi), l => Regex.IsMatch(l.TrimEnd(), "^State\\s+Path$"));
    }

    [SkippableFact]
    public void ShowStyled_RowsWithoutAName_SummarizeByTheirDisplayColumns()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        // B10: git rows have no Name, so the viewer's summary line was empty. Their DefaultDisplayPropertySet is the summary.
        var rows = RunPsObjects(GitRows + "\nNew-Status a.txt modified");
        Assert.Equal(new[] { "State", "Path" }, ShowStyledCommand.SummaryProperties(rows, null));
        Assert.Equal(new[] { "Path" }, ShowStyledCommand.SummaryProperties(rows, new[] { "Path" }));
        var named = RunPsObjects("[pscustomobject]@{ Name = 'x'; Size = 1 }");
        Assert.Null(ShowStyledCommand.SummaryProperties(named, null));
    }

    [SkippableFact]
    public void FormatStyled_StylesheetPath_IsRelativeToTheLocation()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var dir = TempDirWith(("sub/", 0));
        try
        {
            File.WriteAllText(Path.Combine(dir, "rel.pcss"), ".hot { color: red }\n");
            // The runspace location is not the process's working directory: a path must resolve against the former.
            var lines = RunPs($$"""
                Set-Location -LiteralPath '{{Path.Combine(dir, "sub")}}'
                [pscustomobject]@{ PSTypeName = 'T'; Name = 'x'; class = 'hot' } | Format-Styled ../rel.pcss -Color always
                """);
            Assert.Contains(lines, l => Regex.IsMatch(l, "\u001b\\[(1;)?31m"));
        }
        finally { TryDelete(dir); }
    }

    [SkippableFact]
    public void ShowStyled_StylesheetPath_IsRelativeToTheLocation()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        var dir = TempDirWith(("sub/", 0));
        try
        {
            File.WriteAllText(Path.Combine(dir, "rel.pcss"), ".hot { color: red }\n");
            var pwsh = _fixture.AcquireFresh();
            pwsh.AddCommand("Set-Location").AddParameter("LiteralPath", Path.Combine(dir, "sub")).Invoke();
            pwsh.Commands.Clear();
            var css = ShowStyledCommand.StylesheetText(pwsh.Runspace.SessionStateProxy.Path, "../rel.pcss");
            Assert.Contains(".hot", css);
        }
        finally { TryDelete(dir); }
    }

    [SkippableFact]
    public void StylesheetPath_ThatDoesNotExist_SaysFileNotFound()
    {
        Skip.IfNot(StrataBuild.Enabled, StrataBuild.SkipReason);
        RunPs("1 | Format-Styled ./nope.pcss", out var pwsh);
        var err = string.Join("\n", pwsh.Streams.Error.Select(e => e.ToString()));
        Assert.Contains("nope.pcss", err);
        Assert.Contains("No such file", err);
    }
}
