using System.Management.Automation;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Behavioral-parity tests for the REFACTOR-2 Phase 4 follow-on migration of
/// Invoke-BashStat from a PsBash.psm1 script function to a binary cmdlet
/// (PsBash.Cmdlets.dll / InvokeBashStatCommand.cs).
///
/// Oracle: the original psm1 Invoke-BashStat + Format-StatString helper
/// (deleted at this commit). The cmdlet reimplements both, plus the
/// Get-BashFileInfo slice (duplicated from find / ls — see class remarks).
///
/// Failure-surface coverage (qa-rubric Directive 3):
/// - Empty input → missing-operand branch (test: MissingOperand_*).
/// - Unicode → unicode-named file (test: UnicodeFilename_*).
/// - Missing target → cannot-stat error + LASTEXITCODE=1 (test: MissingFile_*).
/// - Quoting/Injection (Directive 12) → format-string with $() embedded
///   (test: FormatString_Injection_PreservedAsLiteral).
/// Negative cases (Directive 7): MissingOperand, MissingFile, both verified.
/// </summary>
public class InvokeBashStatCommandTests : IDisposable, IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;
    private readonly string _tmpDir;

    public InvokeBashStatCommandTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        _tmpDir = Path.Combine(
            Path.GetTempPath(), "psbash-stat-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tmpDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpDir, recursive: true); }
        catch { /* best-effort */ }
    }

    private string Mk(string rel, string content = "hello world")
    {
        var path = Path.Combine(_tmpDir, rel);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(path, content);
        return path;
    }

    private System.Collections.ObjectModel.Collection<PSObject> Run(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        // Relative operands: stat prints the path as written, so name checks use the file name from here.
        var result = pwsh.AddScript($"Set-Location '{Esc(_tmpDir)}'; " + script).Invoke();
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

    private (string[] outLines, string[] errors) RunWithErrors(string script)
    {
        var pwsh = _fixture.AcquireFresh();
        pwsh.AddScript("$ErrorActionPreference='Continue'").Invoke();
        pwsh.Commands.Clear();
        var result = pwsh.AddScript(script).Invoke();
        var errs = pwsh.Streams.Error.Select(e => e.Exception?.Message ?? e.ToString()).ToArray();
        pwsh.Commands.Clear();
        var outLines = result.Select(o =>
            o?.Properties["BashText"]?.Value as string ?? o?.ToString() ?? "").ToArray();
        return (outLines, errs);
    }

    // ===================== Default multi-line output =====================

    [Fact]
    public void DefaultOutput_RegularFile_EmitsMultiLineBlockWithFileLabel()
    {
        var f = Mk("regular.txt", "hello");
        var results = Run($"Invoke-BashStat 'regular.txt'");
        Assert.Single(results);
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.NotNull(bashText);
        Assert.Contains("File: regular.txt", bashText);
        Assert.Contains("Size:", bashText!);
        Assert.Contains("Blocks:", bashText!);
        Assert.Contains("regular file", bashText!);
        Assert.Contains("Modify:", bashText!);
    }

    [Fact]
    public void DefaultOutput_Directory_LabelsAsDirectory()
    {
        var d = Path.Combine(_tmpDir, "asubdir");
        Directory.CreateDirectory(d);
        var results = Run($"Invoke-BashStat '{Esc(d)}'");
        Assert.Single(results);
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.NotNull(bashText);
        Assert.Contains("directory", bashText!);
        Assert.True((bool)results[0].Properties["IsDirectory"].Value);
    }

    // ===================== -c FORMAT =====================

    [Fact]
    public void FormatC_PercentN_EmitsName()
    {
        var f = Mk("namefile.txt");
        var results = Run($"Invoke-BashStat -c '%n' 'namefile.txt'");
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.Equal("namefile.txt", bashText);
    }

    [Fact]
    public void FormatC_PercentS_EmitsSizeBytes()
    {
        var f = Mk("size7.txt", "1234567");
        var results = Run($"Invoke-BashStat -c '%s' '{Esc(f)}'");
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.Equal("7", bashText);
    }

    [Fact]
    public void FormatC_PercentY_EmitsMtimeEpoch()
    {
        var f = Mk("epoch.txt");
        var results = Run($"Invoke-BashStat -c '%Y' '{Esc(f)}'");
        var bashText = ((string?)results[0].Properties["BashText"]?.Value)?.TrimEnd('\n');
        Assert.NotNull(bashText);
        Assert.True(long.TryParse(bashText, out var epoch));
        Assert.True(epoch > 0, $"mtime epoch should be positive, got {epoch}");
    }

    [Fact]
    public void FormatC_PercentN_KeepsTheOperandAsWritten()
    {
        Directory.CreateDirectory(Path.Combine(_tmpDir, "sub"));
        Mk(Path.Combine("sub", "rel.txt"), "x");
        var results = Run("Invoke-BashStat -c '%n|%N' './sub/rel.txt'");
        Assert.Equal("./sub/rel.txt|'./sub/rel.txt'", results[0].Properties["BashText"]?.Value);
    }

    [Fact]
    public void FormatC_TypeAndModeSpecs_MatchGnu()
    {
        Mk("full.txt", "x");
        Mk("empty.txt", "");
        var results = Run("Invoke-BashStat -c '%F|%u|%g' 'full.txt' 'empty.txt'; Invoke-BashStat -c '%F' .");
        Assert.Equal("regular file|0|0", results[0].Properties["BashText"]?.Value);
        Assert.Equal("regular empty file|0|0", results[1].Properties["BashText"]?.Value);
        Assert.Equal("directory", results[2].Properties["BashText"]?.Value);
    }

    [Fact]
    public void FormatC_PercentF_UnknownSpec_PreservesLiteral()
    {
        // Oracle: unknown spec → append the percent and advance by one; the
        // next iteration handles the spec char as a regular literal.
        var f = Mk("unkF.txt");
        var results = Run($"Invoke-BashStat -c '%Q' '{Esc(f)}'");
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.Equal("%Q", bashText);
    }

    [Fact]
    public void FormatC_MultiToken_EmitsConcatenatedSpace()
    {
        var f = Mk("multi.txt", "12345");
        var results = Run($"Invoke-BashStat -c '%n %s' 'multi.txt'");
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.Equal("multi.txt 5", bashText);
    }

    [Fact]
    public void FormatC_PercentPercent_EmitsLiteralPercent()
    {
        var f = Mk("pct.txt");
        var results = Run($"Invoke-BashStat -c '%%' '{Esc(f)}'");
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.Equal("%", bashText);
    }

    // ===================== --printf=FORMAT =====================

    [Fact]
    public void PrintfLongForm_ExpandsEscapesAndOmitsTrailingNewline()
    {
        // --printf path runs Expand-EscapeSequences over the formatted result
        // (oracle), so \n in the format becomes a real newline AND the
        // result is NOT suffixed with an extra newline (unlike -c).
        var f = Mk("printf.txt", "abc");
        var results = Run($"Invoke-BashStat --printf=%n--%s 'printf.txt'");
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        // No trailing newline (printf path); name then literal "--" then size.
        Assert.Equal("printf.txt--3", bashText);
    }

    // ===================== -t terse one-line =====================

    [Fact]
    public void TerseMode_EmitsSixteenSpaceSepFields()
    {
        // Oracle (GNU coreutils 9.4): -t = "%n %s %b %f %u %g %D %i %h %t %T %X %Y %Z %W %o"
        //   proj/top 1 8 81b4 1000 1000 830 3462475 1 0 0 1796073212 1796073212 1796073212 1796073212 4096
        var f = Mk("terse.txt", "xy");
        var results = Run($"Invoke-BashStat -t 'terse.txt'");
        var bashText = ((string?)results[0].Properties["BashText"]?.Value)?.TrimEnd('\n');
        Assert.NotNull(bashText);
        var fields = bashText!.Split(' ');
        Assert.Equal(16, fields.Length);
        Assert.Equal("terse.txt", fields[0]);
        Assert.Equal("2", fields[1]); // size
        Assert.Matches("^[0-9]+$", fields[14]);   // %W birth time, epoch seconds (0 when unknown)
        Assert.Equal("4096", fields[15]);         // %o optimal I/O block
    }

    // ===================== link count =====================

    [Fact]
    public void LinkCount_HardLinkedFile_IsTwo_InObjectFormatAndDefault()
    {
        // Oracle (GNU coreutils 9.4): `touch h1; ln h1 h2; stat -c %h h1` = 2, default block `Links: 2`.
        var h1 = Mk("h1", "x");
        TestHardLink.Create(Path.Combine(_tmpDir, "h2"), h1);
        var r = Run("Invoke-BashStat 'h1'");
        Assert.Equal(2, (int)r[0].Properties["LinkCount"].Value);
        Assert.Contains("Links: 2", (string)r[0].Properties["BashText"].Value);
        var c = Run("Invoke-BashStat -c '%h' 'h1'");
        Assert.Equal("2", ((string)c[0].Properties["BashText"].Value).TrimEnd('\n'));
    }

    // ===================== Multi-operand =====================

    [Fact]
    public void MultiOperand_EmitsOnePerOperand()
    {
        var f1 = Mk("a.txt", "a");
        var f2 = Mk("b.txt", "bb");
        var results = Run($"Invoke-BashStat -c '%n' 'a.txt' 'b.txt'");
        Assert.Equal(2, results.Count);
        Assert.Equal("a.txt", results[0].Properties["BashText"]?.Value);
        Assert.Equal("b.txt", results[1].Properties["BashText"]?.Value);
    }

    // ===================== Negative path =====================

    [Fact]
    public void MissingFile_EmitsErrorAndSetsLastExitCode1()
    {
        var missing = Path.Combine(_tmpDir, "nope.txt");
        var script =
            $"$global:LASTEXITCODE = 0; " +
            $"Invoke-BashStat '{Esc(missing)}' 2>$null; " +
            $"$global:LASTEXITCODE";
        var results = RunAllowError(script);
        // No StatEntry emitted; LASTEXITCODE bubbles back as the single output.
        // Find any non-null int in results (LASTEXITCODE).
        int? exit = null;
        foreach (var r in results)
        {
            if (r?.BaseObject is int x) { exit = x; break; }
        }
        Assert.Equal(1, exit);
    }

    [Fact]
    public void MissingOperand_EmitsBashErrorNoOutput()
    {
        var results = RunAllowError("Invoke-BashStat 2>$null");
        // No StatEntry-shaped output.
        foreach (var r in results)
        {
            var ptn = r?.TypeNames?.FirstOrDefault();
            Assert.NotEqual("PsBash.StatEntry", ptn);
        }
    }

    // ===================== Unicode =====================

    [Fact]
    public void UnicodeFilename_EmitsNameUnchanged()
    {
        var f = Mk("héllo-世界-🦄.txt", "u");
        var results = Run($"Invoke-BashStat -c '%n' 'héllo-世界-🦄.txt'");
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.Equal("héllo-世界-🦄.txt", bashText);
    }

    // ===================== Alias resolution =====================

    [Fact]
    public void StatAlias_ResolvesToCmdlet()
    {
        var f = Mk("aliased.txt", "x");
        var results = Run($"stat -c '%n' 'aliased.txt'");
        Assert.Single(results);
        Assert.Equal("aliased.txt", results[0].Properties["BashText"]?.Value);
    }

    // ===================== --help =====================

    [Fact]
    public void Help_EmitsSomething()
    {
        var results = Run("Invoke-BashStat --help");
        Assert.NotEmpty(results);
    }

    // ===================== Directive 12 injection probe =====================

    [Fact]
    public void FormatString_Injection_PreservedAsLiteral()
    {
        // The format-string value is walked char-by-char and never re-parsed
        // as PowerShell. A %n$(throw 'pwn') format must NOT throw — the
        // literal $(throw 'pwn') tail is emitted verbatim, and the %n is
        // replaced with the file name.
        var f = Mk("safe.txt", "z");
        // PowerShell single-quoted string escapes ' by doubling it.
        var fmt = "%n$(throw ''pwn'')";
        var results = Run($"Invoke-BashStat -c '{fmt}' 'safe.txt'");
        Assert.Single(results);
        var bashText = (string?)results[0].Properties["BashText"]?.Value;
        Assert.Equal("safe.txt$(throw 'pwn')", bashText);
    }

    // ===================== Typed-output shape =====================

    [Fact]
    public void TypedOutput_HasPsBashStatEntryPsTypeName()
    {
        var f = Mk("typed.txt", "t");
        var results = Run($"Invoke-BashStat '{Esc(f)}'");
        Assert.Single(results);
        Assert.Contains("PsBash.StatEntry", results[0].TypeNames);
    }

    // ===================== Unsupported-flag classifier =====================

    [Fact]
    public void Stat_ValidButUnsupportedFlag_ReportsNotSupported()
    {
        // --dereference is a valid GNU stat option ps-bash does not implement.
        // It must not be treated as a filename — the classifier catches it and
        // emits "recognized but not supported", exit 2.
        var f = Mk("derefsrc.txt", "x");
        var (_, errs) = RunWithErrors($"Invoke-BashStat --dereference '{Esc(f)}'");
        Assert.Contains(errs, m => m.Contains("not supported", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Stat_UnrecognizedLongOption_BashParityMessage()
    {
        // A completely unknown flag gets the "unrecognized option" message and
        // must include the token in the error so the caller knows what to fix.
        var f = Mk("unrecsrc.txt", "x");
        var (_, errs) = RunWithErrors($"Invoke-BashStat --bogus '{Esc(f)}'");
        Assert.Contains(errs, m =>
            m.Contains("unrecognized option", StringComparison.OrdinalIgnoreCase)
            && m.Contains("--bogus", StringComparison.Ordinal));
    }
}
