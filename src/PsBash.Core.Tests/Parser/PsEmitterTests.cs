using System.Collections.Immutable;
using Xunit;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;

namespace PsBash.Core.Tests.Parser;

public class PsEmitterTests
{
    /// <summary>The emitted `( BODY )`: the subshell scope (state save/restore, the working directory included).</summary>
    private static string Sub(string body) => PsBuild.ShellStateScope(body);

    [Theory]
    [InlineData("echo foo\\\nbar", "foobar")]
    [InlineData("echo \"x\\\ny\"", "xy")]
    public void Transpile_BackslashNewlineInsideAWord_IsRemoved(string src, string joined)
    {
        // `foo\<nl>bar` is `foobar` (also inside double quotes); it used to become foo, newline, bar.
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains(joined, ps);
        Assert.DoesNotContain("\n", ps.Replace("\r", "").TrimEnd('\n').Replace("Invoke-BashEcho", ""));
    }

    [Theory]
    [InlineData("cd -- sub", "'sub'")]
    [InlineData("cd -L sub", "'sub'")]
    [InlineData("cd -P -- sub", "'sub'")]
    public void Transpile_CdLeadingOptions_AreNotTheDirectory(string src, string target)
    {
        // `cd -- dir` tried to enter a directory named `--` ("No such file or directory").
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains(target, ps);
        Assert.DoesNotContain("'--'", ps);
        Assert.DoesNotContain("'-L'", ps);
        Assert.DoesNotContain("'-P'", ps);
    }

    [Theory]
    [InlineData("foo=a; echo \"${foo#[b]}\"")]
    [InlineData("foo=a; echo \"${foo#[A]}\"")]
    public void Transpile_PrefixStripWithBracketPattern_IsAStripNotAnElementLength(string src)
    {
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::Remove($env:foo, '[", ps);
        Assert.DoesNotContain(".Length", ps);
    }

    [Theory]
    [InlineData("test a != b", "Invoke-BashTest a '!=' b")]
    [InlineData("echo a != b", "a != b")]
    [InlineData("echo x !=y", "!=y")]
    public void Transpile_BangEqualsInArguments_IsOneWord(string src, string expected)
    {
        var ps = PsEmitter.Transpile(src)!;
        Assert.DoesNotContain("! =", ps);
        Assert.Contains(expected.Replace("'!='", "!="), ps.Replace("'!='", "!="));
    }

    [Fact]
    public void Transpile_BracketNegationBindsTighterThanOr_NegatesOnlyTheFirstClause()
    {
        var ps = PsEmitter.Transpile("[ ! -n x -o -z \"\" ]")!;
        Assert.Contains(" -or ", ps);
        Assert.DoesNotContain("!((", ps);
    }

    [Fact]
    public void Transpile_TestWithOperatorWordAsOperand_IsNotSplitThere()
    {
        var ps = PsEmitter.Transpile("[ 1 -ne 0 -a -o != -- ]")!;
        Assert.DoesNotContain(" -or ", ps);
    }

    [Fact]
    public void Transpile_EmptyStripPattern_IsAStripNotALength()
    {
        var ps = PsEmitter.Transpile("echo \"${var#}}\"")!;
        Assert.DoesNotContain(".Length", ps);
        Assert.Contains("BashLocale]::Length(", PsEmitter.Transpile("echo \"${#var}\""));
    }

    [Theory]
    [InlineData("echo ${p/~/z}")]
    [InlineData("echo ${p//~/z}")]
    public void Transpile_PatsubTildePattern_IsTheHomeDirectory(string src)
        => Assert.Contains("$HOME", PsEmitter.Transpile(src));

    [Theory]
    [InlineData("echo `cat F` world > F")]
    [InlineData("echo $(cat F) world >> F")]
    public void Transpile_CommandSubInWordsOfRedirectedCommand_RunsBeforeTheRedirectOpens(string src)
    {
        // bash expands the words first; the redirect stage truncates its file as the pipeline starts. So the statement
        // that runs cat stands before the call, and the redirect stage on the call itself.
        Assert.Matches(@"(?s)^& \{ \$__bashsplat0 = .*Invoke-BashCat.*; Invoke-BashEcho @__bashsplat0 \S+ \| Invoke-BashRedirect ",
            PsEmitter.Transpile(src)!.TrimStart());
    }

    [Fact]
    public void Transpile_CaseOnCommandSub_SwitchesOnAStringSoAnEmptyResultStillMatches()
        => Assert.Contains("switch ([string]$(", PsEmitter.Transpile("case `true` in *) echo two;; esac"));

    [Fact]
    public void Transpile_CaseWithNoArms_DoesNothingInsteadOfAnEmptySwitch()
    {
        var ps = PsEmitter.Transpile("case foo in\nesac\necho empty")!;
        Assert.DoesNotContain("switch", ps);
        Assert.Contains("Invoke-BashEcho empty", ps);
    }

    [Theory]
    [InlineData("while false; do\ndone")]
    [InlineData("if true; then\nfi")]
    [InlineData("for x in a; do\ndone")]
    [InlineData("if true; then :; else\nfi")]
    public void Transpile_EmptyCompoundBody_IsASyntaxError(string src)
        => Assert.ThrowsAny<PsBash.Core.Parser.ParseException>(() => PsEmitter.Transpile(src));

    [Fact]
    public void Transpile_LengthOperatorFollowedByTestOperator_IsABadSubstitution()
    {
        var result = PsEmitter.Transpile("echo ${#x-default}");
        Assert.Contains("bad substitution", result);
        Assert.Contains("${#x-default}", result);
    }

    [Fact]
    public void Transpile_LengthOfUnsetUnderNounset_ReadsTheVariableStrictly()
    {
        var result = PsEmitter.Transpile("set -u; echo ${#undef}");
        Assert.Contains("unbound variable", result);
    }

    [Fact]
    public void Transpile_EnvPrefixBeforeEmptyExpandingCommandWord_PersistsTheAssignment()
    {
        var result = PsEmitter.Transpile("foo=alive! $unset");
        // Empty expansion → plain assignment (no save/restore); otherwise the temporary binding. A command named at run
        // time may be a declaration, so the unit's plain writes consult the run-time attribute table (PsBuild.AssignAttributed).
        Assert.Contains("Count -eq 0) { if ([PsBash.Cmdlets.BashShellState]::AssignScalar('foo', ", result);
        Assert.Contains("finally", result);
    }

    [Theory]
    [InlineData("[ a ] 2>/dev/null")]
    [InlineData("[ -f x ] >/dev/null || echo no")]
    [InlineData("if [ a ] 2>&1; then echo y; fi")]
    public void Transpile_SingleBracketTestWithTrailingRedirect_Parses(string bash)
    {
        Assert.False(string.IsNullOrEmpty(PsEmitter.Transpile(bash)));
    }

    [Fact]
    public void Transpile_ReturnWithNonNumericWord_ReportsNumericArgumentRequired()
    {
        var result = PsEmitter.Transpile("f() { return abc; }");
        Assert.Contains("numeric argument required", result);
        Assert.DoesNotContain("LASTEXITCODE = abc", result);
    }

    [Fact]
    public void Transpile_ReturnLiteralNumber_IsUnchanged() =>
        Assert.Contains("$global:LASTEXITCODE = 3; return", PsEmitter.Transpile("f() { return 3; }"));

    [Theory]
    [InlineData("$foo-bar() { ls; }")]
    [InlineData("foo-$(echo hi)() { ls; }")]
    public void Transpile_FunctionNameWithExpansion_IsNotAValidIdentifier(string bash)
    {
        var result = PsEmitter.Transpile(bash);
        Assert.Contains("not a valid identifier", result);
        Assert.DoesNotContain("function ", result);
    }

    [Fact]
    public void Transpile_FunctionDefinedAsFunctionBody_IsASyntaxError() =>
        Assert.ThrowsAny<Exception>(() => PsEmitter.Transpile("f() g() { echo hi; }"));

    [Fact]
    public void Transpile_DeclareLowerUpper_ConvertsLaterAssignments()
    {
        var result = PsEmitter.Transpile("declare -l q; q=ABC; declare -u w=abc; w=xyz");
        Assert.Contains("ToLowerInvariant()", result);
        Assert.Contains("ToUpperInvariant()", result);
    }

    [Fact]
    public void Transpile_StripPatternWithLiteralParen_KeepsTheSubexpressionBalanced()
    {
        // A raw `\(` inside "$( … )" unbalances PowerShell's naive paren scan ("missing the closing ')'"): an operand
        // with a paren is emitted outside the string (PsBuild.HostileInStringSubexpression), where a paren is plain text.
        var result = PsEmitter.Transpile("echo \"${line##*([}\"");
        Assert.DoesNotContain("\"$(", result);
        Assert.Contains("Remove($env:line, '*([', $false, $true)", result);
    }

    [Theory]
    [InlineData("v={X,Y}", "{X,Y}")]
    [InlineData("v=a{b,c}d", "a{b,c}d")]
    [InlineData("v={1..3}", "{1..3}")]
    public void Transpile_BraceExpansionOnAssignmentRhs_StaysLiteral(string bash, string stored)
    {
        var result = PsEmitter.Transpile(bash);
        Assert.Contains(stored, result);
        Assert.DoesNotContain("@(", result);
    }

    [Theory]
    [InlineData("set")]
    [InlineData("declare")]
    [InlineData("typeset")]
    public void Transpile_BareVariableListing_UsesPlainListMode(string cmd)
    {
        var ps = PsEmitter.Transpile(cmd + " | grep x")!;
        Assert.Contains("Invoke-BashDeclare", ps);
        Assert.Contains("--bare-list", ps);
    }

    [Fact]
    public void Transpile_BracedVarWithInvalidOperatorChar_IsBadSubstitution()
    {
        var ps = PsEmitter.Transpile("echo ${a&}")!;
        Assert.Contains("bad substitution", ps);
    }

    // `${a[0][0]}` was read as element 0 followed by a literal "[0]" suffix; bash: "${a[0][0]}: bad substitution".
    [Theory]
    [InlineData("echo \"${a[0][0]}\"", "${a[0][0]}")]
    [InlineData("echo ${a[0]x}", "${a[0]x}")]
    public void Transpile_TextAfterSubscript_IsBadSubstitution(string src, string shown)
    {
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains("bad substitution", ps);
        Assert.Contains(shown + ": ", ps);
    }

    // `… | eval "$c"` emitted eval's statement list as a bare pipeline element (the whole script failed to parse);
    // it is now a block that turns the piped records into a stdin scope. (Run-time eval text may turn pipefail on, so
    // there each stage is also an Invoke-BashPipeStage block: PsEmitter.CanSetPipefail.)
    [Theory]
    [InlineData("echo a | eval \"$c\" | wc -l")]
    [InlineData("echo a | eval 'x=1; echo $x'")]
    public void Transpile_EvalAsPipeStage_IsAStdinScopeBlock(string src)
    {
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains("& { $__psbash_stdin_prev = ", ps);
        Assert.DoesNotContain("| $__psbash_eval_src", ps);
        Assert.DoesNotContain("| $env:x", ps);
    }

    // `eval "$c" <<< q` keeps the current shell (dot-sourced) with a save variable of its own (nesting shares the scope).
    [Fact]
    public void Transpile_EvalWithHereString_IsADotSourcedStdinScope()
    {
        var ps = PsEmitter.Transpile("eval \"$c\" <<< q")!;
        Assert.Contains("| Emit-BashLine | . { $__psbash_evin_prev", ps);
    }

    // The runtime eval transpiles its text in a stdin scope whenever one is active.
    [Fact]
    public void Transpile_RuntimeEval_PassesTheActiveStdinScope()
        => Assert.Contains("($null -ne (Get-Variable -Name __BashStdIn -Scope Global", PsEmitter.Transpile("eval \"$c\"")!);

    // `''` as a command: the message went to [Console]::Error, which `2>/dev/null` cannot drop.
    [Fact]
    public void Transpile_EmptyQuotedCommand_ReportsOnTheErrorStream()
    {
        var ps = PsEmitter.Transpile("{ ''; } 2>/dev/null")!;
        // With bash's source prefix (`script.sh: line 1: : command not found`), built at run time.
        Assert.Contains("Write-Error -Message (" + PsBuild.DiagnosticPrefix + " + ': command not found') -ErrorAction Continue; $global:LASTEXITCODE = 127", ps);
        Assert.DoesNotContain("[Console]::Error", ps);
    }

    // A variable ending a "…" part, text glued after the quote: "$env:yx" read another (unset) variable.
    [Theory]
    [InlineData("echo \"$y\"x", "${env:y}x")]
    [InlineData("echo \"${y}\"_z", "${env:y}_z")]
    [InlineData("echo \"$y\"\"x\"", "${env:y}x")]
    [InlineData("for i in a\"$y\"b; do :; done", "a${env:y}b")]
    public void Transpile_QuotedVarThenTextAfterTheQuote_BracesTheVariable(string src, string expected)
    {
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains(expected, ps);
        Assert.DoesNotContain("$env:yx", ps);
    }

    // `for i in =$*=` / `for i in a$x` single-quoted the item: the loop ran once over the literal PS text.
    [Theory]
    [InlineData("for i in =$*=; do echo $i; done", "'=$(if")]
    [InlineData("for i in a$x; do echo $i; done", "'a$env:x'")]
    [InlineData("for i in a$x b; do echo $i; done", "'a$env:x'")]
    [InlineData("for i in =$2=; do echo $i; done", "'=$(if")]
    public void Transpile_ForListExpansionWithText_IsSplitByConvertToBashWords(string src, string leaked)
    {
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains("ConvertTo-BashWords -Parts $__psbash_wp", ps);
        Assert.DoesNotContain(leaked, ps);
    }

    // Bare unquoted $* / $@ is joined with IFS[0] and split again (IFS=x, `"" ""` is one empty field).
    [Fact]
    public void Transpile_UnquotedPositionalList_JoinsThenSplits()
        => Assert.Contains("$__psbash_wp = @(4, (@(", PsEmitter.Transpile("for i in $*; do echo $i; done")!);

    [Theory]
    [InlineData("echo ${a[0]:-x} ${a[@]:1:2} ${a[0]#p} ${a[0]%s} ${a[0]/x/y} ${a[0]^^} ${a[0],,} ${a[0]@Q} ${a[0]-d} ${a[0]+d} ${a[0]=d} ${a[0]?m}")]
    public void Transpile_OperatorAfterSubscript_IsNotBadSubstitution(string src)
        => Assert.DoesNotContain("bad substitution", PsEmitter.Transpile(src)!);

    [Fact]
    public void Transpile_LoneInputRedirectInCommandSub_ReadsTheFile()
    {
        var ps = PsEmitter.Transpile("x=$(< f)")!;
        Assert.Contains("Invoke-BashCat f", ps);
        Assert.DoesNotContain("Out-Null", ps);
    }

    [Theory]
    [InlineData("x=$(echo a; < f)")]
    [InlineData("( < f )")]
    [InlineData("< f | tr a b")]
    public void Transpile_BareInputRedirectElsewhere_OnlyOpensTheFile(string bash)
    {
        var ps = PsEmitter.Transpile(bash)!;
        Assert.Contains("Invoke-BashCat f", ps);
        Assert.Contains("Out-Null", ps);
    }

    [Fact]
    public void Transpile_GlobArgument_StopsBeforeCommandWhenExpansionFails()
    {
        var ps = PsEmitter.Transpile("echo *.ZZ")!;
        Assert.Contains("if (-not $?) { return }", ps);
        Assert.True(ps.IndexOf("if (-not $?)", StringComparison.Ordinal) < ps.IndexOf("Invoke-BashEcho @", StringComparison.Ordinal));
    }

    [Fact]
    public void Transpile_BracketWithVariableOperator_DelegatesToRuntimeTest()
    {
        var ps = PsEmitter.Transpile("op='='; [ a $op a ] && echo true")!;
        Assert.Contains("Invoke-BashTest @__psbT", ps);
        Assert.Contains("ConvertTo-BashWords", ps);
    }

    [Fact]
    public void Transpile_RegexMatch_RunsTheEreEngineNotDotNetRegex()
    {
        // nocasematch and every ERE rule live in BashPatternMatch.EreTest: PowerShell's -match/-cmatch is .NET regex
        // (leftmost-first, Perl syntax), not glibc's leftmost-longest POSIX ERE.
        var ps = PsEmitter.Transpile("[[ ABC =~ abc ]]")!;
        Assert.Contains("BashPatternMatch]::EreTest(", ps);
        Assert.DoesNotContain("-cmatch", ps);
        Assert.DoesNotContain("-match", ps);
    }

    [Theory]
    [InlineData("[[ 'a.c' =~ a\".\"c ]]", "('a' + [PsBash.Cmdlets.BashPatternMatch]::EreQuote([string](")]
    [InlineData("[[ 'a b' =~ 'a 'b ]]", "([PsBash.Cmdlets.BashPatternMatch]::EreQuote('a ') + 'b')")]
    [InlineData("[[ d =~ ^\\d$ ]]", "('^' + [PsBash.Cmdlets.BashPatternMatch]::EreQuote('d') + '$')")]
    public void Transpile_RegexMatch_QuotedPartsMatchThemselves(string src, string expected)
    {
        Assert.Contains(expected, PsEmitter.Transpile(src)!);
    }

    [Fact]
    public void Transpile_RegexMatch_UnbalancedCloseParenEndsTheRegexOperand()
    {
        var ps = PsEmitter.Transpile("[[ ! (\" x \" =~ \" -a \" || \" x \" =~ \" -b \") ]]")!;
        Assert.DoesNotContain("unsupported test operator", ps);
    }

    [Theory]
    [InlineData("cd a b")]
    [InlineData("cd -- a b c")]
    public void Transpile_CdWithTwoOperands_FailsWithoutChangingDirectory(string src)
    {
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains("cd: too many arguments", ps);
        Assert.Contains("$global:LASTEXITCODE = 1", ps);
        Assert.DoesNotContain("Set-Location", ps);
    }

    [Theory]
    [InlineData("declare -A a=(['a+1']=c)", "'a+1', (")]
    [InlineData("declare -A a=([\"q r\"]=2)", "'q r', (")]
    [InlineData("declare -A a=([plain]=v ['k']=w)", "'k', (")]
    public void Transpile_AssocLiteralWithQuotedKey_StoresTheKeyWithoutItsQuotes(string src, string entry)
    {
        // `['a+1']=c` stored the key as 'a+1' WITH the quotes, so `${a[a+1]}` never found it.
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains(entry, ps);
        Assert.DoesNotContain("''a", ps);
    }

    [Theory]
    [InlineData("break")]
    [InlineData("continue")]
    [InlineData("if true; then echo one; continue; echo two; fi")]
    // bash 5.2 resets the loop level on a function call: a function's break never reaches its caller's loop.
    [InlineData("f() { break; }")]
    [InlineData("f() { if break; then echo hi; fi; }; f")]
    public void Transpile_BreakContinueOutsideAnyLoop_WarnsAndKeepsGoing(string src)
    {
        // A bare PowerShell break/continue outside a loop ends the whole pipeline (the client then waits on a
        // dead command); bash warns and returns 0.
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains("only meaningful in a", ps);
        Assert.DoesNotMatch(@"(^|[;{]\s*)(break|continue)\s*($|[;}])", ps);
    }

    [Theory]
    [InlineData("for i in 1 2; do break; done", "break")]
    [InlineData("for i in 1 2; do continue; done", "continue")]
    [InlineData("f() { for i in 1; do break; done; }", "break")]
    public void Transpile_BreakContinueInsideALoopOrFunction_StaysTheKeyword(string src, string keyword)
    {
        var ps = PsEmitter.Transpile(src)!;
        Assert.DoesNotContain("only meaningful", ps);
        Assert.Contains(keyword, ps);
    }

    [Theory]
    [InlineData("for d in ~/src ~/git; do echo $d; done")]
    [InlineData("for d in ~/src; do echo $d; done")]
    public void Transpile_TildeWordsInAForList_AreStringsNotADivision(string src)
    {
        // `$HOME/src,$HOME/git` parsed as a division: the whole script failed with a PowerShell parse error.
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains("\"$HOME/src\"", ps);   // one string, never the bareword $HOME/src (a division in a list)
    }

    [Theory]
    [InlineData("(( x = 1 << 4 )); echo after")]
    [InlineData("for ((i = 1 << 2; i < 6; ++i)); do echo $i; done; echo after")]
    [InlineData("if (( 2 << 1 == 4 )); then echo yes; fi; echo after")]
    public void Transpile_ShiftInsideArithmeticHeader_IsNotAHeredoc(string src)
    {
        // The `<<` used to open a heredoc whose body swallowed every following line (silent truncation).
        var ps = PsEmitter.Transpile(src)!;
        Assert.Contains("after", ps);
    }

    [Fact]
    public void Transpile_ReadonlyPlusEquals_AppendsInsteadOfEmittingAnInvalidAssignment()
    {
        var ps = PsEmitter.Transpile("readonly r+=bar")!;
        Assert.DoesNotContain("$env:r+", ps);
        Assert.Contains("$env:r = $env:r + 'bar'", ps);
    }

    // Oracle: `s=a; declare s+=x` is ax; `n=3; declare -i n+=2` is 5; `u=ab; declare -u u+=cd` is ABCD. REGRESSION: the
    // declaration emitted `$env:s+ = 'x'`, which failed the parse of the whole script.
    [Theory]
    [InlineData("declare s+=x", "$env:s = $env:s + 'x'")]
    [InlineData("typeset s+=x", "$env:s = $env:s + 'x'")]
    [InlineData("declare -x s+=x", "[PsBash.Cmdlets.BashShellState]::MarkAttribute('s', 'x')")]
    [InlineData("declare -i n+=2", "$env:n = [string](Invoke-BashArith 'n+(2)')")]
    [InlineData("declare -u u+=cd", "$env:u = ([string]($env:u + 'cd')).ToUpperInvariant()")]
    [InlineData("declare -r s+=x", "[PsBash.Cmdlets.BashShellState]::MarkReadonly('s')")]
    public void Transpile_DeclarePlusEquals_AppendsToTheValue(string bash, string expected)
    {
        var ps = PsEmitter.Transpile(bash)!;
        Assert.DoesNotContain("s+'", ps);
        Assert.DoesNotContain("$env:s+", ps);
        Assert.DoesNotContain("$env:n+", ps);
        Assert.Contains(expected, ps);
    }

    [Fact]
    public void Transpile_LocalPlusEquals_StartsEmptyThenAppendsWithinTheCall()
    {
        var ps = PsEmitter.Transpile("f() { local s+=a; local s+=b; }")!;
        Assert.Contains("$__psbashLocBase = if ($null -eq $__lsd_s)", ps);
        Assert.Contains("$env:s = $__psbashLocBase + (", ps);
    }

    [Fact]
    public void Transpile_NumberedHeredoc_OpensDescriptorAroundCommandAndKeepsStatus()
    {
        // `cmd 3<<EOF` feeds descriptor 3 (read -u 3), not stdin; the command's status survives the close.
        var ps = PsEmitter.Transpile("read -u 3 x 3<<EOF\nhi\nEOF")!;
        Assert.Contains("Invoke-BashExecFd 3 '<<<' (", ps);
        Assert.Contains("$__psbash_fdSave = Save-BashFd 3; ", ps);         // fd 3 is put back afterwards, not closed
        Assert.Contains("Restore-BashFd $__psbash_fdSave", ps);
        Assert.Contains("$global:LASTEXITCODE = $__psbash_fdRc", ps);   // the one scoped-descriptor form (PsBuild.ScopedDescriptors)
        Assert.DoesNotContain("| Emit-BashLine | Invoke-BashRead", ps);
    }

    [Fact]
    public void Transpile_SubshellCd_RestoresTheDirectoryInTheSharedScopeNotAnEmittedPushPop()
    {
        // REGRESSION, twice over. (1) A bash working directory is BOTH the PowerShell location and
        // [System.Environment]::CurrentDirectory; a wrapper that popped only the PowerShell half left the fused lane
        // reading `sub/data.txt` after `(cd sub)` (LineStreamCatFileParityTests). (2) The restore lived in an emitted
        // Push-Location/Pop-Location around `( … )` only, so `x=$(cd /)` and `f | cat` moved the parent, and every
        // `( : )` paid two location cmdlets (114 ms each under a crowded /tmp on Linux). The working directory is now
        // part of BashShellState's snapshot, which every subshell form shares; the emitter writes no location cmdlet.
        foreach (var src in new[] { "(cd sub)", "x=$(cd sub)", "f() { cd sub; }; f | cat", "(cd sub; exit 7)" })
        {
            var result = PsEmitter.Transpile(src)!;
            Assert.Contains("[PsBash.Cmdlets.BashShellState]::Save(", result);
            Assert.DoesNotContain("Push-Location", result);
            Assert.DoesNotContain("Pop-Location", result);
        }
        Assert.Contains("$global:LASTEXITCODE = 7; return", PsEmitter.Transpile("(cd sub; exit 7)")!);
    }

    [Fact]
    public void Transpile_ColonBuiltin_ExpandsArgumentsAndSucceeds_NoCommandLookup()
    {
        var result = PsEmitter.Transpile(": ${x:=5}")!;
        Assert.DoesNotContain("Invoke-Expression", result);
        Assert.Contains("$global:BashLastArg = if ($__psbash_nv.Count) { [string]$__psbash_nv[-1] }", result); // the last field is also `$_` for the next command
        Assert.Contains("$global:LASTEXITCODE = 0", result);
        Assert.DoesNotMatch(@"(^|;)\s*:\s", result);
    }

    [Fact]
    public void Transpile_ColonAsWhileCondition_IsTrueConstant() =>
        Assert.Contains("while ($true)", PsEmitter.Transpile("while :; do echo a; break; done")!);

    [Fact]
    public void Transpile_TrueWithArguments_IgnoresThemWithStatusZero() =>
        Assert.Contains("$global:LASTEXITCODE = 0", PsEmitter.Transpile("true --help")!);

    [Fact]
    public void Emit_SimpleCommand_EchoHello_Passthrough()
    {
        var cmd = new Command.Simple(
            ImmutableArray.Create(
                MakeWord("echo"),
                MakeWord("hello")),
            ImmutableArray<EnvPair>.Empty,
            ImmutableArray<Redirect>.Empty);

        var result = PsEmitter.Emit(cmd);

        Assert.Equal("Invoke-BashEcho hello", result);
    }

    [Fact]
    public void Emit_SimpleCommand_WithEnvPair_EmitsPsEnvAssignment()
    {
        var cmd = new Command.Simple(
            ImmutableArray.Create(MakeWord("cmd")),
            ImmutableArray.Create(new EnvPair("FOO", MakeWord("bar"))),
            ImmutableArray<Redirect>.Empty);

        var result = PsEmitter.Emit(cmd);

        Assert.Equal("$__saved_FOO = $env:FOO; [PsBash.Cmdlets.BashVariableStore]::TempExport('FOO'); try { $env:FOO = \"bar\"; cmd } finally { [PsBash.Cmdlets.BashVariableStore]::EndTempExport(); $env:FOO = $__saved_FOO; }", result);
    }

    [Fact]
    public void Emit_SimpleCommand_WithNullEnvPairValue_EmitsEmptyString()
    {
        var cmd = new Command.Simple(
            ImmutableArray.Create(MakeWord("cmd")),
            ImmutableArray.Create(new EnvPair("FOO", null)),
            ImmutableArray<Redirect>.Empty);

        var result = PsEmitter.Emit(cmd);

        Assert.Equal("$__saved_FOO = $env:FOO; [PsBash.Cmdlets.BashVariableStore]::TempExport('FOO'); try { $env:FOO = \"\"; cmd } finally { [PsBash.Cmdlets.BashVariableStore]::EndTempExport(); $env:FOO = $__saved_FOO; }", result);
    }

    [Fact]
    public void Emit_SimpleCommand_MultipleWords()
    {
        var cmd = new Command.Simple(
            ImmutableArray.Create(
                MakeWord("ls"),
                MakeWord("-la"),
                MakeWord("/tmp")),
            ImmutableArray<EnvPair>.Empty,
            ImmutableArray<Redirect>.Empty);

        var result = PsEmitter.Emit(cmd);

        Assert.Equal("Invoke-BashLs '-la' /tmp", result);
    }

    [Fact]
    public void Transpile_LsPipeGrep_EmitsMappedPipeline()
    {
        var result = PsEmitter.Transpile("ls | grep foo");

        Assert.Equal("Invoke-BashLs | Invoke-BashGrep foo", result);
    }

    [Fact]
    public void Transpile_CatPipeHeadPipeSort_EmitsMultiStagePipeline()
    {
        var result = PsEmitter.Transpile("cat file | head -n 5 | sort");

        // All-mapped, terminal-bound, plain-`|`, literal-arg pipeline → fused lane
        // with a phase-2b streaming -Stages list + phase-2a scriptblock Fallback.
        Assert.Equal(
            "Invoke-BashFusedPipeline -Stages @(@('cat', 'file'), @('head', '-n', '5'), @('sort')) "
                + "-Fallback { Invoke-BashCat file | Invoke-BashHead '-n' 5 | Invoke-BashSort }",
            result);
    }

    [Fact]
    public void Transpile_ArithExponent_RoutesToInvokeBashArith()
    {
        // $(( )) value context is evaluated by the runtime bash-arithmetic
        // evaluator, not a verbatim PowerShell $( ) subexpression (which
        // mistranslated **, integer /, bitwise, 1/0 comparisons, etc.).
        var result = PsEmitter.Transpile("echo $((2**10))");
        Assert.Equal(PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith '2**10')")), result);
    }

    [Fact]
    public void Transpile_ArithWithVariableAndComparison_RoutesToInvokeBashArith()
    {
        var result = PsEmitter.Transpile("echo $(( n > 5 ? n * 100 : -1 ))");
        Assert.Contains("Invoke-BashArith 'n > 5 ? n * 100 : -1 '", result);
    }

    [Fact]
    public void Transpile_ArithWithPositionalParam_RoutesToInvokeBashArith()
    {
        // Positional parameters ($1..$9) have no representation in the evaluator's
        // bare-identifier model (its lexer reads $1 as the literal 1), so the
        // emitter substitutes the runtime value and still routes the expression
        // through Invoke-BashArith — the same evaluator the non-positional path
        // uses — so bash-correct integer operators apply.
        var result = PsEmitter.Transpile("echo $(($1 + 1))");
        Assert.Equal(
            PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith ('' + $(\"$(if ($null -ne $global:BashPositional) { $global:BashPositional[0] } else { $args[0] })\" -replace '^$','0') + ' + 1'))")),
            result);
    }

    [Fact]
    public void Transpile_ArithPositionalExponent_RoutesToInvokeBashArith()
    {
        // Regression: `$(($1 ** 2))` used to take the legacy verbatim $() path and
        // emit a literal `**`, which is not a PowerShell operator and failed to
        // parse. It must now go through Invoke-BashArith (which implements **) with
        // the positional value substituted in.
        var result = PsEmitter.Transpile("echo $(($1 ** 2))");
        Assert.Equal(
            PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith ('' + $(\"$(if ($null -ne $global:BashPositional) { $global:BashPositional[0] } else { $args[0] })\" -replace '^$','0') + ' ** 2'))")),
            result);
        // The nonexistent-PowerShell-operator `**` must not appear as raw output.
        Assert.DoesNotContain("$($1 ** 2)", result);
    }

    [Fact]
    public void Transpile_ArithCommandSubOperand_RunsCommandBeforeEvaluating()
    {
        // Regression: the typed arithmetic lexer had no `$(` branch, so
        // `$(( $(date +%s) + 60 ))` failed the whole transpile with "invalid
        // arithmetic parameter" — the last real gap in the real-world .sh corpus
        // sweep. bash expands the substitution to text and THEN evaluates, so the
        // command must be spliced in as a value fragment ahead of Invoke-BashArith
        // rather than left in the string the evaluator parses.
        var result = PsEmitter.Transpile("echo $(( $(echo 5) + 60 ))");
        Assert.Equal(PsBuild.DiscardLineScope(ArithEcho(
            "$(Invoke-BashArith ('' + "
            + "$((@(Invoke-BashEcho 5 | ConvertTo-BashCapture) -join [string][char]10).Trim())"
            + " + ' + 60 '))")), // left-trimmed only (bash: `2 + 1/0 : division by 0 (error token is "0 ")`)
            result);
        // The evaluator must never receive the un-expanded substitution text.
        Assert.DoesNotContain("Invoke-BashArith '$(", result);
    }

    [Fact]
    public void Transpile_ArithBacktickCommandSubOperand_RunsCommandBeforeEvaluating()
    {
        var result = PsEmitter.Transpile("echo $(( `echo 7` - 1 ))");
        Assert.Contains("Invoke-BashEcho 7 | ConvertTo-BashCapture", result);
        Assert.Contains("+ ' - 1 '", result);
    }

    [Fact]
    public void Transpile_ArithNestedArithSub_StaysOnTheLiteralEvaluatorPath()
    {
        // `$((…))` inside arithmetic is a NESTED arithmetic expansion, not a subshell command substitution: it must NOT
        // be shelled out. It is a word of its own, evaluated first and pasted into the outer expression as text (bash:
        // `x$((1))` is the name x1; `1 + $((08))` fails as `08: ...` and drops the line). ArithmeticWordGuardTests.
        var result = PsEmitter.Transpile("echo $(( $((2+3)) * 4 ))");
        Assert.Equal(PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith ('' + $(Invoke-BashArith '2+3') + ' * 4 '))")), result);
    }

    [Fact]
    public void Transpile_ArithCommandSubWithParenInString_DoesNotEndAtTheQuotedParen()
    {
        // The span scan is quote-aware: a `)` inside a quoted argument must not be
        // taken as the substitution's closing paren (which would tear the command
        // in half and emit unparseable PowerShell).
        var result = PsEmitter.Transpile("echo $(( $(grep -c \"a)b\" f.txt) + 1 ))");
        Assert.Contains("Invoke-BashGrep '-c' \"a)b\" f.txt", result);
        Assert.Contains("+ ' + 1 '", result); // the text keeps its trailing space: bash's error token is "1 "
    }

    [Fact]
    public void Transpile_ArithParamCount_RoutesToInvokeBashArith()
    {
        // $# (parameter count) is likewise substituted with its runtime value.
        var result = PsEmitter.Transpile("echo $(($# * 2))");
        Assert.Equal(
            PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith ('' + $(\"$(if ($null -ne $global:BashPositional) { $global:BashPositional.Count } else { $args.Count })\" -replace '^$','0') + ' * 2'))")),
            result);
    }

    [Fact]
    public void Transpile_ArithUnsetPositionalNonAdditiveOp_DefaultsToZeroNotMalformed()
    {
        // Regression (reviewer finding): an unset positional must default to "0",
        // not an empty fragment. Without the ZeroDefault wrapper, `$(($1 * 2))`
        // with no args reassembled to the malformed string " * 2" and the
        // evaluator threw instead of yielding bash's 0. The `-replace '^$','0'`
        // guard turns an empty ($null / out-of-range) substitution into "0".
        var result = PsEmitter.Transpile("echo $(($1 * 2))");
        Assert.Equal(
            PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith ('' + $(\"$(if ($null -ne $global:BashPositional) { $global:BashPositional[0] } else { $args[0] })\" -replace '^$','0') + ' * 2'))")),
            result);
        // The empty-default guard is present so an unset positional never yields a
        // leading-operator (malformed) arithmetic string.
        Assert.Contains("-replace '^$','0'", result);
    }

    [Fact]
    public void Transpile_PipeAmpersand_EmitsStderrMerge()
    {
        var result = PsEmitter.Transpile("cmd |& other");

        Assert.Equal("Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -MergeErrors | ConvertTo-BashNativeStdin 'other' | Invoke-BashNative -PipedInput -- other", result);
    }

    [Fact]
    public void Transpile_AmpGreat_RedirectsBothStreams()
    {
        // `&>file` = redirect stdout AND stderr → PowerShell `>file 2>&1`.
        // Previously `&` lexed as background, dropping the stderr redirect.
        var result = PsEmitter.Transpile("cmd &> out.log");

        Assert.Equal("Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -Path out.log", result);
    }

    [Fact]
    public void Transpile_AmpDGreat_AppendsBothStreams()
    {
        var result = PsEmitter.Transpile("cmd &>> out.log");

        Assert.Equal("Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -Path out.log -Append", result);
    }

    [Fact]
    public void Transpile_AmpGreatDevNull_MapsToNullSink()
    {
        // The most common real-world `&>` use: discard all output. The
        // /dev/null -> $null target transform must still apply.
        var result = PsEmitter.Transpile("cmd &> /dev/null");

        Assert.Equal("cmd >$null 2>&1", result);
    }

    [Fact]
    public void Transpile_NegatedCommand_EmitsExitCodeNegation()
    {
        var result = PsEmitter.Transpile("! grep -q pattern file");

        // Negation checks $global:LASTEXITCODE (bash exit code) not PowerShell's $?.
        // This ensures grep's no-match (exit 1) is correctly negated to 0.
        Assert.Equal(
            "Invoke-BashGrep '-q' pattern file; $global:LASTEXITCODE = if ($global:LASTEXITCODE -eq 0) { 1 } else { 0 }",
            result);
    }

    [Fact]
    public void Transpile_BacktickNested_UnescapesInnerBackticks()
    {
        // `echo \`date\`` — bash un-escapes \` to ` inside the outer backticks,
        // yielding a nested command substitution. Without un-escaping the inner
        // backticks stayed literal and the nested `date` sub was not recognized.
        var result = PsEmitter.Transpile(@"echo `echo \`date\``");
        Assert.Contains("Invoke-BashDate", result);
    }

    [Fact]
    public void Transpile_EscapedQuoteInsideDoubleQuotes_BacktickEscapesForPowerShell()
    {
        // bash: echo "a\"b" -> literal a"b (oracle-verified).
        //
        // This used to be emitted as `" inside a PowerShell DOUBLE-quoted string. That
        // is valid on its own but does not survive nesting: inside `X="$( … )"` the
        // OUTER string scanner consumes the backtick escape, ending the inner string
        // early ("The string is missing the terminator") and failing the whole file.
        // A word with no expansion is a known literal, so it is emitted as a
        // SINGLE-quoted PowerShell string, where " and ` are both ordinary characters.
        var result = PsEmitter.Transpile("echo \"a\\\"b\"");
        Assert.Contains("'a\"b'", result);
        Assert.DoesNotContain("\"a\"b\"", result);
    }

    [Fact]
    public void Transpile_EscapedQuoteInsideCommandSubInsideString_EmitsNoNestedEscape()
    {
        // The shape the single-quoting exists for: a quoted literal nested two levels
        // deep. The emitted inner literal must carry NO backtick escape, since the
        // enclosing "$( … )" string would consume it ("The string is missing the
        // terminator"). The parse-level guard lives in
        // PsBash.Host.Tests WrapperParseabilityTests (that project has PowerShell).
        var result = PsEmitter.Transpile("X=\"$(echo \"q\\\"r\")\"");

        Assert.Contains("'q\"r'", result);
        Assert.DoesNotContain("`\"", result);
    }

    [Fact]
    public void Transpile_FindOrOperator_QuotesDashOToSurvivePowerShellBinder()
    {
        // bash find's infix `-o` (OR) prefix-collides with -OutVariable/-OutBuffer.
        // The emitter quotes it so it reaches Invoke-BashFind's Arguments in place
        // (a switch decoy on the cmdlet would resolve the crash but lose position).
        var result = PsEmitter.Transpile("find . -name a -o -name b");
        Assert.Equal("Invoke-BashFind . '-name' a '-o' '-name' b", result);
    }

    [Fact]
    public void Transpile_FindAndOperator_QuotesDashAToAvoidArgumentsParamCollision()
    {
        // find's `-a` (AND) prefix-matches the cmdlet's own -Arguments parameter,
        // which would bind it as named and swallow the next token. Quote it too.
        var result = PsEmitter.Transpile("find . -type f -a -name x");
        Assert.Equal("Invoke-BashFind . '-type' f '-a' '-name' x", result);
    }

    // find is on OrderedArgCommands: the whole expression (operators, grouping, the -exec argv and its
    // terminator) reaches Invoke-BashFind verbatim and in order; no per-flag force-quote set is involved.
    [Theory]
    [InlineData("find . -name a -o -name b", "Invoke-BashFind . '-name' a '-o' '-name' b")]
    [InlineData("find . \\( -name a -o -name b \\) -print", "Invoke-BashFind . `( '-name' a '-o' '-name' b `) '-print'")]
    [InlineData("find . ! -type d -a -name x", "Invoke-BashFind . ! '-type' d '-a' '-name' x")]
    [InlineData("find -H . -maxdepth 2 -print0", "Invoke-BashFind '-H' . '-maxdepth' 2 '-print0'")]
    [InlineData("find . -name '*.c' -exec grep -il -e foo {} +", "Invoke-BashFind . '-name' '*.c' '-exec' grep '-il' '-e' foo \"{}\" +")]
    public void Transpile_FindExpression_ReachesTheCmdletVerbatimAndInOrder(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_BangAfterCommandWord_KeptAsLiteralArgument()
    {
        // bash `!` is the negation reserved word only at pipeline start. A `!`
        // after the command word is a literal operand (find . ! -name x). The
        // parser used to break the command at `!`, dropping `! -name x`.
        var result = PsEmitter.Transpile("find . ! -name x");
        Assert.Equal("Invoke-BashFind . ! '-name' x", result);
    }

    // bash: `echo !!` (no history expansion: -c, or a script) prints `!!`; the lexer gives two adjacent `!`
    // tokens, which were two words (`! !`).
    [Theory]
    [InlineData("echo !!", "Invoke-BashEcho !!")]
    [InlineData("echo x !!y", "Invoke-BashEcho x !!y")]
    [InlineData("echo ! !", "Invoke-BashEcho ! !")]
    public void Transpile_AdjacentBangs_AreOneWord(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_LeadingBang_StillNegatesPipeline()
    {
        // The fix must not disturb real pipeline negation: a LEADING `!` is still
        // consumed by ParsePipeline as negation, not treated as an argument.
        var result = PsEmitter.Transpile("! grep -q pattern file");
        Assert.Contains("LASTEXITCODE", result); // negation bridges exit code
    }

    [Fact]
    public void Transpile_FindDashOInOtherCommands_NotQuoted()
    {
        // The force-quote is scoped to find; grep -o stays bare (grep declares its
        // own O decoy parameter, so the bare token binds correctly there).
        var result = PsEmitter.Transpile("grep -o foo file");
        Assert.DoesNotContain("\"-o\"", result);
    }

    [Fact]
    public void Transpile_EscapedBacktickInsideDoubleQuotes_DoublesBacktickForPowerShell()
    {
        // bash: echo "a\`b" -> literal a`b (oracle-verified). Same reasoning as the
        // escaped-quote case above: a pure-literal word emits as a SINGLE-quoted
        // PowerShell string, where a backtick is an ordinary character and no escape
        // can be swallowed by an enclosing string.
        var result = PsEmitter.Transpile("echo \"a\\`b\"");
        Assert.Contains("'a`b'", result);
    }

    [Fact]
    public void Transpile_PlainDoubleQuotedLiteral_KeepsDoubleQuotes()
    {
        // Guard the narrow claim: UN-NESTED, only a literal that would need an escape
        // switches to single quotes; the ordinary shape keeps its readable form.
        Assert.Contains("\"plain text\"", PsEmitter.Transpile("echo \"plain text\""));
    }

    [Theory]
    // `$(<file)` is bash's read-a-file shorthand: an input redirect with NO command,
    // whose value is the file's contents. The usual `Invoke-BashCat f | <cmd>` shape left
    // a dangling `|` when <cmd> was empty ("An empty pipe element is not allowed"),
    // failing the parse of the entire file. With no command, the redirect IS the
    // command. Oracle-verified: `x=$(<f)` equals `x=$(cat f)`.
    [InlineData("x=$(<f.txt)", "Invoke-BashCat f.txt |")]
    [InlineData("x=$(< f.txt)", "Invoke-BashCat f.txt |")]
    public void Transpile_ReadFileShorthand_EmitsNoDanglingPipe(
        string bash, string notExpected)
    {
        var result = PsEmitter.Transpile(bash);

        Assert.Contains("Invoke-BashCat f.txt", result);
        Assert.DoesNotContain("|  |", result);
        Assert.DoesNotContain(notExpected + " |", result);
    }

    [Fact]
    public void Transpile_InputRedirectWithCommand_StillPipes()
    {
        // Guard the narrow claim: a redirect that DOES have a command still pipes. The file is the
        // command's stdin BYTE STREAM, so a mapped consumer is fed exact records by Invoke-BashCat.
        Assert.Contains("Invoke-BashCat f.txt -RawStdinBytes | Invoke-BashWc '-l'",
            PsEmitter.Transpile("wc -l < f.txt"));
    }

    [Fact]
    public void Transpile_NestedEmptyDoubleQuotedString_EmitsSingleQuotedEmpty()
    {
        // `X="$(cmd || echo "")"` — an inner `""` used to close the OUTER string ("The string
        // is missing the terminator", stop-hook.sh). The value is now a bare $( ) with no
        // outer string at all, so the inner empty literal cannot terminate anything.
        var result = PsEmitter.Transpile("X=\"$(echo \"\")\"");

        Assert.StartsWith("$env:X = $((@(Invoke-BashEcho ", result);
        Assert.DoesNotContain("= \"$(", result);
    }

    [Fact]
    public void Transpile_DoubleQuotedWithExpansion_KeepsDoubleQuotes()
    {
        // A word carrying an expansion must stay interpolating.
        Assert.Contains("\"has $env:V var\"", PsEmitter.Transpile("echo \"has $V var\""));
    }

    [Fact]
    public void Transpile_AssignmentTildeAfterColon_ExpandsBothTildes()
    {
        // bash expands ~ at the start of an assignment value AND after each
        // unquoted ':' — PATH=~/bin:~/x -> $HOME/bin:$HOME/x.
        var result = PsEmitter.Transpile("PATH=~/bin:~/x")!;
        var homeCount = System.Text.RegularExpressions.Regex.Matches(result, @"\$HOME").Count;
        Assert.True(homeCount >= 2, $"expected >= 2 $HOME, got {homeCount}: {result}");
    }

    [Theory]
    // SplitOnUnquotedColon (which finds the PATH-style `:` boundaries of an
    // assignment value) scanned a double-quoted region by looking for the next `"`.
    // A nested command substitution has its OWN quotes, so the region ended at the
    // INNER quote and the colon after it looked unquoted — the value was split
    // there, tearing `:b f)` out of the command and leaving a mangled pattern.
    // The value is a bare $( ) (no outer string), so inner literals keep their plain
    // double-quoted form. Either way the colon must survive un-split.
    [InlineData("X=\"$(grep \"a:b\" f)\"", "Invoke-BashGrep \"a:b\" f")]
    [InlineData("X=\"$(echo \"p\" | grep \"a:b\")\"", "Invoke-BashGrep \"a:b\"")]
    [InlineData("X=\"$(grep \"^$v:\" f)\"", "\"^${env:v}:\" f")]
    public void Transpile_AssignmentWithNestedQuotedColonInCommandSub_NotSplit(
        string bash, string expectedFragment)
    {
        Assert.Contains(expectedFragment, PsEmitter.Transpile(bash));
    }

    [Theory]
    // PowerShell reads `$field:` as a provider-qualified path, so a variable
    // followed by ':' inside a double-quoted string must be braced. The guard
    // existed for `$field:` but NOT for the equally common braced bash form
    // `${field}:` — a suffix-less ${name} emits the same bare `$name`, so one
    // `grep "^${field}:"` broke the parse of the whole file.
    [InlineData("for f in a; do grep \"^${f}:\" x; done", "\"^${env:f}:\"")]
    [InlineData("for f in a; do grep \"^$f:\" x; done", "\"^${env:f}:\"")]
    [InlineData("grep \"^${nl}:\" x", "\"^${env:nl}:\"")]
    public void Transpile_VarFollowedByColonInDoubleQuotes_IsBraced(
        string bash, string expected)
    {
        Assert.Contains(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_BracedVarWithSuffix_KeepsItsOwnEmission()
    {
        // Guard the narrow claim: only a SUFFIX-LESS ${name} takes the bracing
        // path; an operator form still routes through EmitBracedVar.
        var result = PsEmitter.Transpile("echo \"${v:-d}:\"");

        // The `:-` operator form emits the empty-or-unset ternary, not a bare
        // `${v}` bracing.
        Assert.Contains("$env:v ? $env:v :", result);
    }

    [Fact]
    public void Transpile_AssignmentPathColons_StillSplitForTildeExpansion()
    {
        // Guard the narrow claim: a genuinely unquoted PATH-style colon still
        // separates segments, so each `~` expands.
        var result = PsEmitter.Transpile("PATH=~/bin:~/x")!;
        var homeCount = System.Text.RegularExpressions.Regex.Matches(result, @"\$HOME").Count;

        Assert.True(homeCount >= 2, $"expected >= 2 $HOME, got {homeCount}: {result}");
    }

    [Fact]
    public void Transpile_NonAssignmentColonTilde_NotExpanded()
    {
        // `echo a:~b` is NOT an assignment; the tilde after ':' stays literal.
        var result = PsEmitter.Transpile("echo a:~b");
        Assert.DoesNotContain("$HOME", result);
        Assert.Contains("a:~b", result);
    }

    [Fact]
    public void Transpile_AssignmentQuotedColon_NotSplitNoTilde()
    {
        // A quoted ':' is not a split point — no spurious expansion.
        var result = PsEmitter.Transpile("x=\"a:b\"");
        Assert.Contains("a:b", result);
        Assert.DoesNotContain("$HOME", result);
    }

    [Fact]
    public void Transpile_TildePlus_MapsToPwd()
    {
        // ~+ -> $PWD (was emitted as the literal ~+): the env value, the shell form C:/x (docs/specs/paths.md).
        // The word itself is what bash keeps when PWD is unset, so it stands behind `??` and nowhere else.
        var result = PsEmitter.Transpile("echo ~+");
        Assert.Contains("$($env:PWD ?? '~+')", result);
        Assert.DoesNotContain("~+", result.Replace("?? '~+'", ""));
    }

    [Fact]
    public void Transpile_PwdVar_ReadsTheEnvValue()
    {
        // bash $PWD is the value cd and the launcher write, in the shell form C:/x (docs/specs/paths.md) — not
        // PowerShell's automatic $PWD, a native PathInfo (`${PWD##*/}` found no '/' and returned the whole path).
        Assert.Contains("$env:PWD", PsEmitter.Transpile("echo $PWD"));
        Assert.DoesNotContain("$PWD", PsEmitter.Transpile("echo \"$PWD/x\""));
        Assert.DoesNotContain("$PWD", PsEmitter.Transpile("[[ $PWD == */x ]]"));
    }

    [Fact]
    public void Transpile_CdTildeSlash_JoinsTheHomeWithForwardSlash()
    {
        // $HOME holds C:/Users/x: `cd ~/src` must not build the mixed C:/Users/x\src.
        var result = PsEmitter.Transpile("cd ~/src")!;
        Assert.Contains("$HOME/src", result);
        Assert.DoesNotContain("\\src", result);
    }

    [Fact]
    public void Transpile_TildeMinus_MapsToOldPwd()
    {
        var result = PsEmitter.Transpile("echo ~-");
        // bash leaves the text when OLDPWD is unset: `~-/x` must not become `/x`.
        Assert.Contains("$($env:OLDPWD ?? '~-')", result);
    }

    [Fact]
    public void Transpile_TildeSlash_StillHome()
    {
        // Regression guard: plain ~/path is unchanged ($HOME ...).
        var result = PsEmitter.Transpile("echo ~/bin");
        Assert.Contains("$HOME", result);
        Assert.DoesNotContain("PWD", result);
    }

    [Fact]
    public void Transpile_TildeUser_KeptLiteral()
    {
        // ~user has no PowerShell equivalent; kept literal (degrade), not a bogus var.
        var result = PsEmitter.Transpile("echo ~alice");
        Assert.Contains("~alice", result);
    }

    [Fact]
    public void Transpile_NamePrefixIndirection_Star_ExpandsNames()
    {
        // ${!FOO*} = names of variables starting with FOO (NOT $FOO.Keys).
        var result = PsEmitter.Transpile("echo ${!FOO*}");

        Assert.Contains("Get-ChildItem env:", result);
        Assert.Contains("-clike 'FOO*'", result);
        Assert.Contains("Get-Variable -Name 'FOO*'", result);
        Assert.DoesNotContain(".Keys", result);
    }

    [Fact]
    public void Transpile_NamePrefixIndirection_At_ExpandsNames()
    {
        var result = PsEmitter.Transpile("echo ${!FOO@}");

        Assert.Contains("Get-ChildItem env:", result);
        Assert.Contains("-clike 'FOO*'", result);
        Assert.Contains("Get-Variable -Name 'FOO*'", result);
    }

    [Fact]
    public void Transpile_ArrayKeysIndirection_Unaffected()
    {
        // Regression guard: ${!arr[@]} (keys) must still map to $arr.Keys, NOT
        // the name-prefix expansion.
        var result = PsEmitter.Transpile("echo ${!arr[@]}");

        Assert.Contains(".Keys", result);
        Assert.DoesNotContain("Get-ChildItem", result);
    }

    // bash: `cmd {fd}>file` opens a descriptor of its own (10 up), stores its number in fd and leaves it open after
    // the command; cmd's stdout is not redirected. It degraded to a plain `>file` (oils redirect "Parsing of
    // x={myvar} and related cases": `echo + {myvar}>/dev/stdout` left myvar unchanged). The command runs only when the
    // descriptor opened (bash: `cmd {fd}</nofile` never runs cmd).
    [Theory]
    [InlineData("cmd {fd}>out.txt", ". { Invoke-BashExecFd -Variable 'fd' -Operator '>' -Target out.txt; if ($global:LASTEXITCODE -eq 0) { cmd; $global:__BashRedirectFailed = $false } else { $global:__BashRedirectFailed = $true } }")]
    [InlineData("cmd a {v}<in.txt >o", ". { Invoke-BashExecFd -Variable 'v' -Operator '<' -Target in.txt; if ($global:LASTEXITCODE -eq 0) { Invoke-BashNative -ExactOutput -- cmd a | Invoke-BashRedirect -Path o } else { $global:__BashRedirectFailed = $true } }")]
    public void Transpile_NamedFdRedirect_OnASimpleCommand_OpensADescriptor(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    // bash: exec {fd}>f allocates a descriptor from 10 up and stores it in fd. It used to emit `Invoke-BashExecFd 1 '>' f`,
    // which sent the rest of the script's stdout to f.
    [Theory]
    [InlineData("exec {fd}>out1", "Invoke-BashExecFd -Variable 'fd' -Operator '>' -Target out1")]
    [InlineData("exec {fd}>&-", "Invoke-BashExecFd -Variable 'fd' -Operator '>&' -Target -")]
    public void Transpile_ExecNamedFd_AllocatesIntoTheVariable(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    // `>&$fd` / `<&$fd`: a number is a descriptor, decided when the word expands. Before, `>&$fd` wrote a FILE named
    // after the number and `<&$fd` emitted `0<&$(…)`, a PowerShell parse error.
    [Theory]
    [InlineData("echo hi >&$fd", "Write-BashFd ([int]$__psbFd)")]
    [InlineData("echo hi >&\"$fd\"", "Write-BashFd ([int]$__psbFd)")]
    [InlineData("read -r line <&$fd", "Read-BashFd ([int]$__psbFd) | ")]
    public void Transpile_RedirectToVariableFd_ChoosesTheDescriptorAtRunTime(string bash, string expected)
    {
        var ps = PsEmitter.Transpile(bash)!;
        Assert.Contains(expected, ps);
        Assert.DoesNotContain("<&$", ps);
        Assert.DoesNotContain("Invoke-BashRedirect -Path $(", ps.Substring(0, ps.IndexOf("} else {", StringComparison.Ordinal)));
    }

    // `cmd <&6`: stdin is descriptor 6, not the pipe or the scope's queue. Both were piped INTO `Read-BashFd 6` as well, which
    // takes no pipeline input: "The input object cannot be bound" (`echo x | cat <&6`, `{ exec 6<&0; cat <&6; }` fed).
    [Theory]
    [InlineData("echo up | cat <&6")]
    [InlineData("printf 'a\\n' | { read l; cat <&6; }")]
    public void Transpile_InputFromADescriptor_IsTheCommandsOwnStdin_NeverFedThePipe(string bash)
    {
        var ps = PsEmitter.Transpile(bash)!;
        Assert.Contains("Read-BashFd 6 | Invoke-BashCat", ps);
        Assert.DoesNotMatch(@"\|\s*Read-BashFd", ps);
    }
    [Fact]
    public void Transpile_BraceGroup_StillWorks_NotNamedFd()
    {
        // Regression: a real brace group is unaffected by the named-fd lexer rule.
        var result = PsEmitter.Transpile("{ echo hi; }");
        Assert.Contains("Invoke-BashEcho hi", result);
    }

    [Fact]
    public void Transpile_CloseStdout_FailsTheWrites()
    {
        // `>&-` closes stdout: bash's `echo hi >&-` fails its write ("echo: write error: Bad file descriptor", status 1).
        // It was discarded to $null (status 0). Previously emitted invalid `1>&-`.
        var result = PsEmitter.Transpile("cmd >&-");
        Assert.Equal("cmd | Invoke-BashFdRoute -Out 'close' -Name 'cmd'", result);
    }

    [Fact]
    public void Transpile_CloseFd2_DiscardsFdToNull()
    {
        var result = PsEmitter.Transpile("cmd 2>&-");
        Assert.Equal("cmd 2>$null", result);
    }

    [Fact]
    public void Transpile_StderrToStdoutMerge_Unaffected()
    {
        // Regression guard: the normal merge form `2>&1` (target "1", not "-")
        // must NOT be treated as a close.
        var result = PsEmitter.Transpile("cmd 2>&1");
        Assert.Equal("Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -MergeErrors", result);
    }

    [Fact]
    public void Transpile_GreatAndFileTarget_RedirectsBothStreamsToFile()
    {
        // `cmd >&file` is a bash synonym for `&>file`: stdout AND stderr to the FILE.
        // `1>&file` is invalid PowerShell (>& takes a stream number), so emit `&>` form.
        var result = PsEmitter.Transpile("cmd >&out.txt");
        Assert.Equal("Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -Path out.txt", result);
    }

    [Fact]
    public void Transpile_GreatAndUserFdTarget_WritesToTheDescriptor()
    {
        // This previously asserted `cmd 1>&3`, on the assumption that a numeric
        // target is a genuine fd-merge worth keeping. But `1>&3` is NOT valid
        // PowerShell — its `>&` operator accepts only `n>&1` with n != 1, so the
        // emitted file failed to parse ENTIRELY ("Missing file specification after
        // redirection operator"). Found in dotnet-install.sh and the Visual Studio
        // prereq scripts, which use the `exec 3>&1` + `>&3` logging idiom.
        //
        // The user fds ARE modelled now (docs/specs/shell-fds-and-bash-source.md): `exec 3>&1` /
        // `exec 3>file` open the descriptor and `cmd >&3` pipes the command into it, which is valid
        // PowerShell however the descriptor was opened. It is applied in order with the other redirections (the fd model).
        var result = PsEmitter.Transpile("cmd >&3");
        Assert.Equal("Invoke-BashNative -ExactOutput -- cmd | Invoke-BashFdRoute -Out '3' | Invoke-BashRedirect -OpenPlan 'd3'", result);
    }

    [Fact]
    public void Transpile_ExecRedirectsOnly_OpensDescriptors()
    {
        Assert.Equal("Invoke-BashExecFd 7 '<' f.txt", PsEmitter.Transpile("exec 7< f.txt"));
        Assert.Equal("Invoke-BashExecFd 3 '>&' 1", PsEmitter.Transpile("exec 3>&1"));
        Assert.Equal("Invoke-BashExecFd 3 '>&' -", PsEmitter.Transpile("exec 3>&-"));
    }

    // `exec >&2; echo x`: the shell's own stdout moves for every later command. It emitted
    // `$global:LASTEXITCODE = 0 | Write-BashHostStderr` (a stray "0" on stderr) and echo still wrote to stdout.
    [Theory]
    [InlineData("exec >&2; echo x", ". { Invoke-BashEcho x } | Write-BashHostStderr")]
    [InlineData("FOO=bar exec 1>&2; echo x", ". { Invoke-BashEcho x } | Write-BashHostStderr")]
    [InlineData("exec >o.txt; echo x; echo y", ". { Invoke-BashEcho x; Invoke-BashEcho y } | Invoke-BashRedirect -Path o.txt")]
    public void Transpile_ExecOfAStandardDescriptor_RedirectsTheRestOfTheList(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    // Nothing after it (an interactive line), a numbered descriptor, or a close: the descriptor path as before.
    [Theory]
    [InlineData("exec >&2", "Invoke-BashExecFd 1 '>&' 2")]
    [InlineData("exec 3>&1 1>/dev/null; echo x", "Invoke-BashExecFd 3 '>&' 1; Invoke-BashExecFd 1 '>' /dev/null; Invoke-BashEcho x")]
    [InlineData("exec >&-; echo x", "Invoke-BashExecFd 1 '>&' -; Invoke-BashEcho x")]
    public void Transpile_ExecNotFollowedOrNotStandard_KeepsTheDescriptorPath(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_ExecWithCommand_RunsItThenExits()
    {
        var result = PsEmitter.Transpile("exec echo hi");
        Assert.Equal("Invoke-BashEcho hi; exit $global:LASTEXITCODE", result);
    }

    [Fact]
    public void Transpile_GreatAndUserFdFromStderr_RoutesStderrToTheDescriptor()
    {
        // It degraded to a comment and stderr stayed on the terminal (`cmd 2>&3` after `exec 3>log`): the descriptor
        // table's fd 3 now receives the command's error records.
        var result = PsEmitter.Transpile("cmd 2>&3");
        Assert.Equal("Invoke-BashNative -ExactOutput -- cmd 2>&1 | Invoke-BashFdRoute -Err '3' | Invoke-BashRedirect -OpenPlan 'd3'", result);
    }

    [Fact]
    public void Transpile_SupportedFdMergeIntoStdout_Kept()
    {
        // `n>&1` (n != 1) IS valid PowerShell and must keep the real merge.
        Assert.Equal("Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -MergeErrors", PsEmitter.Transpile("cmd 2>&1"));
    }

    [Fact]
    public void Transpile_CloseStdin_DegradesToComment()
    {
        // `<&-` closes stdin — no PowerShell equivalent; documented no-op comment
        // instead of the invalid `0<&-`.
        var result = PsEmitter.Transpile("cmd <&-");
        Assert.Contains("<#", result);
        Assert.Contains("<&-", result);
        Assert.DoesNotContain("0<&-", result);
    }

    [Fact]
    public void Transpile_LocaleQuoting_DropsDollar_SameAsDoubleQuote()
    {
        // $"..." = locale translation; with no catalog it is identical to a plain
        // double-quoted string. Bash strips the $; ps-bash must not emit a stray $.
        var localized = PsEmitter.Transpile("echo $\"hello world\"");
        var plain = PsEmitter.Transpile("echo \"hello world\"");

        Assert.Equal(plain, localized);
        Assert.DoesNotContain("$\"", localized);
    }

    [Fact]
    public void Transpile_LocaleQuoting_WithVariable_ExpandsLikeDoubleQuote()
    {
        // $"...$x..." still expands $x (double-quote semantics), just no leading $.
        var localized = PsEmitter.Transpile("echo $\"hi $USER\"");
        var plain = PsEmitter.Transpile("echo \"hi $USER\"");

        Assert.Equal(plain, localized);
    }

    [Fact]
    public void Transpile_LocaleTranslationQuote_MatchesDoubleQuotedInterpolationAndEscaping()
    {
        var localized = PsEmitter.Transpile("echo $\"say \\\"hi\\\" to $USER; cost \\$5; slash \\\\\"");
        var plain = PsEmitter.Transpile("echo \"say \\\"hi\\\" to $USER; cost \\$5; slash \\\\\"");

        Assert.Equal(plain, localized);
        Assert.Contains("say `\"hi`\"", localized);
        Assert.Contains("$env:USER", localized);
        Assert.Contains("cost `$5", localized);
    }

    [Fact]
    public void Transpile_DoubleNegation_IsIdentity_NoNegationSuffix()
    {
        // `! ! cmd` = double negation = identity. The command must run unwrapped
        // (no exit-code negation), and must NOT be dropped. Previously the second
        // `!` was a stray Bang that produced an empty command.
        var result = PsEmitter.Transpile("! ! grep -q pattern file");

        Assert.Equal("Invoke-BashGrep '-q' pattern file", result);
    }

    [Fact]
    public void Transpile_DoubleNegatedPipeline_IsIdentity()
    {
        // `! ! cmd1 | cmd2` — double negation applies to the whole pipeline =
        // identity. No exit-code negation suffix; pipeline runs as-is. The
        // non-mapped pipe target carries the shared native-stdin conversion.
        var result = PsEmitter.Transpile("! ! cmd1 | cmd2");

        Assert.Equal("Invoke-BashNative -ExactOutput -- cmd1 | ConvertTo-BashNativeStdin 'cmd2' | Invoke-BashNative -PipedInput -- cmd2", result);
    }

    [Fact]
    public void Transpile_TripleNegation_NegatesOnce()
    {
        var result = PsEmitter.Transpile("! ! ! grep -q pattern file");

        Assert.Equal(
            "Invoke-BashGrep '-q' pattern file; $global:LASTEXITCODE = if ($global:LASTEXITCODE -eq 0) { 1 } else { 0 }",
            result);
    }

    [Fact]
    public void Transpile_NegatedPipeline_EmitsExitCodeNegation()
    {
        var result = PsEmitter.Transpile("! cmd1 | cmd2");

        // Negation checks $global:LASTEXITCODE (bash exit code) not PowerShell's $?.
        Assert.Equal(
            "Invoke-BashNative -ExactOutput -- cmd1 | ConvertTo-BashNativeStdin 'cmd2' | Invoke-BashNative -PipedInput -- cmd2; $global:LASTEXITCODE = if ($global:LASTEXITCODE -eq 0) { 1 } else { 0 }",
            result);
    }

    [Fact]
    public void Transpile_EchoPipeWcL_EmitsMeasureObject()
    {
        var result = PsEmitter.Transpile("echo hello | wc -l");

        Assert.Equal("Invoke-BashEcho hello | Invoke-BashWc '-l'", result);
    }

    [Fact]
    public void Transpile_TeeDoubleDash_QuotesDoubleDashSoBinderDoesNotEatIt()
    {
        // The PS binder swallows a bare `--`, so tee could not tell `-zz` (after `--`) from an option.
        var result = PsEmitter.Transpile("echo x | tee -- -zz");

        Assert.Matches(@"Invoke-BashTee ['""]--['""] ", result);
    }

    // ── OrderedArgCommands: every dash-leading literal reaches Arguments as a quoted string ──

    [Fact]
    public void OrderedArgCommands_IsExactlyTheMigratedSet()
    {
        // Batch 1 of the shared ordered parser. Adding a command here also means adding it to
        // CommonParameterCollisionGuardTests.EmitterForceQuoted (Cmdlets.Tests) — that map is
        // how the guard knows the emitter, not a decoy, protects the colliding letters.
        Assert.Equal(new[] { "awk", "base64", "bash", "cat", "chmod", "column", "comm", "command", "compgen", "complete", "compopt", "cp", "cut", "declare", "diff", "du", "echo", "env", "expand", "file", "find", "flock", "fold", "getopts", "grep", "gzip", "hash", "head", "help", "history", "hostname", "id", "join", "jq", "kill", "ln", "ls", "mapfile", "md5sum", "mkdir", "mv", "nl", "od", "paste", "ping", "printf", "readlink", "realpath", "rg", "rm", "rmdir", "sed", "seq", "sh", "sha1sum", "sha256sum", "shopt", "shuf", "sort", "source", "split", "stat", "strings", "tac", "tail", "tar", "tee", "test", "time", "timeout", "times", "touch", "traceroute", "tree", "type", "ulimit", "umask", "uname", "unexpand", "uniq", "unset", "wc", "xargs" }, PsEmitter.OrderedArgCommands.OrderBy(x => x).ToArray());
    }

    // `bash` is on OrderedArgCommands: the script's own args (`bash s.sh -v -e -c x`) and the
    // args after `-c CMD NAME` are positional parameters in bash, so none may become a
    // PowerShell parameter token (`-c` is a declared parameter of Invoke-BashBash).
    [Theory]
    [InlineData("awk -v a=1 -v b=2 'BEGIN{print a+b}'", "Invoke-BashAwk '-v' a=1 '-v' b=2 'BEGIN{print a+b}'")]
    [InlineData("awk -F: -va=1 '{print $1}' f", "Invoke-BashAwk '-F:' '-va=1' '{print $1}' f")]
    [InlineData("awk -- '{print}' f", "Invoke-BashAwk '--' '{print}' f")]
    [InlineData("gawk -F: '{print $1}' f", "Invoke-BashAwk '-F:' '{print $1}' f")]
    public void Transpile_AwkFlags_AreSingleQuotedSoRepeatedDashVReachesTheCmdlet(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    // Every bash write to PATH is followed by the runtime fix-up that turns `:` separators into `;` on Windows
    // (`PATH=_tmp:$PATH` was one entry `_tmp:C:\…`, hiding both directories from command lookup).
    [Theory]
    [InlineData("PATH=_tmp:$PATH")]
    [InlineData("export PATH=\"/x/bin:$PATH\"")]
    [InlineData("PATH+=:z")]
    [InlineData("PATH=a:b true")]
    [InlineData("declare PATH=q:$PATH")]
    public void Transpile_PathAssignment_NormalizesTheSeparators(string bash)
        => Assert.Contains(PsBuild.NormalizePathVariable, PsEmitter.Transpile(bash));

    [Theory]
    [InlineData("MYPATH=a:b")]
    [InlineData("PATHS=a:b true")]
    [InlineData("echo $PATH")]
    // A bare `export PATH` / `local PATH` assigns nothing: bash leaves the value byte-for-byte (an inherited PATH
    // not in `;` form was rewritten, so `old=$PATH; export PATH; [ "$old" = "$PATH" ]` failed).
    [InlineData("export PATH")]
    [InlineData("f() { local PATH; }")]
    public void Transpile_OtherVariables_AreNotPathNormalized(string bash)
        => Assert.DoesNotContain("NormalizePathVariable", PsEmitter.Transpile(bash));

    // grep is on OrderedArgCommands: -e/-E/-i/-ve bundles, -A/-C/-NUM, -f FILE and `--` all reach
    // Arguments verbatim and in order (repeated -e used to need the psm1 proxy to rescue it).
    [Theory]
    [InlineData("grep -e a -e b f", "Invoke-BashGrep '-e' a '-e' b f")]
    [InlineData("grep -ie A f", "Invoke-BashGrep '-ie' A f")]
    [InlineData("grep -E -v 'a|b' f", "Invoke-BashGrep '-E' '-v' 'a|b' f")]
    [InlineData("grep -A2 -C 3 -5 x f", "Invoke-BashGrep '-A2' '-C' 3 '-5' x f")]
    [InlineData("grep -ftemplate.txt f", "Invoke-BashGrep '-ftemplate.txt' f")]
    [InlineData("grep -- -x f", "Invoke-BashGrep '--' '-x' f")]
    [InlineData("grep --color=auto --include='*.c' -r x .", "Invoke-BashGrep '--color=auto' '--include=*.c' '-r' x .")]
    public void Transpile_GrepFlags_AreSingleQuotedAndReachTheCmdletInOrder(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    // sed is on OrderedArgCommands too: repeated -e, -ne/-nE bundles, -i.bak, -s/-z and `--` arrive
    // verbatim; the script text itself is never a flag.
    [Theory]
    [InlineData("sed -e 's/a/b/' -e 's/c/d/' f", "Invoke-BashSed '-e' 's/a/b/' '-e' 's/c/d/' f")]
    [InlineData("sed -ne 2p f", "Invoke-BashSed '-ne' 2p f")]
    [InlineData("sed -nE 's/(a)/\\1/p' f", "Invoke-BashSed '-nE' 's/(a)/\\1/p' f")]
    [InlineData("sed -i.bak s/a/b/ f", "Invoke-BashSed '-i.bak' s/a/b/ f")]
    [InlineData("sed -s -n '$p' a b", "Invoke-BashSed '-s' '-n' '$p' a b")]
    [InlineData("sed -z 's/\\n/,/g' f", "Invoke-BashSed '-z' 's/\\n/,/g' f")]
    [InlineData("sed -n -- 2p f", "Invoke-BashSed '-n' '--' 2p f")]
    [InlineData("sed --in-place=.b --expression=p f", "Invoke-BashSed '--in-place=.b' '--expression=p' f")]
    public void Transpile_SedFlags_AreSingleQuotedAndReachTheCmdletInOrder(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    [Theory]
    [InlineData("bash s.sh -v -e -c x", "Invoke-BashBash s.sh '-v' '-e' '-c' x")]
    [InlineData("bash -c 'echo hi' zero -d", "Invoke-BashBash '-c' 'echo hi' zero '-d'")]
    [InlineData("bash -c 'echo \"$0\"' zero -Verbose", "Invoke-BashBash '-c' 'echo \"$0\"' zero '-Verbose'")]
    public void Transpile_BashScriptArgs_AreSingleQuotedPositionals(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    [Theory]
    [InlineData("cp -rfv a b", "Invoke-BashCp '-rfv' a b")]
    [InlineData("cp -i -p -d a b", "Invoke-BashCp '-i' '-p' '-d' a b")]
    [InlineData("cp --no-clobber a b", "Invoke-BashCp '--no-clobber' a b")]
    [InlineData("cp -- -a b", "Invoke-BashCp '--' '-a' b")]
    [InlineData("mv -fv a b", "Invoke-BashMv '-fv' a b")]
    [InlineData("mv -n a -v b", "Invoke-BashMv '-n' a '-v' b")]
    [InlineData("mv --backup=numbered a b", "Invoke-BashMv '--backup=numbered' a b")]
    [InlineData("mv - a", "Invoke-BashMv '-' a")]
    [InlineData("rm -rf a", "Invoke-BashRm '-rf' a")]
    [InlineData("rm -i -I -d a", "Invoke-BashRm '-i' '-I' '-d' a")]
    [InlineData("rm -- -rf", "Invoke-BashRm '--' '-rf'")]
    [InlineData("rm a -v", "Invoke-BashRm a '-v'")]
    [InlineData("mkdir -pv a/b", "Invoke-BashMkdir '-pv' a/b")]
    [InlineData("mkdir -p -m 755 d", "Invoke-BashMkdir '-p' '-m' 755 d")]
    [InlineData("mkdir -- -d", "Invoke-BashMkdir '--' '-d'")]
    [InlineData("mkdir --parents d", "Invoke-BashMkdir '--parents' d")]
    [InlineData("touch -am f", "Invoke-BashTouch '-am' f")]
    [InlineData("touch -d 2020-01-01 f", "Invoke-BashTouch '-d' 2020-01-01 f")]
    [InlineData("touch -t 202401011200 f", "Invoke-BashTouch '-t' 202401011200 f")]
    [InlineData("touch -r ref f -c", "Invoke-BashTouch '-r' ref f '-c'")]
    [InlineData("touch -- -a", "Invoke-BashTouch '--' '-a'")]
    [InlineData("touch --date=\"2020-01-01 10:00\" f", "Invoke-BashTouch '--date=2020-01-01 10:00' f")]
    [InlineData("ln -sfn a b", "Invoke-BashLn '-sfn' a b")]
    [InlineData("ln -s -T a b", "Invoke-BashLn '-s' '-T' a b")]
    [InlineData("ln -- -a b", "Invoke-BashLn '--' '-a' b")]
    [InlineData("ln -s a -f b", "Invoke-BashLn '-s' a '-f' b")]
    [InlineData("ln -i -d -P a b", "Invoke-BashLn '-i' '-d' '-P' a b")]
    [InlineData("rmdir -pv a/b", "Invoke-BashRmdir '-pv' a/b")]
    [InlineData("rmdir -- -d", "Invoke-BashRmdir '--' '-d'")]
    [InlineData("rmdir --ignore-fail-on-non-empty d", "Invoke-BashRmdir '--ignore-fail-on-non-empty' d")]
    [InlineData("rm --preserve-root=all a", "Invoke-BashRm '--preserve-root=all' a")]
    [InlineData("head -n 5 f", "Invoke-BashHead '-n' 5 f")]
    [InlineData("head -qn2 f", "Invoke-BashHead '-qn2' f")]
    [InlineData("head -5 f", "Invoke-BashHead '-5' f")]
    [InlineData("head -c 1K f", "Invoke-BashHead '-c' 1K f")]
    [InlineData("head --lines=3 f", "Invoke-BashHead '--lines=3' f")]
    [InlineData("head -- -n", "Invoke-BashHead '--' '-n'")]
    // batch 3b rows
    [InlineData("fold -w 5 f", "Invoke-BashFold '-w' 5 f")]
    [InlineData("fold -sw5 f", "Invoke-BashFold '-sw5' f")]
    [InlineData("fold -s -w 10 -- -f", "Invoke-BashFold '-s' '-w' 10 '--' '-f'")]
    [InlineData("expand -t 4,8 f", "Invoke-BashExpand '-t' '4,8' f")]
    [InlineData("expand -t4,8 f", "Invoke-BashExpand '-t4,8' f")]
    [InlineData("expand -i --tabs=3 f", "Invoke-BashExpand '-i' '--tabs=3' f")]
    [InlineData("unexpand -a -t 4 f", "Invoke-BashUnexpand '-a' '-t' 4 f")]
    [InlineData("unexpand -t 2,/4 f", "Invoke-BashUnexpand '-t' '2,/4' f")]
    [InlineData("paste -d, a b", "Invoke-BashPaste '-d,' a b")]
    [InlineData("paste -sd, f", "Invoke-BashPaste '-sd,' f")]
    [InlineData("paste -d ',;' a b", "Invoke-BashPaste '-d' ',;' a b")]
    [InlineData("paste -d '\\n' a b", "Invoke-BashPaste '-d' '\\n' a b")]
    [InlineData("paste - - f", "Invoke-BashPaste '-' '-' f")]
    [InlineData("join -t, -1 2 a b", "Invoke-BashJoin '-t,' '-1' 2 a b")]
    [InlineData("join -a1 -v 2 -i a b", "Invoke-BashJoin '-a1' '-v' 2 '-i' a b")]
    [InlineData("comm -12 a b", "Invoke-BashComm '-12' a b")]
    [InlineData("comm --output-delimiter=, a b", "Invoke-BashComm '--output-delimiter=,' a b")]
    [InlineData("split -l 2 -d f p", "Invoke-BashSplit '-l' 2 '-d' f p")]
    [InlineData("split -b1K -a 3 f", "Invoke-BashSplit '-b1K' '-a' 3 f")]
    [InlineData("strings -n 6 f", "Invoke-BashStrings '-n' 6 f")]
    [InlineData("strings -a -e S f", "Invoke-BashStrings '-a' '-e' S f")]
    [InlineData("base64 -w0 f", "Invoke-BashBase64 '-w0' f")]
    [InlineData("base64 -d", "Invoke-BashBase64 '-d'")]
    [InlineData("base64 -di -w 0", "Invoke-BashBase64 '-di' '-w' 0")]
    [InlineData("head -v -z f", "Invoke-BashHead '-v' '-z' f")]
    [InlineData("tail -n 5 f", "Invoke-BashTail '-n' 5 f")]
    [InlineData("tail -n +3 f", "Invoke-BashTail '-n' +3 f")]
    [InlineData("tail -qn2 f", "Invoke-BashTail '-qn2' f")]
    [InlineData("tail -c 1K f", "Invoke-BashTail '-c' 1K f")]
    [InlineData("tail --follow=name f", "Invoke-BashTail '--follow=name' f")]
    [InlineData("tail -F -- -n", "Invoke-BashTail '-F' '--' '-n'")]
    [InlineData("wc -l f", "Invoke-BashWc '-l' f")]
    [InlineData("wc -lwc f", "Invoke-BashWc '-lwc' f")]
    [InlineData("wc --max-line-length f", "Invoke-BashWc '--max-line-length' f")]
    [InlineData("wc -w -- -c", "Invoke-BashWc '-w' '--' '-c'")]
    [InlineData("cat -n f", "Invoke-BashCat '-n' f")]
    [InlineData("cat -nET f", "Invoke-BashCat '-nET' f")]
    [InlineData("cat --squeeze-blank f", "Invoke-BashCat '--squeeze-blank' f")]
    [InlineData("cat -e -v -A f", "Invoke-BashCat '-e' '-v' '-A' f")]
    [InlineData("cat - f -n", "Invoke-BashCat '-' f '-n'")]
    [InlineData("cat -- -n", "Invoke-BashCat '--' '-n'")]
    [InlineData("tac -s x f", "Invoke-BashTac '-s' x f")]
    [InlineData("tac -sx f", "Invoke-BashTac '-sx' f")]
    [InlineData("tac --separator=, f", "Invoke-BashTac '--separator=,' f")]
    [InlineData("nl -ba f", "Invoke-BashNl '-ba' f")]
    [InlineData("nl -w 3 -v 5 -i 2 f", "Invoke-BashNl '-w' 3 '-v' 5 '-i' 2 f")]
    [InlineData("nl -s: -nrz f", "Invoke-BashNl '-s:' '-nrz' f")]
    [InlineData("nl --number-width=3 f", "Invoke-BashNl '--number-width=3' f")]
    [InlineData("uniq -c f", "Invoke-BashUniq '-c' f")]
    [InlineData("uniq -D f", "Invoke-BashUniq '-D' f")]
    [InlineData("uniq -f 1 -s 2 -w 3 f", "Invoke-BashUniq '-f' 1 '-s' 2 '-w' 3 f")]
    [InlineData("uniq --all-repeated=prepend f", "Invoke-BashUniq '--all-repeated=prepend' f")]
    [InlineData("uniq -cdi -- -z", "Invoke-BashUniq '-cdi' '--' '-z'")]
    [InlineData("command -v ls", "Invoke-BashCommand '-v' ls")]
    [InlineData("command -pv ls", "Invoke-BashCommand '-pv' ls")]
    [InlineData("command ls -d .", "Invoke-BashCommand ls '-d' .")]
    [InlineData("command -p echo -e x", "Invoke-BashCommand '-p' echo '-e' x")]
    [InlineData("command grep -i x f", "Invoke-BashCommand grep '-i' x f")]
    [InlineData("command -- ls -d", "Invoke-BashCommand '--' ls '-d'")]
    // batch 5: du tree column gzip tar md5sum sha1sum sha256sum
    [InlineData("du -sh -d 1 .", "Invoke-BashDu '-sh' '-d' 1 .")]
    [InlineData("du -P -c d", "Invoke-BashDu '-P' '-c' d")]
    [InlineData("tree -L 2 -I '*.o' -a dir", "Invoke-BashTree '-L' 2 '-I' '*.o' '-a' dir")]
    [InlineData("tree -d -C dir", "Invoke-BashTree '-d' '-C' dir")]
    [InlineData("column -t -s: -o ' | ' f", "Invoke-BashColumn '-t' '-s:' '-o' ' | ' f")]
    [InlineData("column -e -d -V", "Invoke-BashColumn '-e' '-d' '-V'")]
    [InlineData("gzip -dc -9 f.gz", "Invoke-BashGzip '-dc' '-9' f.gz")]
    [InlineData("gzip -S .z -- -x", "Invoke-BashGzip '-S' .z '--' '-x'")]
    [InlineData("tar -xf a.tar -C out", "Invoke-BashTar '-xf' a.tar '-C' out")]
    [InlineData("tar -cvf a.tar -c d", "Invoke-BashTar '-cvf' a.tar '-c' d")]
    [InlineData("tar czf a.tgz d", "Invoke-BashTar czf a.tgz d")]
    [InlineData("tar --exclude=x --strip-components=1 -xf a.tar", "Invoke-BashTar '--exclude=x' '--strip-components=1' '-xf' a.tar")]
    [InlineData("md5sum -c -w sums", "Invoke-BashMd5sum '-c' '-w' sums")]
    [InlineData("sha256sum --tag -z f", "Invoke-BashSha256sum '--tag' '-z' f")]
    [InlineData("sha1sum -b -- -c", "Invoke-BashSha1sum '-b' '--' '-c'")]
    public void Transpile_OrderedArgCommand_QuotesEveryDashLiteral(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    [Theory]
    [InlineData("echo a | tee -a -i -p f", "Invoke-BashEcho a | Invoke-BashTee '-a' '-i' '-p' f")]
    [InlineData("echo a | tee --append -- -zz", "Invoke-BashEcho a | Invoke-BashTee '--append' '--' '-zz'")]
    public void Transpile_TeeFlags_AreAllQuoted(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_OrderedArgCommand_QuotedAndMixedDashWordsBecomeOneSingleQuotedLiteral()
    {
        Assert.Equal("Invoke-BashCp '-r' a b", PsEmitter.Transpile("cp \"-r\" a b"));
        Assert.Equal("Invoke-BashCp '--target=a b' x", PsEmitter.Transpile("cp --target=\"a b\" x"));
        // an embedded single quote is doubled by PsBuild.SingleQuote, not corrupted
        Assert.Equal("Invoke-BashCp '-a''b' x y", PsEmitter.Transpile("cp \"-a'b\" x y"));
    }

    [Fact]
    public void Transpile_OrderedArgCommand_LeavesNonDashWordsAndOtherCommandsAlone()
    {
        Assert.Equal("Invoke-BashCp a/b c-d", PsEmitter.Transpile("cp a/b c-d"));
        // diff is not opted in: `-u` stays a bare flag
        Assert.Contains("Invoke-BashDiff '-u' ", PsEmitter.Transpile("diff -u a b"));
    }

    [Fact]
    public void Transpile_OrderedArgCommand_UnquotedVariableStillSplatsAndFlagsStayQuoted()
    {
        // RC-7 word-splitting path (EmitCommandWithSplatArgs) shares the same arg renderer.
        var result = PsEmitter.Transpile("cp -r $f dst")!;
        Assert.Contains("'-r'", result);
        Assert.Contains("@__bashsplat0", result);
        Assert.DoesNotContain(" -r ", result);
    }

    [Fact]
    public void Transpile_PsPipeBrowse_EmitsBrowseMappedCommand()
    {
        var result = PsEmitter.Transpile("ps | browse");

        Assert.Equal("Invoke-BashPs | Invoke-BashBrowse", result);
    }

    [Fact]
    public void Transpile_CatPipeLess_EmitsShellPagerCommand()
    {
        var result = PsEmitter.Transpile("cat file | less");

        Assert.Equal("Invoke-BashCat file | Invoke-BashLess", result);
    }

    [Fact]
    public void Transpile_LessFile_EmitsShellPagerCommand()
    {
        var result = PsEmitter.Transpile("less file");

        Assert.Equal("Invoke-BashLess file", result);
    }

    [Fact]
    public void Transpile_CatPipeMore_EmitsModulePagerCommand()
    {
        var result = PsEmitter.Transpile("cat file | more");

        Assert.Equal("Invoke-BashCat file | Invoke-BashMore", result);
    }

    [Fact]
    public void Transpile_MoreFile_EmitsModulePagerCommand()
    {
        var result = PsEmitter.Transpile("more file");

        Assert.Equal("Invoke-BashMore file", result);
    }

    [Fact]
    public void Emit_AndOrList_EmitsPassthrough()
    {
        var andOr = new Command.AndOrList(
            ImmutableArray.Create<Command>(
                new Command.Simple(
                    ImmutableArray.Create(MakeWord("cmd1")),
                    ImmutableArray<EnvPair>.Empty,
                    ImmutableArray<Redirect>.Empty),
                new Command.Simple(
                    ImmutableArray.Create(MakeWord("cmd2")),
                    ImmutableArray<EnvPair>.Empty,
                    ImmutableArray<Redirect>.Empty)),
            ImmutableArray.Create("&&"));

        var result = PsEmitter.Emit(andOr);

        Assert.Equal("cmd1; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) && cmd2", result);
    }

    [Fact]
    public void Emit_CommandList_SingleCommand_EmitsCommand()
    {
        var list = new Command.CommandList(
            ImmutableArray.Create<Command>(
                new Command.Simple(
                    ImmutableArray.Create(MakeWord("echo")),
                    ImmutableArray<EnvPair>.Empty,
                    ImmutableArray<Redirect>.Empty)));

        var result = PsEmitter.Emit(list);

        Assert.Equal("Invoke-BashEcho", result);
    }

    [Fact]
    public void Emit_ShAssignment_EmitsEnvAssignment()
    {
        var assignment = new Command.ShAssignment(
            ImmutableArray.Create(
                new Assignment("x", AssignOp.Equal, MakeWord("1"))));

        var result = PsEmitter.Emit(assignment);

        Assert.Equal("$env:x = \"1\"; $global:LASTEXITCODE = 0", result);
    }

    [Fact]
    public void Transpile_ExportFooBar_EmitsEnvAssignment()
    {
        var result = PsEmitter.Transpile("export FOO=bar");

        Assert.Equal("$global:LASTEXITCODE = 0; $env:FOO = \"bar\"; [PsBash.Cmdlets.BashVariableStore]::Export('FOO')", result);
    }

    [Fact]
    public void Transpile_ExportFooQuotedValue_EmitsEnvAssignment()
    {
        var result = PsEmitter.Transpile("export FOO=\"hello world\"");

        Assert.Equal("$global:LASTEXITCODE = 0; $env:FOO = \"hello world\"; [PsBash.Cmdlets.BashVariableStore]::Export('FOO')", result);
    }

    [Fact]
    public void Transpile_BareAssignment_EmitsEnvAssignment()
    {
        var result = PsEmitter.Transpile("FOO=bar");

        Assert.Equal("$env:FOO = \"bar\"; $global:LASTEXITCODE = 0", result);
    }

    [Fact]
    public void Transpile_EmptyAssignment_EmitsEmptyStringAssignment()
    {
        var result = PsEmitter.Transpile("FOO=");

        Assert.Equal("$env:FOO = \"\"; $global:LASTEXITCODE = 0", result);
    }

    [Fact]
    public void Transpile_AssignmentWithCommand_EmitsEnvPrefix()
    {
        var result = PsEmitter.Transpile("FOO=bar baz");

        Assert.Equal("$__saved_FOO = $env:FOO; [PsBash.Cmdlets.BashVariableStore]::TempExport('FOO'); try { $env:FOO = \"bar\"; baz } finally { [PsBash.Cmdlets.BashVariableStore]::EndTempExport(); $env:FOO = $__saved_FOO; }", result);
    }

    [Fact]
    public void Transpile_EmptyAssignmentWithCommand_EmitsEmptyEnvPrefix()
    {
        var result = PsEmitter.Transpile("FOO= baz");

        Assert.Equal("$__saved_FOO = $env:FOO; [PsBash.Cmdlets.BashVariableStore]::TempExport('FOO'); try { $env:FOO = \"\"; baz } finally { [PsBash.Cmdlets.BashVariableStore]::EndTempExport(); $env:FOO = $__saved_FOO; }", result);
    }

    [Fact]
    public void Transpile_MultipleAssignmentsWithCommand_EmitsEnvPairs()
    {
        var result = PsEmitter.Transpile("FOO=1 BAR=2 cmd");

        Assert.Equal("$__saved_FOO = $env:FOO; $__saved_BAR = $env:BAR; [PsBash.Cmdlets.BashVariableStore]::TempExport('FOO', 'BAR'); try { $env:FOO = \"1\"; $env:BAR = \"2\"; cmd } finally { [PsBash.Cmdlets.BashVariableStore]::EndTempExport(); $env:FOO = $__saved_FOO; $env:BAR = $__saved_BAR; }", result);
    }

    [Fact]
    public void Transpile_ExportPathWithExpansion_EmitsCorrectExpansion()
    {
        var result = PsEmitter.Transpile("export PATH=\"$PATH:/new\"");

        Assert.Equal("$global:LASTEXITCODE = 0; $env:PATH = \"${env:PATH}:/new\"; [PsBash.Cmdlets.BashRuntime]::NormalizePathVariable(); [PsBash.Cmdlets.BashVariableStore]::Export('PATH')", result);
    }

    [Fact]
    public void Transpile_ExportPathAdjacentDoubleQuotedSegments_ProducesSingleOuterQuote()
    {
        // export PATH="C:\\prefix":"$PATH"  — two DoubleQuoted parts joined by a Literal(":")
        // Bug: EmitWord emitted "prefix":"$env:PATH", then EmitAssignmentValue wrapped it in
        // another "...", producing ""prefix":"$env:PATH"" — invalid PowerShell.
        var result = PsEmitter.Transpile("export PATH=\"/a/b\":\"$PATH\"");

        Assert.Equal("$global:LASTEXITCODE = 0; $env:PATH = \"/a/b:$env:PATH\"; [PsBash.Cmdlets.BashRuntime]::NormalizePathVariable(); [PsBash.Cmdlets.BashVariableStore]::Export('PATH')", result);
    }

    [Fact]
    public void Transpile_EchoHello_ReturnsPassthrough()
    {
        var result = PsEmitter.Transpile("echo hello");

        Assert.Equal("Invoke-BashEcho hello", result);
    }

    [Fact]
    public void Transpile_EmptyInput_ReturnsNull()
    {
        var result = PsEmitter.Transpile("");

        Assert.Null(result);
    }

    [Fact]
    public void Transpile_WhitespaceOnly_ReturnsNull()
    {
        var result = PsEmitter.Transpile("   \t  ");

        Assert.Null(result);
    }

    [Fact]
    public void Transpile_SingleWord_ReturnsPassthrough()
    {
        var result = PsEmitter.Transpile("ls");

        Assert.Equal("Invoke-BashLs", result);
    }

    [Fact]
    public void Transpile_MultipleWords_ReturnsPassthrough()
    {
        var result = PsEmitter.Transpile("git commit -m \"message\"");

        Assert.Equal("git commit -m \"message\"", result);
    }

    [Fact]
    public void Transpile_DoubleQuotedExecutable_PrefixesWithCallOperator()
    {
        var result = PsEmitter.Transpile("\"C:/Users/andyb/.bun/bin/bun.exe\" -e 'console.log(\"hello\")'");

        Assert.Equal("\u0026 \"C:/Users/andyb/.bun/bin/bun.exe\" -e 'console.log(\"hello\")'", result);
    }

    [Fact]
    public void Transpile_SingleQuotedExecutable_PrefixesWithCallOperator()
    {
        var result = PsEmitter.Transpile("'/usr/local/bin/node' -e 'console.log(1)'");

        Assert.Equal("\u0026 '/usr/local/bin/node' -e 'console.log(1)'", result);
    }

    [Fact]
    public void Emit_SimpleCommand_MultipleEnvPairs()
    {
        var cmd = new Command.Simple(
            ImmutableArray.Create(MakeWord("cmd")),
            ImmutableArray.Create(
                new EnvPair("FOO", MakeWord("bar")),
                new EnvPair("BAZ", MakeWord("qux"))),
            ImmutableArray<Redirect>.Empty);

        var result = PsEmitter.Emit(cmd);

        Assert.Equal("$__saved_FOO = $env:FOO; $__saved_BAZ = $env:BAZ; [PsBash.Cmdlets.BashVariableStore]::TempExport('FOO', 'BAZ'); try { $env:FOO = \"bar\"; $env:BAZ = \"qux\"; cmd } finally { [PsBash.Cmdlets.BashVariableStore]::EndTempExport(); $env:FOO = $__saved_FOO; $env:BAZ = $__saved_BAZ; }", result);
    }

    [Fact]
    public void Transpile_SingleQuoted_PassthroughInSingleQuotes()
    {
        var result = PsEmitter.Transpile("echo 'hello world'");

        Assert.Equal("Invoke-BashEcho 'hello world'", result);
    }

    [Fact]
    public void Transpile_DoubleQuotedWithVar_EmitsEnvVar()
    {
        var result = PsEmitter.Transpile("echo \"hello $USER\"");

        Assert.Equal("Invoke-BashEcho \"hello $env:USER\"", result);
    }

    [Fact]
    public void Transpile_BackslashEscape_EmitsBactickEscape()
    {
        var result = PsEmitter.Transpile("echo hello\\ world");

        Assert.Equal("Invoke-BashEcho 'hello world'", result);
    }

    [Fact]
    public void Transpile_DoubleQuotedWithApostrophe_Preserved()
    {
        var result = PsEmitter.Transpile("echo \"it's fine\"");

        Assert.Equal("Invoke-BashEcho \"it's fine\"", result);
    }

    [Fact]
    public void Transpile_SingleQuotedWithDoubleQuotes_Preserved()
    {
        var result = PsEmitter.Transpile("echo 'say \"hi\"'");

        Assert.Equal("Invoke-BashEcho 'say \"hi\"'", result);
    }

    [Fact]
    public void Emit_SimpleVarSub_PsBuiltin_SkipsEnvPrefix()
    {
        var cmd = new Command.Simple(
            ImmutableArray.Create(
                MakeWord("echo"),
                new CompoundWord(ImmutableArray.Create<WordPart>(new WordPart.SimpleVarSub("null")))),
            ImmutableArray<EnvPair>.Empty,
            ImmutableArray<Redirect>.Empty);

        var result = PsEmitter.Emit(cmd);

        Assert.Equal("Invoke-BashEcho $null", result);
    }

    [Fact]
    public void Emit_EscapedLiteral_EmitsBactick()
    {
        var cmd = new Command.Simple(
            ImmutableArray.Create(
                MakeWord("echo"),
                new CompoundWord(ImmutableArray.Create<WordPart>(
                    new WordPart.Literal("hello"),
                    new WordPart.EscapedLiteral(" "),
                    new WordPart.Literal("world")))),
            ImmutableArray<EnvPair>.Empty,
            ImmutableArray<Redirect>.Empty);

        var result = PsEmitter.Emit(cmd);

        Assert.Equal("Invoke-BashEcho 'hello world'", result);
    }

    [Fact]
    public void Transpile_OutputRedirectToFile_EmitsBashRedirect()
    {
        var result = PsEmitter.Transpile("cmd > file");

        Assert.Equal("Invoke-BashNative -ExactOutput -- cmd | Invoke-BashRedirect -Path file", result);
    }

    [Fact]
    public void Transpile_AppendRedirectToFile_EmitsBashRedirectAppend()
    {
        var result = PsEmitter.Transpile("cmd >> file");

        Assert.Equal("Invoke-BashNative -ExactOutput -- cmd | Invoke-BashRedirect -Path file -Append", result);
    }

    [Fact]
    public void Transpile_StderrToDevNull_EmitsNullTarget()
    {
        var result = PsEmitter.Transpile("cmd 2> /dev/null");

        Assert.Equal("cmd 2>$null", result);
    }

    [Fact]
    public void Transpile_OutputToDevNullWithStderrMerge_EmitsBoth()
    {
        var result = PsEmitter.Transpile("cmd > /dev/null 2>&1");

        Assert.Equal("cmd >$null 2>&1", result);
    }

    [Fact]
    public void Transpile_InputRedirect_NativeConsumer_FeedsExactBytes()
    {
        var result = PsEmitter.Transpile("cmd < input.txt");

        // Exact records (no CRLF/BOM rewrite, invalid bytes kept), handed to the program as the bytes bash would
        // write — not as text, which PowerShell's native binder ends with `\r\n` per record.
        Assert.Contains("Invoke-BashCat input.txt -RawStdinBytes | ConvertTo-BashNativeStdin 'cmd' | Invoke-BashNative -PipedInput -- cmd", result);
    }

    [Fact]
    public void Transpile_StderrToStdout_Passthrough()
    {
        var result = PsEmitter.Transpile("cmd 2>&1");

        Assert.Equal("Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -MergeErrors", result);
    }

    [Fact]
    public void Transpile_IoNumber3_OpensTheDescriptor()
    {
        var result = PsEmitter.Transpile("cmd 3> file");

        Assert.StartsWith("& { $__psbash_fdSave = Save-BashFd 3; Invoke-BashExecFd 3 '>' file; $__psbash_fdOk = $global:LASTEXITCODE -eq 0; try { if ($__psbash_fdOk) { cmd; $global:__BashRedirectFailed = $false }", result);
    }

    [Fact]
    public void Transpile_RedirectToTmpPath_TransformsTempEnv()
    {
        var result = PsEmitter.Transpile("cmd > /tmp/out.log");

        Assert.Equal("Invoke-BashNative -ExactOutput -- cmd | Invoke-BashRedirect -Path \"$([PsBash.Cmdlets.BashRuntime]::TmpDir() ?? (Stop-BashWithoutTmp))/out.log\"", result);
    }

    [Fact]
    public void Transpile_MkdirAndCd_Passthrough()
    {
        var result = PsEmitter.Transpile("mkdir dir && cd dir");

        Assert.StartsWith("Invoke-BashMkdir dir; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) && $($__psbash_cd_target = 'dir'", result);
        Assert.Contains("$global:__PsBashCwd = $__psbash_cd_resolved", result);
        Assert.Contains("[PsBash.Cmdlets.BashRuntime]::EnterDirectory($__psbash_cd_resolved, $ExecutionContext.SessionState)", result);
        Assert.Contains("$env:PWD = [PsBash.Cmdlets.BashRuntime]::ToShellPath([string]($__psbash_cd_resolved))", result);
    }

    [Fact]
    public void Transpile_TestOrEcho_Passthrough()
    {
        var result = PsEmitter.Transpile("test -f file || echo missing");

        Assert.Equal("Invoke-BashTest '-f' file; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) || Invoke-BashEcho missing", result);
    }

    [Fact]
    public void Transpile_ThreeCommandAndOrList_CorrectPrecedence()
    {
        var result = PsEmitter.Transpile("cmd1 && cmd2 || cmd3");

        Assert.Equal("cmd1; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) && cmd2; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) || cmd3", result);
    }

    [Fact]
    public void Emit_AndOrList_OrIf_EmitsPassthrough()
    {
        var andOr = new Command.AndOrList(
            ImmutableArray.Create<Command>(
                new Command.Simple(
                    ImmutableArray.Create(MakeWord("test"), MakeWord("-f"), MakeWord("file")),
                    ImmutableArray<EnvPair>.Empty,
                    ImmutableArray<Redirect>.Empty),
                new Command.Simple(
                    ImmutableArray.Create(MakeWord("echo"), MakeWord("missing")),
                    ImmutableArray<EnvPair>.Empty,
                    ImmutableArray<Redirect>.Empty)),
            ImmutableArray.Create("||"));

        var result = PsEmitter.Emit(andOr);

        Assert.Equal("Invoke-BashTest '-f' file; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) || Invoke-BashEcho missing", result);
    }

    [Fact]
    public void Transpile_EchoHome_PsBuiltinPassthrough()
    {
        var result = PsEmitter.Transpile("echo $HOME");

        Assert.Equal("Invoke-BashEcho $HOME", result);
    }

    [Fact]
    public void Transpile_EchoFoo_EmitsEnvVar()
    {
        // RC-7: a bare unquoted ordinary ($env:-backed) variable operand is
        // word-split and elided-when-empty via a splat temp. This matches real
        // bash — see Differential_UnquotedVar_WordSplitsOnSpaces and
        // Differential_EmptyVar_UnquotedIsOmitted, the oracle for this shape.
        var result = PsEmitter.Transpile("echo $FOO");

        Assert.Equal(
            "& { $__bashsplat0 = " + PsBuild.WordSplitArray("$env:FOO") + "; " +
            "Invoke-BashEcho @__bashsplat0 }",
            result);
    }

    [Fact]
    public void Transpile_BracedVar_EmitsEnvVar()
    {
        // RC-7: a suffix-less braced ordinary variable is an unquoted variable
        // operand — word-split + elide-when-empty splat, same as $FOO. Oracle:
        // Differential_UnquotedVar_WordSplitsOnSpaces.
        var result = PsEmitter.Transpile("echo ${PATH}");

        Assert.Equal(
            "& { $__bashsplat0 = " + PsBuild.WordSplitArray("$env:PATH") + "; " +
            "Invoke-BashEcho @__bashsplat0 }",
            result);
    }

    /// <summary>An unquoted default/alternative expansion is word-split: its value goes through ConvertTo-BashWords (empty elides, spaces split).</summary>
    private static string SplitEcho(string expr)
        => "& { $__bashsplat0 = " + PsBuild.WordSplitArray("(" + expr + ")") + "; Invoke-BashEcho @__bashsplat0 }";

    /// <summary>`echo $((…))`: an arithmetic result is split on IFS like any unquoted expansion (IFS=1: `$((11+0))` is two
    /// empty fields), through the cheap number path.</summary>
    private static string ArithEcho(string arith)
        => "& { $__bashsplat0 = " + PsBuild.NumberFieldsArray(arith) + "; Invoke-BashEcho @__bashsplat0 }";

    [Fact]
    public void Transpile_BracedVarWithDefault_EmitsEmptyOrUnsetTest()
    {
        var result = PsEmitter.Transpile("echo ${VAR:-fallback}");

        // The `:` forms act when the variable is unset OR EMPTY. This asserted
        // `??`, which only tests $null, so `x=; echo ${x:-d}` printed NOTHING
        // instead of `d` — the most common parameter expansion in shell, silently
        // wrong. The ternary is exactly bash's test ("" and $null falsy, "0" truthy).
        Assert.Equal(SplitEcho("($env:VAR ? $env:VAR : \"fallback\")"), result);
    }

    [Fact]
    public void Transpile_SpecialVarQuestionMark_EmitsLastExitCode()
    {
        // $? emits $global:LASTEXITCODE so negated-pipeline results are visible across scopes.
        var result = PsEmitter.Transpile("echo $?");

        Assert.Equal("Invoke-BashEcho $global:LASTEXITCODE", result);
    }

    [Fact]
    public void Transpile_BracedVarLength_EmitsLength()
    {
        // Unquoted, the length is word-split like any expansion (IFS=5 makes 5 a separator).
        var result = PsEmitter.Transpile("echo ${#VAR}");

        Assert.Contains("ConvertTo-BashWords", result);
        Assert.Contains("[PsBash.Cmdlets.BashLocale]::Length($env:VAR)", result);
        Assert.DoesNotContain("ConvertTo-BashWords", PsEmitter.Transpile("echo \"${#VAR}\""));
    }

    [Fact]
    public void Transpile_SpecialVarAt_EmitsArgs()
    {
        var result = PsEmitter.Transpile("echo $@");

        Assert.Contains("$__psbash_wp = @(4, (@(", result);
    }

    [Fact]
    public void Transpile_SpecialVarHash_EmitsArgsCount()
    {
        var result = PsEmitter.Transpile("echo $#");

        Assert.Equal("Invoke-BashEcho $(if ($null -ne $global:BashPositional) { $global:BashPositional.Count } else { $args.Count })", result);
    }

    [Fact]
    public void Transpile_SpecialVarDollarDollar_EmitsTheShellsPid()
    {
        // Not PowerShell's $PID (a constant): a nested shell run inside the host has a $$ of its own (BashRuntime.ShellPid).
        var result = PsEmitter.Transpile("echo $$");

        Assert.Equal("Invoke-BashEcho $([PsBash.Cmdlets.BashRuntime]::ShellPid())", result);
    }

    [Fact]
    public void Transpile_PositionalVar1_EmitsArgsIndex()
    {
        var result = PsEmitter.Transpile("echo $1");

        Assert.Contains("$(if ($null -ne $global:BashPositional) { $global:BashPositional[0] } else { $args[0] })", result);
    }

    [Fact]
    public void Transpile_PositionalVar9_EmitsArgsIndex()
    {
        var result = PsEmitter.Transpile("echo $9");

        Assert.Contains("$(if ($null -ne $global:BashPositional) { $global:BashPositional[8] } else { $args[8] })", result);
    }

    [Fact]
    public void Transpile_SpecialVar0_EmitsLauncherNameDefaultingToBash()
    {
        var result = PsEmitter.Transpile("echo $0");

        Assert.Contains("$(if ($global:BashPositional0) { $global:BashPositional0 } else { 'bash' })", result);
    }

    [Fact]
    public void Transpile_BracedVarAssignDefault_EmitsEmptyOrUnsetTest()
    {
        var result = PsEmitter.Transpile("echo ${VAR:=default}");

        Assert.Equal(SplitEcho("($env:VAR ? $env:VAR : ($env:VAR = \"default\"))"), result);
    }

    [Fact]
    public void Transpile_BracedVarAlternative_EmitsConditional()
    {
        var result = PsEmitter.Transpile("echo ${VAR:+yes}");

        Assert.Equal(SplitEcho("($env:VAR ? \"yes\" : \"\")"), result);
    }

    [Fact]
    public void Transpile_BracedVarError_EmitsThrow()
    {
        var result = PsEmitter.Transpile("echo ${VAR:?error msg}");

        Assert.Equal(SplitEcho("($env:VAR ? $env:VAR : $($__psbash_pe = [PsBash.Cmdlets.BashParamErrorException]::Reported('VAR: ', \"error msg\"); Write-Error -Message ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + $__psbash_pe.Message) -ErrorAction Continue; throw $__psbash_pe))"), result);
    }

    [Fact]
    public void Transpile_BracedVarColonlessDefault_EmitsNullCoalescing()
    {
        // ${VAR-w} (unset-only default) must not silently drop to bare $env:VAR.
        var result = PsEmitter.Transpile("echo ${VAR-fallback}");

        Assert.Equal(SplitEcho("($env:VAR ?? \"fallback\")"), result);
    }

    [Fact]
    public void Transpile_BracedVarColonlessAssignDefault_EmitsNullCoalescingAssign()
    {
        var result = PsEmitter.Transpile("echo ${VAR=default}");

        Assert.Equal(SplitEcho("($env:VAR ?? ($env:VAR = \"default\"))"), result);
    }

    [Fact]
    public void Transpile_BracedVarColonlessAlternative_EmitsConditional()
    {
        var result = PsEmitter.Transpile("echo ${VAR+yes}");

        Assert.Equal(SplitEcho("($null -ne $env:VAR ? \"yes\" : \"\")"), result);
    }

    [Fact]
    public void Transpile_BracedVarColonlessError_EmitsThrow()
    {
        var result = PsEmitter.Transpile("echo ${VAR?must be set}");

        Assert.Equal(SplitEcho("($env:VAR ?? $($__psbash_pe = [PsBash.Cmdlets.BashParamErrorException]::Reported('VAR: ', \"must be set\"); Write-Error -Message ([PsBash.Cmdlets.ShellDiagnostic]::Prefix($global:BASH_SOURCE, $global:BashPositional0) + $__psbash_pe.Message) -ErrorAction Continue; throw $__psbash_pe))"), result);
    }

    [Fact]
    public void Transpile_BracedVarTransformQuote_EmitsQuotingExpression()
    {
        // ${VAR@Q} quotes the value for reuse as input — must not drop to bare $env:VAR.
        var result = PsEmitter.Transpile("echo ${VAR@Q}");

        // Unquoted, so the result is word-split: an unset VAR is no argument at all.
        Assert.Contains("ConvertTo-BashWords", result);
        Assert.Contains("$(if ($null -eq $env:VAR) { '' } else { [PsBash.Cmdlets.BashQuoteText]::ForReuse($env:VAR) })", result);
    }

    [Fact]
    public void Transpile_BracedVarTransformUppercase_EmitsToUpper()
    {
        var result = PsEmitter.Transpile("echo ${VAR@U}");

        Assert.Equal(SplitEcho("$env:VAR.ToUpper()"), result);
    }

    [Fact]
    public void Transpile_BracedVarTransformLowercase_EmitsToLower()
    {
        var result = PsEmitter.Transpile("echo ${VAR@L}");

        Assert.Equal(SplitEcho("$env:VAR.ToLower()"), result);
    }

    [Fact]
    public void Transpile_DollarDash_ReflectsTheOptionsThatAreOn()
    {
        var result = PsEmitter.Transpile("echo $-");

        Assert.Contains("$global:__BashNounset", result);
        Assert.Contains("$global:__BashErrexit", result);
    }

    [Theory]
    [InlineData("set +efuC")]
    [InlineData("set -e -f")]
    [InlineData("set -efuC")]
    public void Transpile_BundledShortSetOptions_AreAccepted(string bash)
        => Assert.NotEmpty(PsEmitter.Transpile(bash + "; echo ok")!);

    [Fact]
    public void Transpile_SetOptionTheShellOnlyRemembers_GoesToShopt()
        => Assert.Equal("Invoke-BashShopt '-o' '-s' 'vi'", PsEmitter.Transpile("set -o vi"));

    [Fact]
    public void Transpile_BracedVarTransformPrompt_PreservesValue()
    {
        var result = PsEmitter.Transpile("echo ${VAR@P}");

        Assert.Contains("[PsBash.Cmdlets.BashPromptText]::Expand(", result);
    }

    [Fact]
    public void Transpile_ArraySliceOffsetLength_EmitsRangeIndex()
    {
        // ${a[@]:1:2} -> elements at index 1,2 -> PowerShell range index $a[1..2].
        var result = PsEmitter.Transpile("echo ${a[@]:1:2}");
        // Runtime-clamped slice (bash offset/length semantics) so an out-of-range
        // offset yields @() instead of a reversed PowerShell range. Wrapped in $(...)
        // so the scriptblock is a valid command argument.
        Assert.Contains("$([PsBash.Cmdlets.BashIndexedArray]::Slice($a, 1, 2))", result);
    }

    [Fact]
    public void Transpile_ArraySliceOffsetOnly_EmitsRangeToEnd()
    {
        var result = PsEmitter.Transpile("echo ${a[@]:2}");
        Assert.Contains("$([PsBash.Cmdlets.BashIndexedArray]::Slice($a, 2, $null))", result);
    }

    [Fact]
    public void Transpile_ArraySliceNegativeOffset_EmitsTailRange()
    {
        // ${arr[@]: -2} -> last 2 elements, runtime-clamped (negative offset from end).
        var result = PsEmitter.Transpile("echo ${arr[@]: -2}");
        Assert.Contains("$([PsBash.Cmdlets.BashIndexedArray]::Slice($arr, -2, $null))", result);
    }

    [Fact]
    public void Transpile_ArrayElementDefault_AppliesScalarOpToElement()
    {
        // ${arr[0]:-x} -> the operator must apply to the indexed value, not be dropped.
        var result = PsEmitter.Transpile("echo ${arr[0]:-x}");
        // A scalar arr (no PowerShell variable) is element 0, so the element read is null-guarded.
        Assert.Equal(SplitEcho("($(if ($null -eq $arr) { $env:arr } else { $arr[0] }) ? $(if ($null -eq $arr) { $env:arr } else { $arr[0] }) : \"x\")"), result);
    }

    [Fact]
    public void Transpile_ArrayKeys_IndexedArray_EmitsIndicesNotDotKeys()
    {
        // ${!arr[@]} on an indexed array is its INDICES (0..n-1), and `.Keys`
        // does not exist on a PS array (the old emission crashed). Branch on type.
        var result = PsEmitter.Transpile("echo ${!arr[@]}");
        Assert.Contains("0..($arr.Count - 1)", result);     // indexed-array indices
        Assert.Contains("IDictionary", result);              // associative -> .Keys branch
    }

    [Fact]
    public void Transpile_ArrayKeys_BareArg_UsesArraySubexprNotDollarSubexpr()
    {
        // Regression (parity-followups-2026-06-17 oracle sweep; write-up in git history): as a BARE argument the
        // indices expansion must use `@(...)`, not `$(...)`. A `$(...)` that
        // yields an empty collection still binds ONE $null positional argument,
        // so `echo ${!arr[@]}` on an empty array crashed the cmdlet
        // (ConvertFromBashArgs NPE). `@(...)` unrolls empty → zero args (bash
        // parity: a blank line) and populated → N separate args.
        var result = PsEmitter.Transpile("echo ${!arr[@]}");
        Assert.Contains("@(if ($arr -is [System.Collections.IDictionary])", result);
        Assert.DoesNotContain("$(if ($arr -is [System.Collections.IDictionary])", result);
    }

    [Fact]
    public void Transpile_ArrayKeys_InsideDoubleQuotes_UsesDollarSubexpr()
    {
        // Inside a double-quoted string the expansion is interpolated into the
        // string (no null-arg hazard), so the array subexpression must be the
        // string-embeddable `$(...)` form, not `@(...)`.
        // "${!arr[@]}" is one argument per key, alone or beside another word: the key list is splatted.
        var result = PsEmitter.Transpile("echo \"${!arr[@]}\"");
        Assert.Contains("$__bashsplat0 = @(@(if ($arr -is [System.Collections.IDictionary])", result);
        Assert.Contains("Invoke-BashEcho @__bashsplat0", result);
    }

    [Fact]
    public void Transpile_QuotedArrayAll_ForIn_IteratesElements()
    {
        // `for x in "${arr[@]}"` iterates per element; the quoted expansion must
        // not stringify the array into one word. Emit the array variable directly.
        var result = PsEmitter.Transpile("for x in \"${arr[@]}\"; do echo $x; done");
        Assert.Contains("foreach ($__psbash_lv0 in $(if ($arr -is [System.Collections.IDictionary]) { $arr.Values } else { $arr }))", result);
    }

    [Fact]
    public void Transpile_ArrayElementSlice_AppliesSubstringToElement()
    {
        // Substring indices are clamped so an out-of-range slice yields "" rather
        // than throwing (bash is lenient where .NET Substring is strict).
        var result = PsEmitter.Transpile("echo ${c[1]:0:2}");
        Assert.Contains(".Substring([Math]::Min(0, ([string]$(if ($null -eq $c) { $null } else { $c[1] })).Length)", result);
    }

    [Fact]
    public void Transpile_AssocElementAlternative_AppliesScalarOpToKey()
    {
        var result = PsEmitter.Transpile("echo ${m[key]:+yes}");
        // The element read is guarded: an unset `m` is unset, not "Cannot index into a null array"; a plain string is element 0.
        Assert.Equal(PsBuild.DiscardLineScope(SplitEcho("($($__psbI = $(if ($m -is [System.Collections.IDictionary]) { 'key' } else { [long]$(Invoke-BashArith 'key' -Subscript) }); if ($null -ne $m) { $m[$__psbI] } elseif ($__psbI -eq 0) { $env:m } elseif ($__psbI -lt 0) { " + PsBuild.ShellDiagnosticLine("'m: bad array subscript'")
            + " }) ? \"yes\" : \"\")")), result);
    }

    [Fact]
    public void Transpile_BracedParamCount_EmitsArgsCount()
    {
        // ${#} must map like $# (count), not $env:.Length.
        var result = PsEmitter.Transpile("echo ${#}");
        Assert.Equal("Invoke-BashEcho $(if ($null -ne $global:BashPositional) { $global:BashPositional.Count } else { $args.Count })", result);
    }

    [Fact]
    public void Transpile_BracedParamAt_EmitsArgs()
    {
        var result = PsEmitter.Transpile("echo ${@}");
        Assert.Contains("$__psbash_wp = @(4, (@(", result);
    }

    [Fact]
    public void Transpile_BracedParamStar_EmitsArgs()
    {
        var result = PsEmitter.Transpile("echo ${*}");
        Assert.Contains("$__psbash_wp = @(4, (@(", result);
    }

    [Fact]
    public void Transpile_BracedPositional10_EmitsPositionalIndex9()
    {
        // ${10} is the ONLY way to write positional >= 10 — must map to index 9, not $env:10.
        var result = PsEmitter.Transpile("echo ${10}");
        Assert.Contains("$(if ($null -ne $global:BashPositional) { $global:BashPositional[9] } else { $args[9] })", result);
    }

    [Fact]
    public void Transpile_BracedPositional11_EmitsPositionalIndex10()
    {
        var result = PsEmitter.Transpile("echo ${11}");
        Assert.Contains("$(if ($null -ne $global:BashPositional) { $global:BashPositional[10] } else { $args[10] })", result);
    }

    [Fact]
    public void Transpile_BracedVarSuffixRemoval_EmitsReplace()
    {
        var result = PsEmitter.Transpile("echo ${VAR%%pattern}");

        // The one pattern compiler at run time (suffix, longest); the result is then word-split (unquoted).
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::Remove($env:VAR, 'pattern', $true, $true)", result);
    }

    [Theory]
    // In a bash PATTERN, `\X` means the LITERAL character X — it strips X's glob
    // meaning, it does not mean "a backslash then X". The old translator escaped the
    // backslash itself, so `${value%\'}` never matched: the standard quote-stripping
    // idiom silently did nothing. The canonical pattern text keeps a quote as itself
    // and a pattern character backslash-escaped.
    // Oracle: `value="'hi'"; value="${value%\'}"; value="${value#\'}"` -> `hi`.
    [InlineData(@"echo ${VAR%\'}", @"Remove($env:VAR, '''', $true, $false)")]
    [InlineData(@"echo ${VAR#\'}", @"Remove($env:VAR, '''', $false, $false)")]
    [InlineData(@"echo ${VAR%\""}", @"Remove($env:VAR, '""', $true, $false)")]
    // An escaped glob metachar becomes a literal one, not a wildcard.
    [InlineData(@"echo ${VAR%\*}", @"Remove($env:VAR, '\*', $true, $false)")]
    [InlineData(@"echo ${VAR%\?}", @"Remove($env:VAR, '\?', $true, $false)")]
    // An escaped backslash is one literal backslash.
    [InlineData(@"echo ${VAR%\\}", @"Remove($env:VAR, '\\', $true, $false)")]
    public void Transpile_BracedVarPatternWithEscape_TreatsNextCharAsLiteral(
        string bash, string expected)
    {
        Assert.Contains(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_BracedVarPatternGlobChars_StillWildcards()
    {
        // Guard the narrow claim: only a BACKSLASH-escaped metachar becomes literal;
        // an unescaped one keeps its glob meaning.
        Assert.Contains("Remove($env:VAR, '*', $true, $false)", PsEmitter.Transpile("echo ${VAR%*}"));
    }

    [Fact]
    public void Transpile_BracedVarPrefixRemoval_EmitsReplace()
    {
        var result = PsEmitter.Transpile("echo ${VAR##pattern}");

        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::Remove($env:VAR, 'pattern', $false, $true)", result);
    }

    [Fact]
    public void Transpile_BracedVarInsideDoubleQuotes_EmitsEnvVar()
    {
        var result = PsEmitter.Transpile("echo \"${USER}\"");

        Assert.Equal("Invoke-BashEcho \"$env:USER\"", result);
    }

    [Fact]
    public void Transpile_SpecialVarStar_EmitsArgs()
    {
        var result = PsEmitter.Transpile("echo $*");

        Assert.Contains("$__psbash_wp = @(4, (@(", result);
    }

    [Fact]
    public void Transpile_BracedVarHomePsBuiltin_EmitsHomeDirect()
    {
        var result = PsEmitter.Transpile("echo ${HOME}");

        Assert.Equal("Invoke-BashEcho $HOME", result);
    }

    [Fact]
    public void Transpile_CommandSub_SimpleCommand_Passthrough()
    {
        var result = PsEmitter.Transpile("echo x$(whoami)");

        // RC-8d: command-substitution emit wraps inner output in
        // `| ForEach-Object { Get-BashText $_ }` so the captured value is the
        // bash-text payload, never a typed BashObject's default ToString(). Glued to `x`, the
        // unquoted substitution is word-split with the text glued to its first and last field.
        Assert.Equal("& { $__bashsplat0 = " + PsBuild.WordFieldsArray("2, 'x', 3, ($((@(Invoke-BashWhoami | ConvertTo-BashCapture -Join))))") + "; Invoke-BashEcho @__bashsplat0 }", result);
    }

    [Fact]
    public void Transpile_CommandSub_InnerPipeline_TranspilesInnerCommands()
    {
        var result = PsEmitter.Transpile("echo x$(ls | grep foo)");

        Assert.Contains("3, ($((@(Invoke-BashLs | Invoke-BashGrep foo | ConvertTo-BashCapture -Join))))", result);
    }

    [Fact]
    public void Transpile_BacktickCommandSub_NormalizedToDollarParen()
    {
        var result = PsEmitter.Transpile("echo x`date`");

        Assert.Contains("3, ($((@(Invoke-BashDate | ConvertTo-BashCapture -Join))))", result);
    }

    [Fact]
    public void Transpile_AssignmentWithCommandSub_EmitsEnvAssignment()
    {
        var result = PsEmitter.Transpile("VAR=$(cat file)");

        // Assignment command-sub preserves internal newlines and strips trailing ones
        // (bash), instead of the array $OFS-joining with a space (which flattened the
        // file to one line). A bare value, not wrapped in a "…" string (TryEmitJoinedValue).
        Assert.Equal("$env:VAR = $((@(Invoke-BashCat file | ConvertTo-BashCapture -Join)))", result);
    }

    [Fact]
    public void Transpile_NestedCommandSub_EmitsCorrectNesting()
    {
        var result = PsEmitter.Transpile("echo x$(echo y$(whoami))");

        Assert.StartsWith("& { $__bashsplat0 = @(if ($null -eq ($__psbash_wf = [PsBash.Cmdlets.BashWordFields]::Words(($__psbash_wp = @(2, 'x', 3, ($((@(", result);
        Assert.Contains("& { $__bashsplat0 = " + PsBuild.WordFieldsArray("2, 'y', 3, ($((@(Invoke-BashWhoami | ConvertTo-BashCapture -Join))))") + "; Invoke-BashEcho @__bashsplat0 }", result);
    }

    /// <summary>
    /// RC-8d regression: `dir=$(pwd)` must capture the bash-text path string,
    /// not the typed PwdLine BashObject's default hashtable ToString. The
    /// emitter wraps user command-substitutions in
    /// `| ForEach-Object { Get-BashText $_ }` so PowerShell's string
    /// interpolation receives a plain string instead of `@{BashText=...; Command=pwd}`.
    /// </summary>
    [Fact]
    public void Transpile_AssignmentWithPwdCommandSub_ExtractsBashText_RC8d()
    {
        var result = PsEmitter.Transpile("dir=$(pwd)");

        Assert.Equal("$env:dir = $((@(Invoke-BashPwd | ConvertTo-BashCapture -Join)))", result);
    }

    [Fact]
    public void Transpile_TildePathDocs_EmitsHomePath()
    {
        var result = PsEmitter.Transpile("ls ~/docs");

        Assert.Equal("Invoke-BashLs \"$HOME/docs\"", result);
    }

    [Fact]
    public void Transpile_TmpPath_EmitsTempEnv()
    {
        var result = PsEmitter.Transpile("cat /tmp/log.txt");

        Assert.Equal("Invoke-BashCat \"$([PsBash.Cmdlets.BashRuntime]::TmpDir() ?? (Stop-BashWithoutTmp))/log.txt\"", result);
    }

    // The /tmp rewrite works on the word's PARTS: the leading `/tmp/` of the first part is
    // replaced by the runtime temp-dir expression and every remaining part is rendered through
    // the normal double-quote part emitters. It used to splice already-EMITTED text (which still
    // carried bash's quote characters) into a PowerShell string, so `/tmp/psb_'s p'` named a file
    // with LITERAL single quotes in it.
    private const string TmpDir = "$([PsBash.Cmdlets.BashRuntime]::TmpDir() ?? (Stop-BashWithoutTmp))";

    [Theory]
    [InlineData("cat /tmp/psb_'s p'", "Invoke-BashCat \"" + TmpDir + "/psb_s p\"")]
    [InlineData("cat /tmp/\"a b\"", "Invoke-BashCat \"" + TmpDir + "/a b\"")]
    [InlineData("cat \"/tmp/a b\"", "Invoke-BashCat \"" + TmpDir + "/a b\"")]
    [InlineData("cat '/tmp/a b'", "Invoke-BashCat \"" + TmpDir + "/a b\"")]
    [InlineData("cat \"/tmp/\"x", "Invoke-BashCat \"" + TmpDir + "/x\"")]
    [InlineData("cat /tmp/psb_\\$z", "Invoke-BashCat \"" + TmpDir + "/psb_`$z\"")]
    [InlineData("cat /tmp/it\\'s", "Invoke-BashCat \"" + TmpDir + "/it's\"")]
    [InlineData("cat /tmp/'a$b'", "Invoke-BashCat \"" + TmpDir + "/a`$b\"")]
    public void Transpile_TmpWordWithQuotedOrSpecialParts_RendersPartsNotEmittedText(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_TmpWordWithCommandSub_KeepsTheSubstitution()
    {
        var result = PsEmitter.Transpile("cat /tmp/$(echo hi).txt");

        // The temp directory is the split word's prefix; the substitution's fields keep the suffix.
        Assert.Contains("$__psbash_wp = @(1, (" + PsBuild.TempDirExpr + "), 2, '/', 3, ($((@(Invoke-BashEcho hi | ConvertTo-BashCapture -Join)))), 2, '.txt')", result);
    }

    [Fact]
    public void Transpile_TmpRedirectTargetWithQuotes_RendersPartsNotEmittedText()
    {
        var result = PsEmitter.Transpile("echo c > /tmp/psb_'s p'");

        Assert.Equal(
            "Invoke-BashEcho c | Invoke-BashRedirect -Path \"" + TmpDir + "/psb_s p\"", result);
    }

    [Fact]
    public void Transpile_TmpBraceExpansion_MapsEveryItemToTempDir()
    {
        var result = PsEmitter.Transpile("ls /tmp/{a,b}");

        Assert.Equal(
            "Invoke-BashLs @(\"" + TmpDir + "/a\",\"" + TmpDir + "/b\")", result);
    }

    [Theory]
    [InlineData("cat $HOME/tmp/x")]
    [InlineData("cat /var/tmp/x")]
    [InlineData("cat ./tmp/x")]
    [InlineData("cat x/tmp/y")]
    public void Transpile_NonRootTmp_IsNotRewritten(string bash)
    {
        Assert.DoesNotContain("Windows_NT", PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_DevNullAsArgument_StaysLiteralPath()
    {
        // As a command OPERAND /dev/null is a literal path (an empty file), NOT the $null
        // discard sink — bash `echo /dev/null` prints "/dev/null", and `grep x /dev/null`
        // reads an empty file. The $null mapping is only for redirect targets.
        var result = PsEmitter.Transpile("echo /dev/null");

        Assert.Equal("Invoke-BashEcho /dev/null", result);
    }

    [Fact]
    public void Transpile_SemicolonTwoCommands_EmitsCommandList()
    {
        var result = PsEmitter.Transpile("echo a; echo b");

        Assert.Equal("Invoke-BashEcho a; Invoke-BashEcho b", result);
    }

    [Fact]
    public void Transpile_SemicolonThreeCommands_EmitsCommandList()
    {
        var result = PsEmitter.Transpile("echo a; echo b; echo c");

        Assert.Equal("Invoke-BashEcho a; Invoke-BashEcho b; Invoke-BashEcho c", result);
    }

    // A path known only at run time (`d=/tmp; … $d/f`) goes through the runtime path policy
    // (BashRuntime.MapPath → RuntimePath.Map), as the emitter's literal /tmp rewrite does at
    // transpile time; a literal keeps its transpile-time mapping and no runtime call.
    [Theory]
    [InlineData("cd $d/sub", "$__psbash_cd_target = $(& { -join ($args | ForEach-Object { [string]$_ }) } \"$env:d/sub\");")]
    [InlineData("cd $d/sub", "GetFullPath([PsBash.Cmdlets.BashRuntime]::MapPath([string]([string]$__psbash_cd_target))")]
    [InlineData("[ -e \"$d/f\" ]", "Test-BashPath $(& { [PsBash.Cmdlets.BashRuntime]::MapPath([string]($args[0])) } \"$env:d/f\")")]
    [InlineData("while read l; do :; done < $d/f", "Invoke-BashCat $(& { [PsBash.Cmdlets.BashRuntime]::InputFile([string]($args[0])) } \"$env:d/f\") -RawStdinBytes")]
    public void Transpile_RuntimeKnownPath_GoesThroughRuntimePathPolicy(string bash, string fragment)
        => Assert.Contains(fragment, PsEmitter.Transpile(bash));

    [Theory]
    [InlineData("[ -e /tmp/x ]")]
    [InlineData("[ -f plain ]")]
    [InlineData("cat < plain")]
    public void Transpile_LiteralPath_NoRuntimePathCall(string bash)
        => Assert.DoesNotContain("MapPath", PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_BareTilde_EmitsHome()
    {
        var result = PsEmitter.Transpile("cd ~");

        Assert.StartsWith("$__psbash_cd_target = $null; $__psbash_cd_target = $HOME", result);
        Assert.Contains("Set-Location -LiteralPath $__psbash_cd_resolved -ErrorAction SilentlyContinue", result);
    }

    [Theory]
    [InlineData("cd ~/work/x", "$__psbash_cd_target = $null; $__psbash_cd_target = $(& { -join ($args | ForEach-Object { [string]$_ }) } \"$HOME/work/x\")")]
    [InlineData("ls ~/work/x", "Invoke-BashLs \"$HOME/work/x\"")]
    public void Transpile_TildeSlash_KeepsForwardSlashSeparator(string bash, string expectedPrefix)
    {
        // bash appends the rest of the word to $HOME verbatim. A hard-coded '\' made `cd ~/x`
        // look for `/home/u\x` on Linux and fail (ps-bash-specific emit shape; e2e oracle in
        // AgentPatternEndToEndTests.Pwd_AfterHomeRelativeCd_PrintsDirectory).
        var result = PsEmitter.Transpile(bash);

        Assert.StartsWith(expectedPrefix, result);
        Assert.DoesNotContain("$HOME\\", result);
    }

    [Fact]
    public void Transpile_CdTildeUser_QuotesUnresolvedTildeLiteral()
    {
        // `~user` has no PowerShell equivalent (WordPart.TildeSub degrades to the literal
        // bareword `~user`, matching bash's own behavior of leaving an unknown-user tilde
        // literal). The emitted PS assignment must quote it — an unquoted `~user` bareword
        // is invalid PowerShell syntax at `$__psbash_cd_target = ~user`.
        var result = PsEmitter.Transpile("cd ~missinguser");

        // The escaped bareword is evaluated as an argument: its backtick escapes (`~a`u{2028}b`) are then escapes,
        // where re-quoting the emitted text as a string kept the backticks.
        Assert.StartsWith("$__psbash_cd_target = $null; $__psbash_cd_target = $(& { [string]$args[0] } ~missinguser)", result);
        // No unquoted bareword `= ~...` should survive.
        Assert.DoesNotMatch(@"=\s*~[^'""\s]", result);
    }

    [Fact]
    public void Transpile_CdRecordsOldPwdOnSuccess()
    {
        // Every successful cd must stash the dir it leaves into $OLDPWD so `cd -` can return.
        var result = PsEmitter.Transpile("cd /tmp");

        Assert.Contains("$env:OLDPWD = [PsBash.Cmdlets.BashRuntime]::ToShellPath([string]($__psbash_cd_base))", result);
    }

    [Fact]
    public void Transpile_CdDash_TargetsOldPwdAndPrints()
    {
        var result = PsEmitter.Transpile("cd -");

        Assert.StartsWith("$__psbash_cd_target = $env:OLDPWD", result);
        // bash echoes the directory it lands in for `cd -`: $PWD, the shell form just written.
        Assert.Contains("Write-Output $env:PWD", result);
        // Unset OLDPWD must fail with bash's message, not try to resolve an empty path.
        Assert.Contains("cd: OLDPWD not set", result);
        Assert.Contains("[string]::IsNullOrEmpty([string]$__psbash_cd_target)", result);
    }

    [Fact]
    public void Transpile_CdNonDash_DoesNotPrintTarget()
    {
        // Only `cd -` echoes; a normal cd stays silent.
        var result = PsEmitter.Transpile("cd /tmp");

        Assert.DoesNotContain("Write-Output", result);
        Assert.DoesNotContain("cd: OLDPWD not set", result);
    }

    [Fact]
    public void Transpile_CdInAndChain_WrapsStatementOperand()
    {
        var result = PsEmitter.Transpile("cd C:/Temp && echo ok");

        Assert.StartsWith("$($__psbash_cd_target = 'C:/Temp'", result);
        Assert.Contains(") && Invoke-BashEcho ok", result);
    }

    [Fact]
    public void Transpile_CdWindowsBackslashPath_RestoresSeparatorsAndQuotes()
    {
        // Bash's lexer eats `\U` etc. as escapes (`C:\Users` -> `C:Users`); a Windows user
        // means the backslashes as separators. cd must reconstruct the drive path and quote it.
        var result = PsEmitter.Transpile(@"cd C:\Users\andyb\work\beagle-term");

        Assert.StartsWith(@"$__psbash_cd_target = 'C:\Users\andyb\work\beagle-term'", result);
    }

    [Fact]
    public void Transpile_CdWindowsDriveRoot_Quotes()
    {
        var result = PsEmitter.Transpile(@"cd C:\");

        Assert.StartsWith(@"$__psbash_cd_target = 'C:\'", result);
    }

    [Fact]
    public void Transpile_CdWindowsPathWithEscapedSpace_KeepsSpaceNotBackslash()
    {
        // `\ ` is a genuine bash escape (space), not a Windows separator — the reconstructed
        // path keeps the space so `C:\Users\andyb\3D\ Objects` targets "C:\Users\andyb\3D Objects".
        var result = PsEmitter.Transpile(@"cd C:\Users\andyb\3D\ Objects");

        Assert.StartsWith(@"$__psbash_cd_target = 'C:\Users\andyb\3D Objects'", result);
    }

    [Fact]
    public void Transpile_CdEscapedSpaceWord_IsOneString()
    {
        // This test held the fault: it asked that the word NOT be a string, so `cd my\ dir` ran a command `my dir`.
        var result = PsEmitter.Transpile(@"cd my\ dir");

        Assert.StartsWith(@"$__psbash_cd_target = 'my dir'", result);
    }

    /// <summary>
    /// What stands on the right of the target's assignment is a value: a string, a variable or a parenthesis. A bare word
    /// there is a command PowerShell runs, and a target only the run knows is cleared first and checked before cd moves.
    /// </summary>
    [Theory]
    [InlineData(@"./my\ dir")]
    [InlineData("./'my dir'")]
    [InlineData("a\"b\"")]
    [InlineData("ab''")]
    [InlineData("a$'b'")]
    [InlineData(@"\~")]
    [InlineData(@"x\(1\)")]
    [InlineData(@"C:\Users\x")]
    [InlineData("'my dir'")]
    [InlineData("a*")]
    [InlineData("*")]
    [InlineData("a*'b'")]
    [InlineData("x[y]")]
    [InlineData("{a,b}")]
    [InlineData("a{b,c}'d'")]
    [InlineData("$x")]
    [InlineData("$x/'y z'")]
    [InlineData("./$x")]
    [InlineData("a$(b)c")]
    [InlineData("$((1))")]
    [InlineData("1$((1))")]
    [InlineData("\"$x\"")]
    [InlineData("~/'y z'")]
    [InlineData("''")]
    [InlineData("")]
    public void Transpile_CdTarget_IsAlwaysAValueAndNeverSilentlyEmpty(string word)
    {
        foreach (string options in new[] { "", "-- ", "-P " })
        {
            string ps = PsEmitter.Transpile("cd " + options + word)!;

            Assert.DoesNotMatch(@"\$__psbash_cd_target = [^$'""(@]", ps);
            if (System.Text.RegularExpressions.Regex.IsMatch(ps, @"^\$__psbash_cd_target = '[^']")) continue;
            Assert.Contains("$__psbash_cd_target = $null; $__psbash_cd_target = ", ps);
            Assert.Contains("if ([string]::IsNullOrEmpty([string]$__psbash_cd_target))", ps);
        }
    }

    [Fact]
    public void Transpile_TildeNestedPath_EmitsHomePath()
    {
        var result = PsEmitter.Transpile("ls ~/.config/app");

        Assert.Equal("Invoke-BashLs \"$HOME/.config/app\"", result);
    }

    [Fact]
    public void Transpile_TildeUser_Passthrough()
    {
        var result = PsEmitter.Transpile("ls ~bob/docs");

        Assert.Equal("Invoke-BashLs ~bob/docs", result);
    }

    [Fact]
    public void Transpile_TrailingSemicolon_EmitsSingleCommand()
    {
        var result = PsEmitter.Transpile("echo a;");

        Assert.Equal("Invoke-BashEcho a", result);
    }

    [Fact]
    public void Transpile_IfThenFi_EmitsIfBlock()
    {
        var result = PsEmitter.Transpile("if cmd; then echo yes; fi");

        // A command condition tests its EXIT CODE (bash semantics), not its output truthiness.
        Assert.Equal("cmd; if ($global:LASTEXITCODE -eq 0) { Invoke-BashEcho yes } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_IfThenElseFi_EmitsIfElseBlock()
    {
        var result = PsEmitter.Transpile("if cmd; then a; else b; fi");

        Assert.Equal("cmd; if ($global:LASTEXITCODE -eq 0) { a } else { b }", result);
    }

    [Fact]
    public void Transpile_IfNegatedCommandCondition_RunsAsStatementWithFlippedStatus()
    {
        // `if ! echo X; then A; else B` must print X and take B. The condition once ran inside
        // `& { cmd; … }` in expression position, where its output joined the boolean as a truthy
        // array (inverting the branch); the [void] fix then swallowed X. Now it runs as a
        // statement — output streams, nothing pollutes the test — and `!` flips the status.
        var result = PsEmitter.Transpile("if ! cmd; then a; else b; fi");

        Assert.Equal("cmd; $global:LASTEXITCODE = if ($global:LASTEXITCODE -eq 0) { 1 } else { 0 }; if ($global:LASTEXITCODE -eq 0) { a } else { b }", result);
    }

    [Fact]
    public void Transpile_IfElifElseFi_EmitsFullChain()
    {
        var result = PsEmitter.Transpile("if cmd1; then a; elif cmd2; then b; else c; fi");

        Assert.Equal("cmd1; if ($global:LASTEXITCODE -eq 0) { a } else { cmd2; if ($global:LASTEXITCODE -eq 0) { b } else { c } }", result);
    }

    [Fact]
    public void Transpile_IfFileTest_EmitsTestPath()
    {
        var result = PsEmitter.Transpile("if [ -f file ]; then echo yes; fi");

        Assert.Equal("if ((($global:LASTEXITCODE = [int](-not (Test-BashPath \"file\" -PathType Leaf))) -eq 0)) { Invoke-BashEcho yes } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_NestedIf_EmitsNestedBlocks()
    {
        var result = PsEmitter.Transpile("if cmd1; then if cmd2; then inner; fi; fi");

        Assert.Equal("cmd1; if ($global:LASTEXITCODE -eq 0) { cmd2; if ($global:LASTEXITCODE -eq 0) { inner } else { $global:LASTEXITCODE = 0 } } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_IfDirTest_EmitsTestPathContainer()
    {
        var result = PsEmitter.Transpile("if [ -d dir ]; then echo yes; fi");

        Assert.Equal("if ((($global:LASTEXITCODE = [int](-not (Test-BashPath \"dir\" -PathType Container))) -eq 0)) { Invoke-BashEcho yes } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_IfWithMultipleBodyCommands_EmitsAll()
    {
        var result = PsEmitter.Transpile("if cmd; then a; b; fi");

        Assert.Equal("cmd; if ($global:LASTEXITCODE -eq 0) { a; b } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_StandaloneFileTest_EmitsTestPath()
    {
        var result = PsEmitter.Transpile("[ -f file ]");

        Assert.Equal("$(if ((Test-BashPath \"file\" -PathType Leaf)) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_StandaloneDirTest_EmitsTestPathContainer()
    {
        var result = PsEmitter.Transpile("[ -d dir ]");

        Assert.Equal("$(if ((Test-BashPath \"dir\" -PathType Container)) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_StandaloneFileTestWithAnd_EmitsVoidWrapped()
    {
        var result = PsEmitter.Transpile("[ -f file ] && echo yes");

        Assert.Equal("$(if ((Test-BashPath \"file\" -PathType Leaf)) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1; Write-Error '' -ErrorAction SilentlyContinue }) && Invoke-BashEcho yes", result);
    }

    [Fact]
    public void Transpile_StandaloneZeroLengthTest_EmitsIsNullOrEmpty()
    {
        var result = PsEmitter.Transpile("[ -z \"$VAR\" ]");

        Assert.Equal("$(if (([string]::IsNullOrEmpty($env:VAR))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_StandaloneNonEmptyTest_EmitsNegatedIsNullOrEmpty()
    {
        var result = PsEmitter.Transpile("[ -n \"$VAR\" ]");

        Assert.Equal("$(if ((-not [string]::IsNullOrEmpty($env:VAR))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedFileTest_EmitsTestPath()
    {
        var result = PsEmitter.Transpile("[[ -f file ]]");

        Assert.Equal("$(if ((Test-BashPath \"file\" -PathType Leaf)) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedStringEquals_EmitsCaseSensitivePatternMatch()
    {
        var result = PsEmitter.Transpile("[[ $var == \"foo\" ]]");

        // `==` matches through the runtime BashPatternMatch (case-sensitive, honours nocasematch);
        // PowerShell's -eq is case-INSENSITIVE, so `[[ foo == FOO ]]` used to be true.
        Assert.Equal("$(if (([PsBash.Cmdlets.BashPatternMatch]::StringEquals($env:var, 'foo'))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedIntComparison_EmitsOp()
    {
        var result = PsEmitter.Transpile("[[ $a -eq $b ]]");

        // Numeric operators cast both operands to [long] so the compare is integer, not
        // string ('10' -gt 9 must be true).
        Assert.Equal("$(if (($(if ($null -ne ($__psbash_al = Invoke-BashArith ([string]($env:a)) -Label '[[') -and $null -ne ($__psbash_ar = Invoke-BashArith ([string]($env:b)) -Label '[[')) { [long]$__psbash_al -eq [long]$__psbash_ar } else { $false }))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    // ── a double-quoted test operand keeps its expansions live ───────────────

    [Theory]
    // `[ -z "${V:-}" ]` is everywhere in defensive shell scripts. EmitTestArg kept
    // the unwrapped text only when it started with `$`, so every other expansion
    // shape was single-quoted as a LITERAL: the test compared against the source
    // text `($env:V ?? "")`, which is never empty — `-z` was always false and `-n`
    // always true. Silent wrong answer, no error.
    [InlineData("[ -z \"${V:-}\" ]", "[string]::IsNullOrEmpty(($env:V ? $env:V : ''))")]
    [InlineData("[ -n \"${V:-}\" ]", "-not [string]::IsNullOrEmpty(($env:V ? $env:V : ''))")]
    [InlineData("[ -z \"$V\" ]", "[string]::IsNullOrEmpty($env:V)")]
    public void Transpile_TestOperand_QuotedExpansion_StaysAnExpression(
        string bash, string expectedFragment)
    {
        var result = PsEmitter.Transpile(bash);

        // Normalize the emitted double quotes so the InlineData stays readable.
        Assert.Contains(expectedFragment.Replace("''", "\"\""), result);
    }

    [Fact]
    public void Transpile_TestOperand_MixedLiteralAndExpansion_Interpolates()
    {
        // "pre$V" must stay a PowerShell double-quoted (interpolating) string; the
        // single-quoted form froze $env:V as literal text.
        var result = PsEmitter.Transpile("[ \"x\" = \"pre$V\" ]");

        Assert.Contains("\"pre$env:V\"", result);
        Assert.DoesNotContain("'pre$env:V'", result);
    }

    // ── [[ ( … ) ]] grouping ─────────────────────────────────────────────────
    //
    // The lexer emits grouping parens as LParen/RParen and ParseTestExpr used to
    // BREAK on them, dropping the group's operands from the word list — so the
    // clause silently collapsed to a constant (and once emitted `if (())`).

    [Theory]
    [InlineData("[[ ( -n $x ) ]]", "-not [string]::IsNullOrEmpty($env:x)")]
    [InlineData("[[ (-n $x) ]]", "-not [string]::IsNullOrEmpty($env:x)")]
    public void Transpile_ExtendedTestGrouping_TranslatesTheGroupedOperand(
        string bash, string expected)
    {
        var result = PsEmitter.Transpile(bash);

        Assert.Contains(expected, result);
        Assert.DoesNotContain("(())", result);
    }

    [Fact]
    public void Transpile_ExtendedTestGrouping_KeepsOperatorAssociation()
    {
        // `a || ( b && c )` must NOT flatten to `a || b && c` — the splitter only
        // breaks at paren depth 0, so the group stays one operand.
        var result = PsEmitter.Transpile("[[ -n $a || ( -n $b && -n $c ) ]]");

        Assert.Contains("-or", result);
        Assert.Contains("-and", result);
        // The && belongs to the grouped sub-expression, so its operands are the
        // b/c tests, not a/b.
        Assert.Matches(@"env:b\)\).*-and.*env:c", result);
    }

    [Fact]
    public void Transpile_ExtendedTestGrouping_SiblingGroups_SplitAtTopLevel()
    {
        // `( a ) || ( b )` — the leading paren closes before the end, so it is NOT
        // one enclosing group; the depth-aware split handles it.
        var result = PsEmitter.Transpile("[[ ( -n $a ) || ( -n $b ) ]]");

        Assert.Contains("env:a", result);
        Assert.Contains("env:b", result);
        Assert.Contains("-or", result);
    }

    [Fact]
    public void Transpile_ShellOptionTest_RunsTheTestCmdlet()
    {
        // `[ -o PROMPT_SUBST ]` (shell-option test) has no PowerShell equivalent. The old fallback
        // joined the operands with spaces and emitted `'-o' 'PROMPT_SUBST'` — two adjacent values,
        // never valid PowerShell — so one such line broke the parse of the ENTIRE file. A `[ ]` the
        // translator does not model now runs the `test` cmdlet (bash's own argument grammar).
        var result = PsEmitter.Transpile("[ -o PROMPT_SUBST ] && echo on");

        Assert.Contains("Invoke-BashTest '-o' PROMPT_SUBST", result);
        Assert.DoesNotContain("unsupported test operator", result);
    }

    [Theory]
    [InlineData("[ -f = -f ]", "'-f' -ceq '-f'")]           // arity 3: the middle operator wins
    public void Transpile_BracketArity3_OperatorInTheMiddleWins(string script, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(script));

    [Fact]
    public void Transpile_BracketParens_AreTranslatedAsGrouping()
        => Assert.DoesNotContain("`(", PsEmitter.Transpile(@"[ \( -n x \) -a -n y ]"));   // grouping is translated, not passed to the cmdlet
    [Fact]
    public void Transpile_SingleOperandTest_StillTestsNonEmpty()
    {
        // Guard the narrow claim: the one-operand `[ str ]` non-empty test is
        // unchanged by the multi-operand degradation.
        Assert.Contains("$env:x", PsEmitter.Transpile("[ \"$x\" ] && echo y"));
    }

    [Fact]
    public void Transpile_TestOperand_PureLiteral_StaysSingleQuoted()
    {
        // Guard the narrow claim: a literal with no expansion is unchanged, so
        // PowerShell does not try to run it as a command.
        Assert.Contains("'abc'", PsEmitter.Transpile("[ \"abc\" = \"abc\" ]"));
    }

    [Fact]
    public void Transpile_ExtendedRegex_EmitsMatch()
    {
        var result = PsEmitter.Transpile("[[ $a =~ ^[0-9]+$ ]]");

        // One subexpression: the ERE engine's result sets BASH_REMATCH (or marks a regcomp error) and yields the test.
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::EreTest(($env:a), ('^[0-9]+$'))", result);
        Assert.Contains("$global:BASH_REMATCH = $__psbash_ere.Groups", result);
        Assert.Contains("$global:__BashTestBad = $true", result);
    }

    // ── =~ right-hand side is a REGEX, not a shell token stream ──────────────
    //
    // The lexer is context-free and splits `^(a|b)$` into LParen/Pipe/RParen
    // tokens. ParseTestExpr used to stop at the `(`, which silently truncated
    // the pattern to `^` on the `&&` path and threw "Expected 'then'" inside an
    // `if`. The RHS is now re-read from the raw source as one word.

    [Theory]
    // Alternation group — the shape that broke (7 real-world scripts in a
    // 100-file corpus sweep).
    [InlineData("[[ $a =~ ^(x|y)$ ]]", "^(x|y)$")]
    [InlineData("[[ $a =~ ^(ls|pwd)(1|2) ]]", "^(ls|pwd)(1|2)")]
    // POSIX bracket classes reach the ERE engine as written (it implements them; nothing translates them).
    [InlineData("[[ $a =~ ^[[:digit:]]+$ ]]", "^[[:digit:]]+$")]
    [InlineData("[[ $a =~ [^[:alpha:]] ]]", "[^[:alpha:]]")]
    [InlineData("[[ $a =~ [[:space:]] ]]", "[[:space:]]")]
    [InlineData("[[ $a =~ [[:zzz:]] ]]", "[[:zzz:]]")]
    // A leading @ is regex text, not PowerShell's splat sigil: the argument form's backtick escape ("`@f(x)")
    // reached the regex, so [[ @fx =~ @f(x) ]] did not match.
    [InlineData("[[ $a =~ @f(x) ]]", "@f(x)")]
    public void Transpile_ExtendedRegexRhs_PreservesPatternVerbatim(
        string bash, string expectedPattern)
    {
        var result = PsEmitter.Transpile(bash);

        Assert.Contains($"::EreTest(($env:a), ('{expectedPattern}'))", result);
    }

    // A backslash in the =~ word QUOTES the next character (bash): `\.` is a literal dot (oracle: axb does not match
    // ^a\.b$), and `\d` is just d.
    [Fact]
    public void Transpile_ExtendedRegexRhs_BackslashQuotesTheNextCharacter()
        => Assert.Contains("('^a' + [PsBash.Cmdlets.BashPatternMatch]::EreQuote('.') + 'b$')",
            PsEmitter.Transpile(@"[[ $a =~ ^a\.b$ ]]"));

    [Fact]
    public void Transpile_ExtendedRegexInIfCondition_ParsesGroupedPattern()
    {
        // Same pattern inside an `if` — the context that threw before.
        var result = PsEmitter.Transpile("if [[ $a =~ ^(x|y)$ ]]; then echo hit; fi");

        Assert.Contains("::EreTest(($env:a), ('^(x|y)$'))", result);
        Assert.Contains("hit", result);
    }

    // `[[ $HOME =~ ~ ]]`: a leading tilde in the regex expands, and the home directory is matched as text.
    [Theory]
    [InlineData("[[ $a =~ ~ ]]")]
    [InlineData("[[ $a =~ ~/x ]]")]
    public void Transpile_RegexRhsLeadingTilde_IsExpandedAndEscaped(string bash)
    {
        var result = PsEmitter.Transpile(bash);
        Assert.Contains("::EreQuote([string](", result);
        Assert.DoesNotContain("'~", result);
    }

    // `[[ '|' =~ $'|' ]]`: ANSI-C quoted text in a regex matches itself, like '|' does.
    [Fact]
    public void Transpile_RegexRhsAnsiCQuoted_IsEscaped()
        => Assert.Contains("::EreQuote('|')", PsEmitter.Transpile("[[ $a =~ $'|' ]]"));

    // `shopt -s failglob; for x in *.ZZ`: the failed list leaves status 1, so the zero-iteration reset to 0 checks the flag.
    [Fact]
    public void Transpile_ForListThatGlobs_KeepsFailGlobStatus()
    {
        var ps = PsEmitter.Transpile("for x in *.ZZ; do :; done")!;
        Assert.StartsWith(PsBuild.FailGlobReset, ps);
        Assert.Contains("if (-not $global:__BashFailGlob) { if ($__psbash_iter -eq 0) { $global:LASTEXITCODE = 0 } }", ps);
        Assert.DoesNotContain("__BashFailGlob", PsEmitter.Transpile("for x in a b; do :; done"));
    }

    [Theory]
    [InlineData("[[ $a =~ $re ]]", "$env:re")]
    [InlineData("[[ $a =~ ${re} ]]", "$env:re")]
    public void Transpile_ExtendedRegexRhs_SoleVariable_PassedBareNotQuoted(
        string bash, string expected)
    {
        // `re='^a.b$'; [[ $x =~ $re ]]` is the idiomatic bash regex form: the variable's VALUE is regex text.
        var result = PsEmitter.Transpile(bash);

        Assert.Contains($"::EreTest(($env:a), ([PsBash.Cmdlets.BashPatternMatch]::EreRaw([string]({expected}))))", result);
        Assert.DoesNotContain($"'{expected}'", result);
    }

    // `u=; [[ 'a{1,2}}' =~ ^${u:-a\{1,2\}}\}$ ]]` is true in bash: the operand word the expansion takes keeps its own
    // quoting (an escaped character matches literally), while the variable's value is regex text. Which arm is taken is
    // known only at run time, so the operand arm is built as =~ word text and BashPatternMatch.EreExpansion tells them apart.
    [Theory]
    [InlineData("[[ $a =~ ^${u:-a\\{1,2\\}}\\}$ ]]", "EreQuote('{')")]
    [InlineData("[[ $a =~ ^${u-a\\.b}$ ]]", "EreQuote('.')")]
    [InlineData("[[ $a =~ ^${u:+x'.'}$ ]]", "EreQuote('.')")]
    [InlineData("[[ $a =~ ^${u+\"a.b\"}$ ]]", "EreQuote([string](")]
    [InlineData("[[ $a =~ ^${u:-${w:-a\\.}}$ ]]", "EreQuote('.')")]
    public void Transpile_RegexRhsDefaultOperand_KeepsItsQuoting(string bash, string quotedPart)
    {
        var result = PsEmitter.Transpile(bash);
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::EreExpansion(", result);
        Assert.Contains("[PsBash.Cmdlets.EreOperandText]::new(", result);
        Assert.Contains(quotedPart, result);
    }

    // `${u:=a\.b}` yields the variable's new value (a.b, quote-removed), which is regex text like any value; `$v` inside an
    // operand is regex text too.
    [Fact]
    public void Transpile_RegexRhsAssignDefault_IsTheValue()
    {
        var result = PsEmitter.Transpile("[[ $a =~ ^${u:=a\\.b}$ ]]");
        Assert.DoesNotContain("EreOperandText", result);
        Assert.Contains("::EreRaw([string](", result);
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::EreRaw([string]($env:v))", PsEmitter.Transpile("[[ $a =~ ^${u:-$v}$ ]]"));
    }

    [Fact]
    public void Transpile_ExtendedRegexRhs_MixedLiteralAndVar_StaysQuoted()
    {
        // Only a SOLE expansion goes bare; a mixed word is built part by part (literal text + the variable's value).
        var result = PsEmitter.Transpile("[[ $a =~ ^${p}[0-9]+$ ]]");

        Assert.Contains("('^' + [PsBash.Cmdlets.BashPatternMatch]::EreRaw([string](", result);
        Assert.Contains(") + '[0-9]+$')", result);
    }

    // ── here-string on a COMPOUND command, `for` single item, multi-var `read` ──

    [Fact]
    public void Transpile_WhileReadWithHereString_FeedsTheLoop()
    {
        // `done <<< "$x"` — `<<<` was not a compound redirect op, so the operator and
        // its word were never consumed: the here-string was DROPPED and the loop read
        // nothing. In some surroundings the stray tokens also emitted an empty
        // PowerShell pipe element, breaking the parse of the whole file.
        var result = PsEmitter.Transpile(
            "while read -r l; do echo \"$l\"; done <<< \"$output\"");

        Assert.Contains("Emit-BashLine", result);
        Assert.Contains("env:output", result);
        Assert.DoesNotContain("| ;", result);
    }

    [Fact]
    public void Transpile_ForLoopWithHereString_FeedsTheLoop()
    {
        var result = PsEmitter.Transpile("for x in a; do echo $x; done <<< \"y\"");

        Assert.Contains("Emit-BashLine", result);
    }

    [Theory]
    // The bug: a ONE-item list emitted `foreach ($__psbash_lv0 in one)`, where PowerShell
    // treats the bare word as a command to invoke ("one: command not found").
    // The two-item form was correctly quoted, which is what hid it.
    [InlineData("for x in one; do echo $x; done", "foreach ($__psbash_lv0 in 'one')")]
    [InlineData("for x in one two; do echo $x; done", "foreach ($__psbash_lv0 in 'one','two')")]
    public void Transpile_ForInList_QuotesBareLiterals(string bash, string expected)
    {
        Assert.Contains(expected, PsEmitter.Transpile(bash));
    }

    [Theory]
    // Anything EmitWord already rendered as a PowerShell value must pass through.
    // NOTE the QUOTED form only: `for x in "$list"` is ONE iteration in bash.
    [InlineData("for x in \"$list\"; do echo $x; done", "\"$env:list\"")]
    public void Transpile_ForInSingleItem_LeavesPowerShellValuesUnquoted(
        string bash, string expected)
    {
        Assert.Contains($"foreach ($__psbash_lv0 in {expected})", PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_ForInUnquotedVar_WordSplits()
    {
        // This case previously asserted the bare `foreach ($x in $env:list)`, which
        // iterates ONCE over the whole string. bash word-splits an UNQUOTED
        // expansion, so `list="a b c"` runs the loop THREE times — a silent wrong
        // result found by the oracle differential sweep, not by any parse check.
        // RC-7 splitting applied to command arguments but not to a for-in list.
        var result = PsEmitter.Transpile("for x in $list; do echo $x; done");

        Assert.Contains(PsBuild.WordSplitArray("$env:list"), result);
        Assert.DoesNotContain("foreach ($__psbash_lv0 in $env:list)", result);
    }

    [Fact]
    public void Transpile_ForInMultipleUnquotedVars_EachWordSplits()
    {
        var result = PsEmitter.Transpile("for x in $a $b; do echo $x; done");

        Assert.Contains(PsBuild.WordSplitArray("$env:a"), result);
        Assert.Contains(PsBuild.WordSplitArray("$env:b"), result);
    }

    [Fact]
    public void Transpile_ForInMultipleUnquotedVars_FlattenIntoOneList()
    {
        // PowerShell's comma operator does NOT splice: `'a',@('b','c')` is two elements. The split
        // arrays must flatten (oracle: `a="x y"; for w in $a z` runs x, y, z).
        var result = PsEmitter.Transpile("for w in $a z; do echo $w; done");

        Assert.Contains("foreach ($__psbash_lv0 in @(" + PsBuild.WordSplitArray("$env:a"), result);
        Assert.Contains("; 'z')", result);
    }

    [Fact]
    public void Transpile_ForInCommandSub_WordSplitsThroughConvertToBashWords()
    {
        // `for f in $(echo a b c)` ran ONCE over "a b c": the capture array only splits on lines.
        var result = PsEmitter.Transpile("for f in $(echo a b c); do echo \"<$f>\"; done");

        Assert.Contains("foreach ($__psbash_lv0 in @(if ($null -eq ($__psbash_wf = [PsBash.Cmdlets.BashWordFields]::Words(($__psbash_wp = @(3, ($((@(Invoke-BashEcho a b c | ConvertTo-BashCapture -Join", result);
    }

    [Fact]
    public void Transpile_ForInBacktickCommandSub_WordSplitsToo()
    {
        var result = PsEmitter.Transpile("for f in `echo a b`; do echo $f; done");

        Assert.Contains("foreach ($__psbash_lv0 in @(if ($null -eq ($__psbash_wf = [PsBash.Cmdlets.BashWordFields]::Words(", result);
    }

    [Fact]
    public void Transpile_ForInQuotedCommandSub_StaysOneWordAndIsNotGlobbed()
    {
        // The regex in the quoted capture's `-replace '(\r?\n)+$'` once made the emitted TEXT look like a
        // glob (`?`), sending a quoted "$(cmd)" through Resolve-BashGlob.
        var result = PsEmitter.Transpile("for f in \"$(echo a b)\"; do echo \"<$f>\"; done");

        Assert.DoesNotContain("ConvertTo-BashWords", result);
        Assert.DoesNotContain("Resolve-BashGlob", result);
    }

    [Fact]
    public void Transpile_ForInMixedListWithCommandSub_FlattensAndKeepsLiterals()
    {
        var result = PsEmitter.Transpile("for f in x $(echo a b) y; do echo $f; done");

        Assert.Contains("foreach ($__psbash_lv0 in @('x'; @(if ($null -eq ($__psbash_wf = [PsBash.Cmdlets.BashWordFields]::Words(", result);
        Assert.Contains("; 'y')", result);
    }

    [Fact]
    public void Transpile_UnquotedCommandSubOperand_HoistsWordSplitArrayAndSplats()
    {
        // `printf '%s\n' $(echo a b)`: the substitution's text is word-split (and an empty result is
        // elided) exactly like an unquoted $var operand (RC-7).
        var result = PsEmitter.Transpile("printf '%s\\n' $(echo a b)");

        Assert.StartsWith("& { $__bashsplat0 = @(if ($null -eq ($__psbash_wf = [PsBash.Cmdlets.BashWordFields]::Words(($__psbash_wp = @(3, ($((@(Invoke-BashEcho a b | ConvertTo-BashCapture -Join", result);
        Assert.EndsWith("; Invoke-BashPrintf '%s\\n' @__bashsplat0 }", result);
    }

    [Fact]
    public void Transpile_QuotedCommandSubOperand_NotSplat()
    {
        var result = PsEmitter.Transpile("echo \"$(echo a b)\"");

        Assert.DoesNotContain("__bashsplat", result);
    }

    [Fact]
    public void Transpile_SplatOperandOnPipeTarget_ForwardsPipelineInputIntoTheBlock()
    {
        // A script block hands the stage's pipeline input to its `$input`, not to the command inside:
        // `printf … | grep $x` used to print nothing.
        var result = PsEmitter.Transpile("printf 'a\\nb\\n' | grep $x");

        Assert.Contains("| & { $__bashsplat0 = ", result);
        Assert.Contains("; $input | Invoke-BashGrep @__bashsplat0 }", result);
    }

    [Fact]
    public void Transpile_SplatOperandOnFirstStage_DoesNotReadInput()
    {
        var result = PsEmitter.Transpile("echo $x | cat");

        Assert.DoesNotContain("$input", result);
    }

    [Fact]
    public void Transpile_CommandSubInsideSplatPipeStage_DoesNotStealTheStageInput()
    {
        // The substitution body is its own pipeline: no `$input |` inside it.
        var result = PsEmitter.Transpile("echo a | grep $(echo b $y)")!;

        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result, @"\$input \|"));
    }

    [Theory]
    [InlineData(": > f", "$($global:LASTEXITCODE = 0; @() | Invoke-BashRedirect -Path f; if ($global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue } else { [void]$true })")]
    [InlineData(":>f", "$($global:LASTEXITCODE = 0; @() | Invoke-BashRedirect -Path f; if ($global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue } else { [void]$true })")]
    [InlineData("true >> f", "$($global:LASTEXITCODE = 0; @() | Invoke-BashRedirect -Path f -Append; if ($global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue } else { [void]$true })")]
    [InlineData("> f", "$($global:LASTEXITCODE = 0; @() | Invoke-BashRedirect -Path f; if ($global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue } else { [void]$true })")]
    public void Transpile_NoOpBuiltinWithRedirect_OpensTheTarget(string bash, string expected)
    {
        // bash opens (creates / truncates) a redirection target even when the command writes nothing.
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_NoOpBuiltin_StderrToNullSilencesOnlyTheTargetsAfterIt()
    {
        // Redirections apply left to right: `: 2>/dev/null > f` is quiet when f cannot be opened,
        // `: > f 2>/dev/null` reports first (bash opens f before the stderr redirection exists).
        var after = PsEmitter.Transpile(": 2>/dev/null > f");
        var before = PsEmitter.Transpile(": > f 2>/dev/null");

        Assert.Contains("Invoke-BashRedirect -Path f 2>$null;", after);
        Assert.DoesNotContain("-Path f 2>$null", before);
    }

    [Fact]
    public void Transpile_FalseWithRedirect_OpensTheTargetThenFails()
    {
        var result = PsEmitter.Transpile("false > f");

        Assert.StartsWith("$(@() | Invoke-BashRedirect -Path f; $global:LASTEXITCODE = 1;", result);
    }

    [Fact]
    public void Transpile_NoOpBuiltinWithTwoRedirects_OpensBothInOrder()
    {
        var result = PsEmitter.Transpile(": > a >> b");

        Assert.Contains("Invoke-BashRedirect -Path a; @() | Invoke-BashRedirect -Path b -Append;", result);
    }

    [Theory]
    [InlineData(": > /dev/null")]
    [InlineData(": 2>&1")]
    [InlineData("true >&2")]
    public void Transpile_NoOpBuiltinWithNonFileRedirect_TouchesNothing(string bash)
    {
        Assert.DoesNotContain("Invoke-BashRedirect", PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_BareRedirect_IsNotAnEmptyPipeElement()
    {
        // `> f` alone used to emit ` | Invoke-BashRedirect -Path f` — "An empty pipe element is not allowed".
        var result = PsEmitter.Transpile("> f");

        Assert.StartsWith("$($global:LASTEXITCODE = 0; @() | Invoke-BashRedirect -Path f;", result);
    }

    [Fact]
    public void Transpile_EnvPrefixOnPipeTarget_WrapsStageAndForwardsInput()
    {
        // The emitter used to drop `VAR=v` on every pipe-target stage: `seq 1 40 | COLUMNS=60 column`
        // ran `column` without COLUMNS.
        var result = PsEmitter.Transpile("seq 1 40 | COLUMNS=60 column");

        Assert.Equal(
            "Invoke-BashSeq 1 40 | & { $__saved_COLUMNS = $env:COLUMNS; [PsBash.Cmdlets.BashVariableStore]::TempExport('COLUMNS'); try { $env:COLUMNS = \"60\"; $input | Invoke-BashColumn } finally { [PsBash.Cmdlets.BashVariableStore]::EndTempExport(); $env:COLUMNS = $__saved_COLUMNS; } }",
            result);
    }

    [Fact]
    public void Transpile_EnvPrefixOnMiddleStage_LeavesOtherStagesPlain()
    {
        var result = PsEmitter.Transpile("echo x | FOO=1 env | grep FOO");

        Assert.Equal(
            "Invoke-BashEcho x | & { $__saved_FOO = $env:FOO; [PsBash.Cmdlets.BashVariableStore]::TempExport('FOO'); try { $env:FOO = \"1\"; $input | Invoke-BashEnv } finally { [PsBash.Cmdlets.BashVariableStore]::EndTempExport(); $env:FOO = $__saved_FOO; } } | Invoke-BashGrep FOO",
            result);
    }

    [Fact]
    public void Transpile_EnvPrefixOnNativePipeTarget_ConvertsInputInsideTheWrapper()
    {
        var result = PsEmitter.Transpile("echo x | FOO=1 python3");

        Assert.Contains("try { $env:FOO = \"1\"; $input | ConvertTo-BashNativeStdin 'python3' | Invoke-BashNative -PipedInput -- python3 }", result);
    }

    [Fact]
    public void Transpile_EnvPrefixOnFirstStage_KeepsTheStandaloneWrap()
    {
        // The first stage reads no pipe: unchanged (no `$input`).
        var result = PsEmitter.Transpile("FOO=1 env | grep FOO");

        Assert.DoesNotContain("$input", result);
        Assert.Contains("$__saved_FOO = $env:FOO; [PsBash.Cmdlets.BashVariableStore]::TempExport('FOO'); try {", result);
    }

    [Fact]
    public void Transpile_EnvPrefixOnTrueStage_ConsumesInputInsideTheWrapper()
    {
        var result = PsEmitter.Transpile("echo hi | FOO=1 true");

        Assert.Contains("$input | Out-Null; $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_WhileReadMultipleVars_BindsEveryVariable()
    {
        // `read a b` splits the line across BOTH: a=first field, b=the remainder.
        // Only the LAST name used to be bound, so `$a` stayed unset and `$b` got the
        // whole line. Oracle: `read a b` over "alpha beta gamma" -> a=alpha,
        // b="beta gamma".
        var result = PsEmitter.Transpile("while read -r a b; do echo \"$a\"; done < f");

        Assert.Contains("$__psbash_readf = [PsBash.Cmdlets.ReadFields]::Split($_, 2, $false); ", result);
        Assert.Contains("BashVariableStore]::Set('a', [string]($__psbash_readf[0]))", result);
        Assert.Contains("BashVariableStore]::Set('b', [string]($__psbash_readf[1]))", result);
    }

    [Theory]
    [InlineData("while IFS='|' read -r a b; do echo; done < f", "::Split($_, 2, $false, '|')")]
    [InlineData("while IFS=: read -r a b; do echo; done < f", "::Split($_, 2, $false, ")]
    [InlineData("while IFS=$sep read -r a b; do echo; done < f", "::Split($_, 2, $false, \"$env:sep\")")]
    [InlineData("while read a b; do echo; done < f", "::Split($_, 2, $true)")]
    public void Transpile_WhileRead_HandsItsIfsPrefixToTheSplitter(string bash, string expected)
    {
        // REGRESSION: a quoted or expanded separator was not a literal word and fell back to splitting on blanks.
        Assert.Contains(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_WhileReadSingleVar_KeepsTheDirectBinding()
    {
        // Guard the narrow claim: the one-variable form is unchanged (no split).
        var result = PsEmitter.Transpile("while read -r l; do echo \"$l\"; done < f");

        Assert.Contains("BashVariableStore]::Set('l', [string]([PsBash.Cmdlets.ReadFields]::One($_, $false)))", result);
        Assert.DoesNotContain("__psbash_readf", result);
    }

    [Fact]
    public void Transpile_ExtendedGlob_EmitsCaseSensitivePatternMatch()
    {
        var result = PsEmitter.Transpile("[[ $a == foo* ]]");

        // -like is case-INSENSITIVE; bash's [[ == ]] glob is not (`[[ FOOx == foo* ]]` is false).
        Assert.Equal("$(if (([PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($env:a, 'foo*'))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedLogicalAnd_EmitsAndOp()
    {
        var result = PsEmitter.Transpile("[[ -f file && -d dir ]]");

        Assert.Equal("$(if (((Test-BashPath \"file\" -PathType Leaf) -and (Test-BashPath \"dir\" -PathType Container))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedLogicalOr_EmitsOrOp()
    {
        var result = PsEmitter.Transpile("[[ $a == \"x\" || $b == \"y\" ]]");

        Assert.Equal("$(if ((([PsBash.Cmdlets.BashPatternMatch]::StringEquals($env:a, 'x')) -or ([PsBash.Cmdlets.BashPatternMatch]::StringEquals($env:b, 'y')))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedNotEquals_EmitsNegatedPatternMatch()
    {
        var result = PsEmitter.Transpile("[[ $a != \"bar\" ]]");

        Assert.Equal("$(if (((-not [PsBash.Cmdlets.BashPatternMatch]::StringEquals($env:a, 'bar')))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_TestBareStringLiterals_AreQuotedNotBarewords()
    {
        // Regression: `[ abc = abc ]` emitted `(abc -eq abc)` — bare `abc` ran as
        // a PowerShell command ("command not found"). Literal operands must be
        // single-quoted strings. Numeric operands stay bare for numeric compares.
        // `[ = ]` is plain case-sensitive equality (-ceq/-cne), never a pattern.
        Assert.Contains("'abc' -ceq 'abc'", PsEmitter.Transpile("[ abc = abc ]"));
        Assert.Contains("'abc' -cne 'xyz'", PsEmitter.Transpile("[ abc != xyz ]"));
        Assert.Contains("$env:x -ceq 'abc'", PsEmitter.Transpile("x=1; [ \"$x\" = abc ]"));
        Assert.Contains("(Invoke-BashTestInt (5)) -eq (Invoke-BashTestInt -Second (5))", PsEmitter.Transpile("[ 5 -eq 5 ]"));   // strict decimal operands
    }

    [Fact]
    public void Transpile_TestBareLiteral_ZeroLength()
        => Assert.Contains("[string]::IsNullOrEmpty('abc')", PsEmitter.Transpile("[ -z abc ]"));

    [Fact]
    public void Transpile_ExtendedLessThan_EmitsStringCompare()
    {
        var result = PsEmitter.Transpile("[[ $a < $b ]]");

        Assert.Equal("$(if (([string]::Compare($env:a, $env:b, [System.StringComparison]::Ordinal) -lt 0)) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedGreaterThan_EmitsStringCompare()
    {
        var result = PsEmitter.Transpile("[[ $a > $b ]]");

        Assert.Equal("$(if (([string]::Compare($env:a, $env:b, [System.StringComparison]::Ordinal) -gt 0)) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedNumericLt_StillEmitsLt()
    {
        var result = PsEmitter.Transpile("[[ $a -lt $b ]]");

        Assert.Equal("$(if (($(if ($null -ne ($__psbash_al = Invoke-BashArith ([string]($env:a)) -Label '[[') -and $null -ne ($__psbash_ar = Invoke-BashArith ([string]($env:b)) -Label '[[')) { [long]$__psbash_al -lt [long]$__psbash_ar } else { $false }))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_ExtendedNumericGt_StillEmitsGt()
    {
        var result = PsEmitter.Transpile("[[ $a -gt $b ]]");

        Assert.Equal("$(if (($(if ($null -ne ($__psbash_al = Invoke-BashArith ([string]($env:a)) -Label '[[') -and $null -ne ($__psbash_ar = Invoke-BashArith ([string]($env:b)) -Label '[[')) { [long]$__psbash_al -gt [long]$__psbash_ar } else { $false }))) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1 })", result);
    }

    [Fact]
    public void Transpile_IfCdThen_UsesSubexpressionForMultiStatementCondition()
    {
        // Regression: `cd` emits a multi-statement block, which `[void](...)` (grouping parens)
        // cannot hold — `if cd /tmp; then …` was unparseable ("Missing closing ')'"). The
        // condition now runs as statements BEFORE the test, so the list needs no wrapper at all.
        var result = PsEmitter.Transpile("if cd /tmp; then echo ok; fi");
        Assert.StartsWith("$__psbash_cd_target = '/tmp'; ", result);
        Assert.EndsWith("; if ($global:LASTEXITCODE -eq 0) { Invoke-BashEcho ok } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_AwkFieldSepExplicitlyQuoted_EmitsSingleStringNotArray()
    {
        // Regression: `awk -F"," …` — the word -F"," (a bare -F literal adjacent to a
        // double-quoted comma) must emit ONE single-quoted argument '-F,'. The old
        // re-wrap produced "-F",", which PowerShell parses as the two-element array
        // @('-F',''), corrupting the flag.
        var result = PsEmitter.Transpile("echo x | awk -F\",\" '{print $1}'");
        Assert.Contains("Invoke-BashAwk '-F,'", result);
        Assert.DoesNotContain("\"-F\",\"", result);
    }

    [Fact]
    public void Transpile_StandaloneFileTestWithOr_EmitsVoidWrapped()
    {
        var result = PsEmitter.Transpile("[ -f file ] || echo no");

        Assert.Equal("$(if ((Test-BashPath \"file\" -PathType Leaf)) { $global:LASTEXITCODE = 0 } else { $global:LASTEXITCODE = 1; Write-Error '' -ErrorAction SilentlyContinue }) || Invoke-BashEcho no", result);
    }

    [Fact]
    public void Transpile_ForInWords_EmitsForeach()
    {
        var result = PsEmitter.Transpile("for x in a b c; do echo $x; done");

        Assert.Equal("$__psbash_iter = 0; :__psbash_l0 foreach ($__psbash_lv0 in 'a','b','c') { $__psbash_iter = 1; [PsBash.Cmdlets.BashVariableStore]::Set('x', [string]($__psbash_lv0)); Invoke-BashEcho $env:x }; if ($__psbash_iter -eq 0) { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_ForInNumbers_EmitsForeach()
    {
        var result = PsEmitter.Transpile("for i in 1 2 3; do echo $i; done");

        Assert.Equal("$__psbash_iter = 0; :__psbash_l0 foreach ($__psbash_lv0 in '1','2','3') { $__psbash_iter = 1; [PsBash.Cmdlets.BashVariableStore]::Set('i', [string]($__psbash_lv0)); Invoke-BashEcho $env:i }; if ($__psbash_iter -eq 0) { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_ForInGlob_EmitsConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("for f in *.txt; do cat $f; done");

        // ConvertTo-BashGlob: the shell's pathname expansion (relative names, no hidden files,
        // sorted); an unmatched glob falls back to the literal word so the loop still runs
        // once — bash nullglob is OFF by default.
        Assert.Equal("$global:__BashFailGlob = $false; $__psbash_iter = 0; :__psbash_l0 foreach ($__psbash_lv0 in @(ConvertTo-BashGlob '*.txt')) { $__psbash_iter = 1; [PsBash.Cmdlets.BashVariableStore]::Set('f', [string]($__psbash_lv0)); Invoke-BashCat $env:f }; if (-not $global:__BashFailGlob) { if ($__psbash_iter -eq 0) { $global:LASTEXITCODE = 0 } }", result);
    }

    [Fact]
    public void Transpile_ForInSingleNonMatchingGlob_FallsBackToLiteralWordViaConvertToBashGlob()
    {
        // bash: `for f in *.xyz` with no match iterates ONCE with the literal
        // word `*.xyz` (nullglob off). Resolve-Path would error + yield nothing
        // (zero iterations). ConvertTo-BashGlob returns the literal on no-match.
        var result = PsEmitter.Transpile("for f in *.xyz; do echo $f; done");

        Assert.Contains("foreach ($__psbash_lv0 in @(ConvertTo-BashGlob '*.xyz'))", result);
        Assert.DoesNotContain("Resolve-Path", result);
    }

    [Fact]
    public void Transpile_ForInMixedGlobList_FlattensEachGlobWordIndependently()
    {
        // A single non-matching glob/literal must NOT nuke the rest of the list: every glob word
        // expands on its own into one flat list, so `a.txt` and `missing.xyz` survive even when
        // `*.log` matches nothing.
        var result = PsEmitter.Transpile("for f in a.txt *.log missing.xyz; do echo $f; done");

        Assert.Contains("foreach ($__psbash_lv0 in @('a.txt'; @(ConvertTo-BashGlob '*.log'); 'missing.xyz'))", result);
        Assert.DoesNotContain("Resolve-Path", result);
    }

    [Fact]
    public void Transpile_ForImplicitArgs_EmitsArgsIteration()
    {
        var result = PsEmitter.Transpile("for x; do echo \"$x\"; done");

        // $(if ...) subexpression — a bare (if ...) is parsed by PowerShell as an
        // invocation of a command named "if" and fails at runtime; the subexpression
        // operator is required for the implicit-$@ iteration to actually run.
        Assert.Equal("$__psbash_iter = 0; :__psbash_l0 foreach ($__psbash_lv0 in $(if ($null -ne $global:BashPositional) { $global:BashPositional } else { $args })) { $__psbash_iter = 1; [PsBash.Cmdlets.BashVariableStore]::Set('x', [string]($__psbash_lv0)); Invoke-BashEcho \"$env:x\" }; if ($__psbash_iter -eq 0) { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_ForArith_EmitsCStyleFor()
    {
        var result = PsEmitter.Transpile("for ((i=0; i<10; i++)); do echo $i; done");

        // The condition is evaluated through Invoke-BashArith (like a standalone
        // (( … )) condition) rather than the old naive </> string-replace, so the
        // full C operator set — including << / >> shifts — is honored. See
        // Transpile_ForArith_ShiftOperatorInCondition_NotShredded.
        // Each clause records whether it failed: a failed init, condition or step ends the loop with status 1.
        Assert.Equal("$__psbash_fst0 = 0; $__psbash_afe0 = $false; :__psbash_l0 for ($__psbash_afe0 = @(Invoke-BashArith 'i=0' -Label '((').Count -eq 0; -not $__psbash_afe0 -and ((@($__psbash_afe0v = @(Invoke-BashArith 'i<10' -Label '(('); $__psbash_afe0 = $__psbash_afe0v.Count -eq 0; $__psbash_afe0v) -ne 0)); $__psbash_afe0 = @(Invoke-BashArith 'i++' -Label '((').Count -eq 0) { $__psbash_fst0 = 0; Invoke-BashEcho $env:i; $__psbash_fst0 = $global:LASTEXITCODE }; $global:LASTEXITCODE = $__psbash_fst0; if ($__psbash_afe0) { $global:LASTEXITCODE = 1 }", result);

    }

    // Regression: TranslateArithCondition string-replaced < and > unconditionally,
    // shredding the << and >> shift operators — `i < (n<<1)` became
    // `[int]$env:n -lt -lt 1`, an invalid PowerShell parse. Routing the clause
    // through Invoke-BashArith keeps the shift intact and produces parseable PS.
    [Fact]
    public void Transpile_ForArith_ShiftOperatorInCondition_NotShredded()
    {
        var result = PsEmitter.Transpile("for ((i=0; i < (n<<1); i++)); do echo $i; done");

        Assert.Contains("@(Invoke-BashArith 'i < (n<<1)' -Label '((');", result);
        Assert.DoesNotContain("-lt -lt", result);
    }

    [Fact]
    public void Transpile_ForIn_LoopVarIsTheShellVariable()
    {
        var result = PsEmitter.Transpile("for i in 1 2 3; do echo $i; done");

        // The iteration variable is private; each pass sets the shell variable, its one storage, which the body and
        // the functions it calls read (environment-model.md section 8). A PowerShell `$i` beside it was a second
        // storage a callee read in place of its own `local i`.
        Assert.Contains("foreach ($__psbash_lv0 in", result);
        Assert.Contains("[PsBash.Cmdlets.BashVariableStore]::Set('i', [string]($__psbash_lv0)); Invoke-BashEcho $env:i", result);
        Assert.DoesNotContain("foreach ($i ", result);
    }

    // ANSI-C quoting ($'...') — transpile-level coverage. The differential
    // unicode roundtrip is quarantined (host non-UTF-8 stdout, Dart z0GXccJmhX2H),
    // so the \u expansion is asserted here where there is no console-encoding
    // dependency.
    [Fact]
    public void Transpile_AnsiCUnicodeEscape_ExpandsToLiteralChar()
    {
        var result = PsEmitter.Transpile("echo $'caf\\u00e9'");

        Assert.Equal("Invoke-BashEcho 'café'", result);
    }

    [Fact]
    public void Transpile_AnsiCHexEscape_ExpandsToLiteralChar()
    {
        var result = PsEmitter.Transpile("echo $'\\x41\\x42'");

        Assert.Equal("Invoke-BashEcho 'AB'", result);
    }

    [Fact]
    public void Transpile_AnsiCInjection_StaysSingleQuotedLiteral()
    {
        // Directive 12: a command-sub-looking payload inside $'...' must emit as a
        // single-quoted PS literal, never as an executable subexpression.
        var result = PsEmitter.Transpile("echo $'$(echo PWN)'");

        Assert.Equal("Invoke-BashEcho '$(echo PWN)'", result);
    }

    [Fact]
    public void Transpile_AdjacentSingleThenDouble_FlattensToOneArg()
    {
        var result = PsEmitter.Transpile("echo 'hello'\"world\"");

        Assert.Equal("Invoke-BashEcho \"helloworld\"", result);
    }

    [Fact]
    public void Transpile_ForIn_SimilarVarNameNotClobbered()
    {
        // $idx is an ordinary variable, $i the loop variable. The loop-var reference must not clobber $idx. With RC-7,
        // $idx is routed through the word-split splat while $i (one list item) is not split.
        var result = PsEmitter.Transpile("for i in 1 2; do echo $idx $i; done");

        Assert.Contains("$env:idx", result);
        Assert.Contains("Invoke-BashEcho @__bashsplat0 $env:i", result);
        Assert.DoesNotContain("$env:idx = ", result);
    }

    [Fact]
    public void Transpile_WhileTrue_EmitsWhileLoop()
    {
        var result = PsEmitter.Transpile("while true; do echo hi; done");

        Assert.Equal(":__psbash_l0 while ($true) { $global:LASTEXITCODE = 0; Invoke-BashEcho hi }", result);
    }

    [Fact]
    public void Transpile_WhileCmd_EmitsWhileLoop()
    {
        var result = PsEmitter.Transpile("while cmd; do body; done");

        Assert.Equal("$__psbash_wst0 = 0; :__psbash_l0 while ($true) { cmd; if ($global:LASTEXITCODE -ne 0) { $global:LASTEXITCODE = $__psbash_wst0; break }; $__psbash_wst0 = 0; body; $__psbash_wst0 = $global:LASTEXITCODE }", result);
    }

    [Fact]
    public void Transpile_UntilCmd_EmitsNegatedWhileLoop()
    {
        var result = PsEmitter.Transpile("until cmd; do body; done");

        Assert.Equal("$__psbash_wst0 = 0; :__psbash_l0 while ($true) { cmd; if ($global:LASTEXITCODE -eq 0) { $global:LASTEXITCODE = $__psbash_wst0; break }; $__psbash_wst0 = 0; body; $__psbash_wst0 = $global:LASTEXITCODE }", result);
    }

    [Fact]
    public void Transpile_WhileReadLine_EmitsLabelledRecordAndLineLoops()
    {
        var result = PsEmitter.Transpile("while read line; do echo $line; done");

        // A real two-level labelled loop (one line per pass from the shared stdin cursor, the one a `read` in the body
        // advances too), not a ForEach-Object pipeline: a PS `break` inside ForEach-Object unwound the WHOLE script.
        // The read var is bound by assigning the shell variable (not a text rewrite of $line -> $_, which clobbered
        // literals); at end of input it is set to "" as bash's failing `read` does, which a `break` (to the outer
        // label) skips.
        Assert.Equal(
            ":__psbash_l0 do { $__psbash_rest = ''; :__psbash_l0r while ($null -ne ($__psbash_rec0 = [PsBash.Cmdlets.SharedStdinLine]::NextEscaped($global:__BashStdIn, [ref]$__psbash_rest))) { :__psbash_lc0 foreach ($_ in @($__psbash_rec0)) { $global:LASTEXITCODE = 0; [PsBash.Cmdlets.BashVariableStore]::Set('line', [string]([PsBash.Cmdlets.ReadFields]::One($_, $true))); Invoke-BashEcho $env:line } }; [PsBash.Cmdlets.BashVariableStore]::Set('line', [string]([PsBash.Cmdlets.ReadFields]::One($__psbash_rest, $true))); } while ($false)",
            result);
    }

    // Oracle: a lone read variable has IFS whitespace trimmed (`while read l` -> "s1" for "  s1  "); `IFS= read` keeps it.
    [Fact]
    public void Transpile_WhileReadLine_IfsEmptyKeepsTheLineAndDelimiterReadsRecords()
    {
        Assert.Contains("BashVariableStore]::Set('line', [string]($_));", PsEmitter.Transpile("while IFS= read -r line; do echo $line; done")!);
        Assert.DoesNotContain("foreach ($_ in @((", PsEmitter.Transpile("while read -r -d '' line; do echo $line; done")!);
    }

    [Fact]
    public void Transpile_WhileReadLine_PreservesReadVarInsideSingleQuotedLiteral()
    {
        // Regression (#6): the old $line -> $_ text rewrite clobbered the name inside
        // single-quoted PS literals. A bash '... $line ...' must stay literal (bash
        // prints it verbatim), so the emitted single-quoted string must be untouched.
        var result = PsEmitter.Transpile("while read line; do echo 'lit=$line'; done");

        Assert.Contains("BashVariableStore]::Set('line', [string]([PsBash.Cmdlets.ReadFields]::One($_, $true)));", result);
        Assert.Contains("'lit=$line'", result);   // literal preserved, NOT rewritten to $_
        Assert.DoesNotContain("'lit=$_'", result);
    }

    [Fact]
    public void Transpile_WhileReadLine_DoesNotReplaceSimilarVarNames()
    {
        var result = PsEmitter.Transpile("while read line; do echo $liner $line; done");

        Assert.Contains("$env:liner", result);
        Assert.Contains("$_", result);
    }

    [Fact]
    public void Transpile_WhileFileTest_EmitsWhileWithTestPath()
    {
        var result = PsEmitter.Transpile("while [ -f file ]; do echo yes; done");

        Assert.Equal("$__psbash_wst0 = 0; :__psbash_l0 while ($true) { if (-not ((($global:LASTEXITCODE = [int](-not (Test-BashPath \"file\" -PathType Leaf))) -eq 0))) { $global:LASTEXITCODE = $__psbash_wst0; break }; $__psbash_wst0 = 0; Invoke-BashEcho yes; $__psbash_wst0 = $global:LASTEXITCODE }", result);
    }

    [Fact]
    public void Transpile_UntilFileTest_EmitsNegatedWhileWithTestPath()
    {
        var result = PsEmitter.Transpile("until [ -f file ]; do sleep 1; done");

        Assert.Equal("$__psbash_wst0 = 0; :__psbash_l0 while ($true) { if ((($global:LASTEXITCODE = [int](-not (Test-BashPath \"file\" -PathType Leaf))) -eq 0)) { $global:LASTEXITCODE = $__psbash_wst0; break }; $__psbash_wst0 = 0; Invoke-BashSleep 1; $__psbash_wst0 = $global:LASTEXITCODE }", result);
    }

    [Fact]
    public void Transpile_WhileMultipleBodyCommands_EmitsAll()
    {
        var result = PsEmitter.Transpile("while true; do echo a; echo b; done");

        Assert.Equal(":__psbash_l0 while ($true) { $global:LASTEXITCODE = 0; Invoke-BashEcho a; Invoke-BashEcho b }", result);
    }

    [Fact]
    public void Transpile_SimpleCase_EmitsSwitch()
    {
        var result = PsEmitter.Transpile("case $x in a) echo a;; b) echo b;; esac");

        Assert.Equal("switch ($env:x) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'a') } { Invoke-BashEcho a; break } { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'b') } { Invoke-BashEcho b; break } default { $global:LASTEXITCODE = 0 } }", result);
    }

    [Fact]
    public void Transpile_CaseMultiplePatterns_EmitsSeparateClauses()
    {
        var result = PsEmitter.Transpile("case $x in a|b) echo ab;; esac");

        Assert.Equal("switch ($env:x) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'a') } { Invoke-BashEcho ab; break } { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'b') } { Invoke-BashEcho ab; break } default { $global:LASTEXITCODE = 0 } }", result);
    }

    [Fact]
    public void Transpile_CaseExtGlobArm_MatchesEveryArmAsAnchoredRegex()
    {
        // PowerShell wildcards have no extglob; every arm (extglob or not — `x*` too) is its canonical pattern text,
        // matched case-sensitively by the one compiler (BashPatternMatch), tested in bash's order (`*)` = { $true }).
        var result = PsEmitter.Transpile("case $x in @(a|b)) echo ab;; x*) echo x;; *) echo other;; esac");

        Assert.Equal("switch ($env:x) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, '@(a|b)') } { Invoke-BashEcho ab; break } { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'x*') } { Invoke-BashEcho x; break } { $true } { Invoke-BashEcho other; break } default { $global:LASTEXITCODE = 0 } }", result);
    }

    [Theory]
    [InlineData("[[ $x == @(a|b) ]]", "[PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($env:x, '@(a|b)')")]
    [InlineData("[[ $x != !(*.log) ]]", "-not [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($env:x, '!(*.log)')")]
    [InlineData("[[ $x == 'v'@(1|2) ]]", "MatchesPattern($env:x, 'v@(1|2)')")]
    public void Transpile_DoubleBracketExtGlobRhs_EmitsAnchoredRegexMatch(string bash, string fragment)
        => Assert.Contains(fragment, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_ExtGlobArmWithExpansion_IsARunTimePattern()
    {
        // `$c1` inside @( ) is the variable's value, not the text "$c1": the operators stay pattern text, each arm
        // is spliced in at run time.
        var result = PsEmitter.Transpile("[[ $x == --@($c1|$c2) ]]");
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($env:x, ('' + '--@(' + (($env:c1)) + '|' + (($env:c2)) + ')'))", result);
        Assert.DoesNotContain("\\$c1", result);
    }

    [Theory]
    [InlineData("[ -n $a ]")]
    [InlineData("[ $e = '' ]")]
    [InlineData("[ x$v = y ]")]
    [InlineData("[ \\( $a \\) ]")]
    [InlineData("[ a '<' b ]")]
    [InlineData("[ -z '>' -- ]")]
    public void Transpile_BracketWithUnquotedExpansion_SplitsWordsAtRunTime(string bash)
    {
        // `[` is a command: an unquoted expansion splits (an empty one is no word) before test sees it, so with a
        // empty `[ -n $a ]` is `[ -n ]` (true). The word list goes to the runtime test evaluator.
        var result = PsEmitter.Transpile(bash);
        Assert.Contains("$__psbT = @(", result);
        Assert.Contains("Invoke-BashTest @__psbT", result);
    }

    [Theory]
    [InlineData("[ $# -eq 0 ]")]
    [InlineData("[ \"$a\" = b ]")]
    [InlineData("[[ -n $a ]]")]
    public void Transpile_BracketWithoutSplittingWords_StaysStatic(string bash)
        => Assert.DoesNotContain("Invoke-BashTest @__psbT", PsEmitter.Transpile(bash));

    [Theory]
    [InlineData("[[ x{1,2} == y ]]")]
    [InlineData("[[ x\\{1,2} == y ]]")]
    public void Transpile_TestOperandWithBraces_IsSingleQuotedText(string bash)
        => Assert.Contains("MatchesPattern('x{1,2}',", PsEmitter.Transpile(bash));

    [Theory]
    [InlineData("@($a|b)", new[] { "@(", "$a", "|", "b", ")" })]
    [InlineData("!(x-@(l|s)-'o|p')", new[] { "!(", "x-", "@(", "l", "|", "s", ")", "-'o|p'", ")" })]
    [InlineData("@($(echo a|b)|\"c)\"|[|)])", new[] { "@(", "$(echo a|b)", "|", "\"c)\"", "|", "[|)]", ")" })]
    public void SplitExtglob_KeepsQuotesSubstitutionsAndBracketsInsideAnArm(string pattern, string[] expected)
        => Assert.Equal(expected, PsEmitter.SplitExtglob(pattern).Select(p => p.Text).ToArray());

    [Fact]
    public void Transpile_DoubleBracketPlainGlobRhs_IsCaseSensitivePatternMatchNotLike()
    {
        // -like is case-INSENSITIVE (`[[ ABC == a* ]]` matched); the RHS glob goes to the case-sensitive compiler.
        var result = PsEmitter.Transpile("[[ $x == a* ]]");
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($env:x, 'a*')", result);
        Assert.DoesNotContain("-like", result);
    }

    [Fact]
    public void Transpile_CaseDefaultStar_EmitsDefault()
    {
        var result = PsEmitter.Transpile("case $x in a) echo a;; *) echo other;; esac");

        Assert.Equal("switch ($env:x) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'a') } { Invoke-BashEcho a; break } { $true } { Invoke-BashEcho other; break } default { $global:LASTEXITCODE = 0 } }", result);
    }

    [Fact]
    public void Transpile_CaseFallThrough_RunsNextArmBody()
    {
        // `;&` = fall through: matching `a` runs `echo a` AND the next arm's
        // `echo b`. PowerShell switch has no clause fall-through, so the next
        // body is inlined into the matched clause.
        var result = PsEmitter.Transpile("case $x in a) echo a ;& b) echo b;; esac");

        Assert.Equal(
            "switch ($env:x) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'a') } { Invoke-BashEcho a; Invoke-BashEcho b; break } { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'b') } { Invoke-BashEcho b; break } default { $global:LASTEXITCODE = 0 } }",
            result);
    }

    [Fact]
    public void Transpile_Select_SaysNotSupported()
    {
        var result = PsEmitter.Transpile("select x in a b c; do echo $x; done");

        Assert.Equal(PsBuild.NotSupported("select"), result);
    }

    [Fact]
    public void Transpile_SelectInScript_OtherStatementsStillEmit()
    {
        // select does not abort the whole transpile: it says it is not supported and the surrounding commands still emit.
        var result = PsEmitter.Transpile("echo before; select x in a; do echo $x; done; echo after");

        Assert.Contains("Invoke-BashEcho before", result);
        Assert.Contains("Invoke-BashEcho after", result);
        Assert.Contains(PsBuild.NotSupported("select"), result);
    }

    [Fact]
    public void Transpile_CaseContinueTest_EmitsOwnBodyOnly()
    {
        // `;;&` (continue testing) emits just the arm's own body, no break —
        // PowerShell switch's default no-break behavior continues testing
        // subsequent clauses (the bash ;;& semantic for non-overlapping patterns).
        var result = PsEmitter.Transpile("case $x in a) echo a ;;& b) echo b;; esac");

        // The ;;& arm 'a' emits no break (continue testing); the trailing ;; arm 'b' does.
        Assert.Equal(
            "switch ($env:x) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'a') } { Invoke-BashEcho a } { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'b') } { Invoke-BashEcho b; break } default { $global:LASTEXITCODE = 0 } }",
            result);
    }

    [Fact]
    public void Transpile_CaseChainedFallThrough_InlinesAllChainedBodies()
    {
        // `;&` -> `;&` -> `;;`: matching `a` runs a, b, AND c.
        var result = PsEmitter.Transpile("case $x in a) echo a ;& b) echo b ;& c) echo c;; esac");

        Assert.Equal(
            "switch ($env:x) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'a') } { Invoke-BashEcho a; Invoke-BashEcho b; Invoke-BashEcho c; break } { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'b') } { Invoke-BashEcho b; Invoke-BashEcho c; break } { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'c') } { Invoke-BashEcho c; break } default { $global:LASTEXITCODE = 0 } }",
            result);
    }

    [Fact]
    public void Transpile_NestedCase_EmitsNestedSwitch()
    {
        var result = PsEmitter.Transpile(
            "case $x in a) case $y in b) echo b;; esac;; esac");

        Assert.Equal(
            "switch ($env:x) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'a') } { switch ($env:y) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, 'b') } { Invoke-BashEcho b; break } default { $global:LASTEXITCODE = 0 } }; break } default { $global:LASTEXITCODE = 0 } }",
            result);
    }

    [Fact]
    public void Transpile_CaseWithGlobPattern_EmitsWildcard()
    {
        var result = PsEmitter.Transpile("case $f in *.txt) echo text;; *) echo other;; esac");

        Assert.Equal(
            "switch ($env:f) { { [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($_, '*.txt') } { Invoke-BashEcho text; break } { $true } { Invoke-BashEcho other; break } default { $global:LASTEXITCODE = 0 } }",
            result);
    }

    // Helper constant for the save/restore preamble and epilogue added around every
    // function body so that recursive calls each see their own positional args.
    // The wrapper every function gets (positional save/restore, variable-context depth), as PsBuild builds it.
    private static readonly string FnPre = PsBuild.FunctionPrologue.TrimStart();
    private static readonly string FnPost = PsBuild.FunctionEpilogue.TrimEnd();

    [Fact]
    public void Transpile_FunctionKeywordForm_EmitsPsFunction()
    {
        var result = PsBuildTestText.StripFunctionSource(PsEmitter.Transpile("function greet { echo hello; }")!);

        Assert.Equal($"function greet {{ {FnPre}Invoke-BashEcho hello{FnPost} }}", result);
    }

    [Fact]
    public void Transpile_FunctionParensForm_EmitsPsFunction()
    {
        var result = PsBuildTestText.StripFunctionSource(PsEmitter.Transpile("greet() { echo hello }")!);

        Assert.Equal($"function greet {{ {FnPre}Invoke-BashEcho hello{FnPost} }}", result);
    }

    [Fact]
    public void Transpile_FunctionParensWithSpace_EmitsPsFunction()
    {
        var result = PsBuildTestText.StripFunctionSource(PsEmitter.Transpile("greet () { echo hello }")!);

        Assert.Equal($"function greet {{ {FnPre}Invoke-BashEcho hello{FnPost} }}", result);
    }

    [Fact]
    public void Transpile_FunctionWithLocalVars_EmitsLocalAssignment()
    {
        var result = PsEmitter.Transpile("function add { local result=42; echo $result }");

        // A scalar local is dynamically scoped: it lives in the shell variable, parked on the first `local`
        // and put back when the function ends, so a function it calls reads the local value.
        Assert.Contains("if ($null -eq $__lsd_result) { $__lsd_result = @{ v = $env:result } }; [void]"
            + PsBuild.DeclareLocal("result") + "; $env:result = \"42\"", result);
        Assert.Contains("finally { if ($null -ne $__lsd_result) { " + PsBuild.RestoreLocal("result") + " }", result);
        Assert.DoesNotContain("$result = ", result);
    }

    [Fact]
    public void Transpile_UnsetLocal_LeavesTheVariableUnset()
    {
        // Unset unless a temp binding (`y=t f`) is in force; the frame stack decides at run time (VarFrameStackTests).
        var result = PsEmitter.Transpile("f() { local y; echo done; }");
        Assert.Contains("$env:y = " + PsBuild.DeclareLocal("y"), result);
    }

    [Fact]
    public void Transpile_LocalArray_StaysLexical()
    {
        var result = PsEmitter.Transpile("f() { local a=(1 2); echo done; }");
        Assert.DoesNotContain("__lsd_a", result);
    }

    [Fact]
    public void Transpile_FunctionCallingFunction_EmitsNestedCalls()
    {
        var result = PsBuildTestText.StripFunctionSource(PsEmitter.Transpile(
            "function greet { echo hello; }; function main { greet; }")!);

        Assert.Equal(
            // A call to a function this text defines records its line (the callee's BASH_LINENO / caller).
            $"function greet {{ {FnPre}Invoke-BashEcho hello{FnPost} }}; function main {{ {FnPre}{PsBuild.SetCallLine(1)}greet{FnPost} }}",
            result);
    }

    [Fact]
    public void Transpile_FunctionWithMultilineBody_EmitsFunction()
    {
        var result = PsBuildTestText.StripFunctionSource(PsEmitter.Transpile("function setup {\n  echo start\n  echo end\n}")!);

        Assert.Equal($"function setup {{ {FnPre}Invoke-BashEcho start; Invoke-BashEcho end{FnPost} }}", result);
    }

    /// <summary>
    /// DART-ccPtGZB92fur: recursive function must save/restore $global:BashPositional
    /// so inner frames see their own args, not the outer frame's.
    /// The function body must wrap with: save -> set from $args -> try{body}finally{restore}.
    /// </summary>
    [Fact]
    public void Transpile_Function_SavesAndRestoresBashPositionalAroundBody()
    {
        var result = PsBuildTestText.StripFunctionSource(PsEmitter.Transpile("f() { echo \"$1\"; }")!);

        var expected = $"function f {{ {FnPre}Invoke-BashEcho \"$(if ($null -ne $global:BashPositional) {{ $global:BashPositional[0] }} else {{ $args[0] }})\"{FnPost} }}";
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Transpile_SimpleSubshell_EmitsScriptBlockInvocation()
    {
        var result = PsEmitter.Transpile("(Invoke-BashEcho hello; Invoke-BashEcho world)");

        Assert.Equal(Sub("Invoke-BashEcho hello; Invoke-BashEcho world"), result);
    }

    [Fact]
    public void Transpile_BraceGroup_EmitsInline()
    {
        var result = PsEmitter.Transpile("{ Invoke-BashEcho hello; Invoke-BashEcho world; }");

        Assert.Equal("Invoke-BashEcho hello; Invoke-BashEcho world", result);
    }

    [Fact]
    public void Transpile_SubshellWithRedirect_EmitsBashRedirect()
    {
        var result = PsEmitter.Transpile("(echo hello) > out.txt");

        // The subshell scope is `& { }` — an expression, so it heads the redirect pipe directly
        // (a bare try/finally statement could not: "An empty pipe element is not allowed").
        Assert.Equal(Sub("Invoke-BashEcho hello") + " | Invoke-BashRedirect -Path out.txt", result);
    }

    [Fact]
    public void Transpile_NestedSubshells_EmitsNestedBlocks()
    {
        var result = PsEmitter.Transpile("(echo a; (echo b))");

        // Nesting: each level is its own `& { }` child scope, so its `$__psbash_ss` snapshot and
        // `$__psbash_subshell_pop` temp are per level — the inner restore can never clobber the outer's.
        Assert.Equal(Sub("Invoke-BashEcho a; " + Sub("Invoke-BashEcho b")), result);
    }

    [Fact]
    public void Transpile_SubshellCdIsolation_EmitsPushdPopd()
    {
        var result = PsEmitter.Transpile("(cd /tmp && pwd) && pwd");

        // The subshell is a chain OPERAND, so it must be wrapped in `$( … )`.
        // `&&` / `||` are pipeline-chain operators and require a pipeline; the
        // previous bare `try { … } finally { … } && …` was not parseable
        // PowerShell at all ("Unexpected token '&&'"), which this assertion used
        // to pin. Same reason `while` / `case` operands are wrapped.
        Assert.StartsWith("$(& { $__psbash_ss = ", result);
        Assert.Contains("try { $($__psbash_cd_target = '/tmp'", result);
        Assert.Contains("&& Invoke-BashPwd } catch [PsBash.Cmdlets.BashParamErrorException] { ", result);
        Assert.EndsWith("Set-PSDebug -Off } }"
            + " } }); " + PsBuild.SignalFailIfNonZero() + " && Invoke-BashPwd", result);
    }

    [Theory]
    // A compound command emits a PowerShell STATEMENT, which cannot be a
    // pipeline-chain operand: `cmd || switch (…) {…}` and `cmd && while (…) {…}`
    // were both parse errors that broke the whole file.
    [InlineData("true || case $x in a) echo a;; esac", "|| $(switch")]
    [InlineData("true && while false; do echo x; done", "&& $(")]
    [InlineData("true || (echo a)", "|| $(& { $__psbash_ss")]
    public void Transpile_CompoundCommandInAndOrChain_IsWrappedInSubexpression(
        string bash, string expected)
    {
        Assert.Contains(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_SetDashDash_EmitsBashPositional()
    {
        var result = PsEmitter.Transpile("set -- a b c");

        Assert.Equal("$global:BashPositional = @('a', 'b', 'c')" + "; " + PsBuild.SetStatus(0), result);
    }

    [Fact]
    public void Transpile_SetDashDashEmpty_EmitsEmptyPositional()
    {
        var result = PsEmitter.Transpile("set --");

        Assert.Equal("$global:BashPositional = @()" + "; " + PsBuild.SetStatus(0), result);
    }

    // kill is on OrderedArgCommands: `-PIPE` bare prefix-matched the -PipelineVariable common parameter ("kill: usage").
    [Fact]
    public void Transpile_KillSignalWord_IsSingleQuoted()
        => Assert.Equal("Invoke-BashKill '-PIPE' 123", PsEmitter.Transpile("kill -PIPE 123"));

    [Fact]
    public void Transpile_Background_EmitsInvokeBashBackground()
    {
        var result = PsEmitter.Transpile("sleep 0.1 & echo hello");

        Assert.Equal("Invoke-BashBackground -Live { Invoke-BashSleep '0.1' } -Text 'sleep 0.1'; Invoke-BashEcho hello", result);
    }

    // $(( )) value context now routes to the runtime bash-arithmetic evaluator
    // (Invoke-BashArith) instead of a verbatim PowerShell $( ) subexpression. The
    // old emission mistranslated almost every non-trivial operator (integer /,
    // **, bitwise/shift, 1/0 comparisons) — see BashArithTests for the oracle
    // values. The evaluator resolves bare variables itself, so no $env: prefix.
    [Fact]
    public void Transpile_ArithSub_BasicAddition()
    {
        var result = PsEmitter.Transpile("echo $((x + 1))");
        Assert.Equal(PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith 'x + 1')")), result);
    }

    [Fact]
    public void Transpile_ArithSub_LiteralAddition()
    {
        var result = PsEmitter.Transpile("echo $((2 + 3))");
        Assert.Equal(PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith '2 + 3')")), result);
    }

    [Fact]
    public void Transpile_ArithSub_Multiplication()
    {
        var result = PsEmitter.Transpile("echo $((x * y))");
        Assert.Equal(PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith 'x * y')")), result);
    }

    [Fact]
    // Standalone (( expr )) now evaluates via the bash-arithmetic evaluator and
    // sets $LASTEXITCODE (0 iff result != 0) with no stdout — so **, bitwise,
    // etc. are correct and `(( … )) && cmd` chains work. We assert the evaluator
    // routing; the exact $LASTEXITCODE wrapper is PsBuild.SilentExitFromBool.
    public void Transpile_ArithCommand_Increment()
        => Assert.Contains("Invoke-BashArith 'x++ ' -Label '(('", PsEmitter.Transpile("(( x++ ))"));

    [Fact]
    public void Transpile_ArithCommand_Decrement()
        => Assert.Contains("Invoke-BashArith 'x-- ' -Label '(('", PsEmitter.Transpile("(( x-- ))"));

    [Fact]
    public void Transpile_ArithCommand_PreIncrement()
        => Assert.Contains("Invoke-BashArith '++x ' -Label '(('", PsEmitter.Transpile("(( ++x ))"));

    [Fact]
    public void Transpile_ArithCommand_PreDecrement()
        => Assert.Contains("Invoke-BashArith '--x ' -Label '(('", PsEmitter.Transpile("(( --x ))"));

    [Fact]
    public void Transpile_ArithCommand_Comparison_GreaterThan()
        => Assert.Contains("Invoke-BashArith 'x > 5 ' -Label '(('", PsEmitter.Transpile("(( x > 5 ))"));

    [Fact]
    public void Transpile_ArithCommand_Comparison_LessThan()
        => Assert.Contains("Invoke-BashArith 'x < 5 ' -Label '(('", PsEmitter.Transpile("(( x < 5 ))"));

    [Fact]
    public void Transpile_ArithCommand_Comparison_GreaterEqual()
        => Assert.Contains("Invoke-BashArith 'x >= 5 ' -Label '(('", PsEmitter.Transpile("(( x >= 5 ))"));

    [Fact]
    public void Transpile_ArithCommand_Comparison_LessEqual()
        => Assert.Contains("Invoke-BashArith 'x <= 5 ' -Label '(('", PsEmitter.Transpile("(( x <= 5 ))"));

    [Fact]
    public void Transpile_ArithCommand_Comparison_Equal()
        => Assert.Contains("Invoke-BashArith 'x == 5 ' -Label '(('", PsEmitter.Transpile("(( x == 5 ))"));

    [Fact]
    public void Transpile_ArithCommand_Comparison_NotEqual()
        => Assert.Contains("Invoke-BashArith 'x != 5 ' -Label '(('", PsEmitter.Transpile("(( x != 5 ))"));

    [Fact]
    public void Transpile_ArithCommand_Ternary()
        => Assert.Contains("Invoke-BashArith 'x > 0 ? 1 : 0 ' -Label '(('", PsEmitter.Transpile("(( x > 0 ? 1 : 0 ))"));

    [Fact]
    public void Transpile_ArithCommand_Standalone_SetsExitCode()
        => Assert.Contains("$global:LASTEXITCODE", PsEmitter.Transpile("(( x++ ))"));

    [Fact]
    public void Transpile_IfArithCommand_Condition_RoutesToEvaluatorNonZeroTest()
    {
        // The old native emission made `if (( 2 ** 10 > 1000 ))` a PowerShell
        // parse error (** ). Now the condition is true iff the evaluator result
        // is non-zero.
        var result = PsEmitter.Transpile("if (( 2 ** 10 > 1000 )); then echo big; fi");
        Assert.Contains("(Invoke-BashArith '2 ** 10 > 1000 ' -Label '((') -ne 0", result);
    }

    [Fact]
    public void Transpile_ArithSub_InAssignment()
    {
        var result = PsEmitter.Transpile("result=$((x + 1))");
        // The trailing clear: a failed $(( )) marks the expansion as failed; an assignment consumes the mark.
        Assert.Equal(PsBuild.DiscardLineScope(PsBuild.SetStatus(0) + "; $env:result = \"$(Invoke-BashArith 'x + 1')\"; " + PsBuild.ClearExpansionFailed), result);
    }

    /// <summary>
    /// An arithmetic WORD can end its top-level command (bash's DISCARD), so the emitter gives that command a line scope;
    /// the arithmetic COMMAND only fails. Decided on the real emitted text, so a new emission of <c>$(( ))</c> that
    /// <see cref="PsBuild.CanDiscardLine"/> no longer recognises fails here. Behavior against bash:
    /// <c>ShellLanguageGapDifferentialTests.ArithmeticExpansionError_DiscardsTheRestOfTheLine</c>.
    /// </summary>
    [Theory]
    [InlineData("echo $((1/0))", true)]
    [InlineData("x=$((1/0))", true)]
    [InlineData("set -u\necho $((y + 1))", true)]
    [InlineData("for i in 1; do echo $((i/0)); done", true)]
    [InlineData("(( 1/0 ))", false)]
    [InlineData("echo $(( 1 ))x; (( 2 ))", true)]
    [InlineData("a=(1); echo ${a[i/0]}", true)]
    [InlineData("a=(1); echo \"${#a[1/0]}\"", true)]
    [InlineData("a[1/0]=x", true)]
    [InlineData("a[$i]=x", true)]
    [InlineData("a=(1); echo ${a[0]}", false)]
    [InlineData("a[3]=x", false)]
    [InlineData("a[-1]=x", true)]                     // bash: a[-1]: bad array subscript on an empty array, the line dropped
    public void Transpile_ArithmeticWord_GetsALineScope(string bash, bool scoped)
        => Assert.Equal(scoped, (PsEmitter.Transpile(bash) ?? "").Contains("[PsBash.Cmdlets.BashLineDiscard]::Enter()", StringComparison.Ordinal));

    /// <summary>
    /// After a top-level <c>exec 2&gt;f</c> the later commands are still top-level: each keeps its own line scope inside the
    /// redirection. As one scoped block, one <c>$((1/0))</c> dropped the whole rest of the script.
    /// </summary>
    [Fact]
    public void Transpile_ExecRedirectThenArithmeticError_LaterLinesKeepTheirOwnScope()
    {
        var result = PsEmitter.Transpile("exec 2>/dev/null\necho $((1/0)); echo same\necho next");
        Assert.Contains(PsBuild.DiscardLineScope("Invoke-BashEcho next"), result);
        Assert.EndsWith("2>$null", result);
    }

    [Fact]
    public void Transpile_ArithSub_Power()
    {
        // The old emission was a literal PowerShell `$(2 ** 3)`, which is a PARSE
        // ERROR (** is not a PowerShell operator). Now evaluated correctly = 8.
        var result = PsEmitter.Transpile("echo $((2 ** 3))");
        Assert.Equal(PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith '2 ** 3')")), result);
    }

    [Fact]
    public void Transpile_ArithSub_Modulo()
    {
        var result = PsEmitter.Transpile("echo $((10 % 3))");
        Assert.Equal(PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith '10 % 3')")), result);
    }

    [Fact]
    public void Transpile_ArithSub_NestedInString()
    {
        var result = PsEmitter.Transpile("echo \"result is $((x + 1))\"");
        Assert.Equal(PsBuild.DiscardLineScope("Invoke-BashEcho \"result is $(Invoke-BashArith 'x + 1')\""), result);
    }

    [Theory]
    [InlineData("echo $(($0 + 1))", "$global:BashPositional0")]
    [InlineData("echo $(($9 + 1))", "$global:BashPositional[8]")]
    [InlineData("echo $(($# + $? + $$ + $!))", "$global:BashBgLastPid")]
    public void Transpile_ArithSub_SpecialParameters_AreSplicedIntoUnifiedEvaluator(string source, string expected)
    {
        string result = PsEmitter.Transpile(source)!;

        Assert.Contains("Invoke-BashArith", result);
        Assert.Contains(expected, result);
        Assert.DoesNotContain("$env:#", result);
        Assert.DoesNotContain("$env:?", result);
    }

    [Fact]
    public void Transpile_ArithCommand_WithPositional_UsesSameEvaluatorHandoff()
    {
        string result = PsEmitter.Transpile("(( $1 ** 2 ))")!;

        Assert.Contains("Invoke-BashArith", result);
        Assert.Contains("$global:BashPositional[0]", result);
        Assert.Contains("$global:LASTEXITCODE", result);
    }

    [Theory]
    [InlineData("echo $(($10 + 1))", "$global:BashPositional[0]", "'0 + 1'")]
    [InlineData("echo $((${10} + 1))", "$global:BashPositional[9]", "' + 1'")]
    [InlineData("echo $((${1}+1))", "$global:BashPositional[0]", "'+1'")]
    [InlineData("(( ${1} > 0 ))", "$global:BashPositional[0]", "' > 0 '")]
    [InlineData("for ((i=${1}; i<${10}; i++)); do echo $i; done", "$global:BashPositional[9]", "'i<'")]
    public void Transpile_ArithmeticParameters_PreserveExpansionBoundariesAcrossContexts(
        string source, string expectedReference, string expectedLiteral)
    {
        string result = PsEmitter.Transpile(source)!;

        Assert.Contains("Invoke-BashArith", result);
        Assert.Contains(expectedReference, result);
        Assert.Contains(expectedLiteral, result);
    }

    [Fact]
    public void Transpile_BracedNamedArithmeticParameter_RemainsEvaluatorResolvedSource()
        => Assert.Equal(PsBuild.DiscardLineScope(ArithEcho("$(Invoke-BashArith '${x} + 1')")),
            PsEmitter.Transpile("echo $((${x} + 1))"));

    // A glob word is expanded by the SHELL (ConvertTo-BashGlob), so echo receives file names.
    // See emitter-strategy.md "Pathname expansion".
    private static string GlobSplat(string pattern, string command = "Invoke-BashEcho") =>
        $"& {{ $__bashsplat0 = @(ConvertTo-BashGlob '{pattern}'); if (-not $?) {{ return }}; {command} @__bashsplat0 }}";

    [Fact]
    public void Transpile_GlobStar_ExpandsViaConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("echo *.py");
        Assert.Equal(GlobSplat("*.py"), result);
    }

    [Fact]
    public void Transpile_GlobQuestionMark_ExpandsViaConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("echo file?.txt");
        Assert.Equal(GlobSplat("file?.txt"), result);
    }

    [Fact]
    public void Transpile_GlobCharClass_ExpandsViaConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("echo [abc]*");
        Assert.Equal(GlobSplat("[abc]*"), result);
    }

    [Fact]
    public void Transpile_GlobMixedWithLiteral_ExpandsViaConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("echo src/*.py");
        Assert.Equal(GlobSplat("src/*.py"), result);
    }

    [Fact]
    public void Transpile_GlobStandalone_ExpandsViaConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("echo *");
        Assert.Equal(GlobSplat("*"), result);
    }

    [Fact]
    public void Transpile_ExtGlob_ExpandsViaConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("echo +(*.py|*.js)");
        Assert.Equal(GlobSplat("+(*.py|*.js)"), result);
    }

    [Fact]
    public void Transpile_GlobPrefix_ExpandsViaConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("echo *.log");
        Assert.Equal(GlobSplat("*.log"), result);
    }

    [Fact]
    public void Transpile_GlobSuffix_ExpandsViaConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("echo test*");
        Assert.Equal(GlobSplat("test*"), result);
    }

    // ---- Pathname expansion: every consumer, not only the cmdlets that glob themselves ----

    [Fact]
    public void Transpile_PrintfWithGlobOperand_ExpandsTheGlobOnly()
    {
        Assert.Equal(
            "& { $__bashsplat0 = @(ConvertTo-BashGlob '*'); if (-not $?) { return }; Invoke-BashPrintf '%s\\n' @__bashsplat0 }",
            PsEmitter.Transpile("printf '%s\\n' *"));
    }

    [Theory]
    [InlineData("f *", "f")]
    [InlineData("/bin/echo *", "/bin/echo")]
    [InlineData("cmd.exe /c echo *", "cmd.exe")]
    public void Transpile_GlobOperandOfFunctionOrNativeCommand_IsExpandedByTheShell(string bash, string command)
    {
        // Functions and native programs never expand a pattern themselves, and never get -ForCmdlet.
        var result = PsEmitter.Transpile(bash);

        Assert.Contains("$__bashsplat0 = @(ConvertTo-BashGlob '*');", result);
        Assert.Contains(command, result);
        Assert.EndsWith("@__bashsplat0 }", result);
    }

    [Theory]
    [InlineData("touch *.c", "Invoke-BashTouch")]
    [InlineData("tar cf a.tar *", "Invoke-BashTar")]
    [InlineData("cp *.c d", "Invoke-BashCp")]
    [InlineData("rm -f *.o", "Invoke-BashRm")]
    [InlineData("grep -l x *", "Invoke-BashGrep")]
    [InlineData("ls *", "Invoke-BashLs")]
    public void Transpile_GlobOperandOfMappedCommand_IsExpandedByTheShellForEveryCommand(
        string bash, string command)
    {
        // Every consumer gets names; the cmdlets that also glob their own operands then see plain names
        // (one expansion by the shell, hidden files and ordering decided in one place).
        var pattern = bash.Contains("*.c") ? "*.c" : bash.Contains("*.o") ? "*.o" : "*";

        Assert.Contains($"$__bashsplat0 = @(ConvertTo-BashGlob '{pattern}');", PsEmitter.Transpile(bash));
        Assert.Contains(command, PsEmitter.Transpile(bash));
    }

    [Theory]
    [InlineData("echo \"*\"")]
    [InlineData("echo '*.txt'")]
    [InlineData("echo \\*")]
    [InlineData("echo \\*.txt")]
    [InlineData("echo \"a\"*\"\" 'x'")]
    public void Transpile_QuotedOrEscapedGlobCharacter_IsNotExpanded(string bash)
    {
        // `echo "a"*` still globs (the star is bare); the others have only quoted stars.
        var result = PsEmitter.Transpile(bash);

        if (bash.Contains("\"a\""))
            Assert.Contains("ConvertTo-BashGlob 'a*'", result);
        else
            Assert.DoesNotContain("ConvertTo-BashGlob", result);
    }

    [Fact]
    public void Transpile_GlobWordWithQuotedParts_EscapesTheQuotedGlobCharacters()
    {
        // `"a*"*` : the first star is quoted (matches itself), the second is the glob.
        Assert.Equal(GlobSplat("a\\**"), PsEmitter.Transpile("echo \"a*\"*"));
        // Single-quoted and escaped text is escaped as well, and `?` / `[` too.
        Assert.Equal(GlobSplat("a\\?\\[b*"), PsEmitter.Transpile("echo 'a?'\\[b*"));
    }

    [Fact]
    public void Transpile_GlobBracketWithQuotedClose_IsALiteralWord()
    {
        // bash: `[hello"]"` is the literal word [hello] (a quoted ] cannot close the class), not the class [hello].
        var result = PsEmitter.Transpile("echo [hello\"]\"");
        Assert.DoesNotContain("ConvertTo-BashGlob", result);
        Assert.Contains("[hello", result);
        // An escaped ] cannot close it either; a later unquoted one still does.
        Assert.DoesNotContain("ConvertTo-BashGlob", PsEmitter.Transpile("echo [a\\]"));
        // Quoted members drop their quotes and are escaped: [a"]"b] is the class {a, ], b}.
        Assert.Equal(GlobSplat("[a\\]b]"), PsEmitter.Transpile("echo [a\"]\"b]"));
        Assert.Equal(GlobSplat("[\\a\\b]*"), PsEmitter.Transpile("echo [\"ab\"]*"));
    }

    [Fact]
    public void Transpile_GlobWordWithQuotedClose_EscapesTheQuotedBracket()
    {
        // `x*"]"`: the star globs, the quoted ] must match itself.
        Assert.Equal(GlobSplat("x*\\]"), PsEmitter.Transpile("echo x*\"]\""));
    }

    [Fact]
    public void Transpile_GlobWordWithVariable_QuotedValueIsEscapedUnquotedValueIsActive()
    {
        // bash: an unquoted $d keeps its glob characters live; "$d" never globs.
        var unquoted = PsEmitter.Transpile("echo $d/*");
        var quoted = PsEmitter.Transpile("echo \"$d\"/*");

        Assert.Contains("$__psbash_wp = @(3, ($env:d), 2, '/*')", unquoted); // split first, each field globbed
        Assert.Contains("ConvertTo-BashGlob ('' + ([PsBash.Cmdlets.BashGlobText]::Escape(\"$env:d\")) + '/*')", quoted);
    }

    [Fact]
    public void Transpile_GlobWordWithTilde_ReaddsTheSlashTheParserConsumed()
    {
        var result = PsEmitter.Transpile("echo ~/x*");

        Assert.Contains("[PsBash.Cmdlets.BashRuntime]::ToShellPath([string]($HOME))", result);
        Assert.Contains("+ '/x*')", result);
    }

    [Fact]
    public void Transpile_ExtglobWord_ReachesTheGlobEngine()
    {
        // The engine matches extglob components (BashGlob.MatchComponent); raw, the word was a PowerShell parse error.
        Assert.Contains("ConvertTo-BashGlob", PsEmitter.Transpile("echo +(*.py|*.js)"));
        // A plain word with no pattern is still not a glob.
        Assert.DoesNotContain("ConvertTo-BashGlob", PsEmitter.Transpile("echo plain"));
    }

    [Fact]
    public void Transpile_ArrayAssignmentWithGlobElement_FlattensIntoOneArray()
    {
        // The comma form cannot splice an expansion that yields zero or many words.
        Assert.Equal("$arr = @(\"a\"; @(ConvertTo-BashGlob '*.txt'); \"b\"); if ($?) { $global:LASTEXITCODE = 0 }", PsEmitter.Transpile("arr=(a *.txt b)"));
        // No glob element: the historical comma form is unchanged.
        Assert.Equal("$arr = @(\"a\",\"b\"); if ($?) { $global:LASTEXITCODE = 0 }", PsEmitter.Transpile("arr=(a b)"));
    }

    [Fact]
    public void Transpile_BraceExpansionWithGlob_ExpandsBracesThenGlobsEachWord()
    {
        Assert.Equal(
            "& { $__bashsplat0 = @(@('sub/a*','sub/b*') | ConvertTo-BashGlob); if (-not $?) { return }; Invoke-BashEcho @__bashsplat0 }",
            PsEmitter.Transpile("echo sub/{a,b}*"));
        // No glob character: the plain brace array is unchanged.
        Assert.Equal("Invoke-BashEcho @('a','b')", PsEmitter.Transpile("echo {a,b}"));
    }

    [Fact]
    public void Transpile_SetDashDashWithGlob_BuildsAFlatPositionalList()
    {
        Assert.Equal("$global:BashPositional = @('a'; @(ConvertTo-BashGlob '*.txt'))" + "; " + PsBuild.SetStatus(0),
            PsEmitter.Transpile("set -- a *.txt"));
        // No expansion in the list: unchanged comma form.
        Assert.Equal("$global:BashPositional = @('a', 'b')" + "; " + PsBuild.SetStatus(0), PsEmitter.Transpile("set -- a b"));
    }

    [Fact]
    public void Transpile_GlobWordInPipeStage_ForwardsThePipeInput()
    {
        // The splat hoist wraps the stage in a script block, which would swallow the pipe.
        var result = PsEmitter.Transpile("echo hi | tee *.log");

        Assert.Contains("$input | Invoke-BashTee @__bashsplat0", result);
    }

    [Fact]
    public void Parse_GlobStar_ProducesGlobPart()
    {
        var cmd = Assert.IsType<Command.Simple>(BashParser.Parse("echo *.py"));
        var parts = cmd.Words[1].Parts;
        Assert.Equal(2, parts.Length);
        Assert.IsType<WordPart.GlobPart>(parts[0]);
        Assert.Equal("*", ((WordPart.GlobPart)parts[0]).Pattern);
        Assert.Equal(".py", ((WordPart.Literal)parts[1]).Value);
    }

    [Fact]
    public void Parse_GlobQuestionMark_ProducesGlobPart()
    {
        var cmd = Assert.IsType<Command.Simple>(BashParser.Parse("echo file?.txt"));
        var parts = cmd.Words[1].Parts;
        Assert.Equal(3, parts.Length);
        Assert.Equal("file", ((WordPart.Literal)parts[0]).Value);
        Assert.IsType<WordPart.GlobPart>(parts[1]);
        Assert.Equal("?", ((WordPart.GlobPart)parts[1]).Pattern);
        Assert.Equal(".txt", ((WordPart.Literal)parts[2]).Value);
    }

    [Fact]
    public void Parse_GlobCharClass_ProducesGlobPart()
    {
        var cmd = Assert.IsType<Command.Simple>(BashParser.Parse("echo [abc]*"));
        var parts = cmd.Words[1].Parts;
        Assert.Equal(2, parts.Length);
        Assert.IsType<WordPart.GlobPart>(parts[0]);
        Assert.Equal("[abc]", ((WordPart.GlobPart)parts[0]).Pattern);
        Assert.IsType<WordPart.GlobPart>(parts[1]);
        Assert.Equal("*", ((WordPart.GlobPart)parts[1]).Pattern);
    }

    [Theory]
    [InlineData("[[:alpha:]]")]
    [InlineData("[[:digit:][:upper:]]")]
    [InlineData("[![:xdigit:]]")]
    [InlineData("[[:blank:]]")]
    [InlineData("[[:space:]]")]
    public void Transpile_PosixGlobCharClass_ReachesTheGlobEngineVerbatim(string pattern)
    {
        // The engine (BashGlob / LsGlob) understands [:class:] itself, so the class is NOT rewritten
        // into a PowerShell wildcard range any more.
        var result = PsEmitter.Emit(Assert.IsType<Command.Simple>(BashParser.Parse($"echo {pattern}")));

        Assert.Equal(GlobSplat(pattern), result);
    }

    [Theory]
    [InlineData("[[:unknown:]]")]
    [InlineData("[[.x[:alpha:].]]")]
    [InlineData("[[=x[:alpha:]=]]")]
    public void Transpile_UnsupportedNestedGlobClass_PreservesPattern(string pattern)
    {
        var result = PsEmitter.Emit(Assert.IsType<Command.Simple>(BashParser.Parse($"echo {pattern}")));

        Assert.Contains(pattern, result);
    }

    [Fact]
    public void Parse_ExtGlob_ProducesGlobPart()
    {
        var cmd = Assert.IsType<Command.Simple>(BashParser.Parse("echo +(*.py|*.js)"));
        var parts = cmd.Words[1].Parts;
        Assert.Single(parts);
        Assert.IsType<WordPart.GlobPart>(parts[0]);
        Assert.Equal("+(*.py|*.js)", ((WordPart.GlobPart)parts[0]).Pattern);
    }

    [Fact]
    public void Parse_GlobMixedWithPath_SplitsCorrectly()
    {
        var cmd = Assert.IsType<Command.Simple>(BashParser.Parse("echo src/*.py"));
        var parts = cmd.Words[1].Parts;
        Assert.Equal(3, parts.Length);
        Assert.Equal("src/", ((WordPart.Literal)parts[0]).Value);
        Assert.Equal("*", ((WordPart.GlobPart)parts[1]).Pattern);
        Assert.Equal(".py", ((WordPart.Literal)parts[2]).Value);
    }

    [Fact]
    public void Transpile_ForInGlobCharClass_EmitsConvertToBashGlob()
    {
        var result = PsEmitter.Transpile("for f in [abc]*.txt; do cat $f; done");
        Assert.Equal("$global:__BashFailGlob = $false; $__psbash_iter = 0; :__psbash_l0 foreach ($__psbash_lv0 in @(ConvertTo-BashGlob '[abc]*.txt')) { $__psbash_iter = 1; [PsBash.Cmdlets.BashVariableStore]::Set('f', [string]($__psbash_lv0)); Invoke-BashCat $env:f }; if (-not $global:__BashFailGlob) { if ($__psbash_iter -eq 0) { $global:LASTEXITCODE = 0 } }", result);
    }

    [Fact]
    public void Transpile_BracedTuple_EmitsArray()
    {
        var result = PsEmitter.Transpile("echo {a,b,c}");
        Assert.Equal("Invoke-BashEcho @('a','b','c')", result);
    }

    /// <summary>An empty unquoted brace word is dropped at transpile time; one with a quoted part stays; one holding an
    /// expansion is filtered when it runs (PsEmitter.DropsEmptyBraceWord). Bash-visible: GlobBraceExpansionDifferentialTests.</summary>
    [Theory]
    [InlineData("echo {a,}", "Invoke-BashEcho @('a')")]
    [InlineData("echo {,}", "Invoke-BashEcho @()")]
    [InlineData("echo {\"\",a}", "Invoke-BashEcho @('','a')")]
    [InlineData("echo ''{a,}", "Invoke-BashEcho @('a','')")]
    [InlineData("echo {,a}{,b}", "Invoke-BashEcho @('b','a','ab')")]
    public void Transpile_EmptyBraceWord_DroppedUnlessQuoted(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Parse_QuotedEmptyBraceItem_IsRecorded()
    {
        var quoted = Assert.IsType<WordPart.BracedTuple>(Assert.Single(BashParser.DecomposeWord("{\"\",a,''}"), p => p is WordPart.BracedTuple));
        Assert.Equal(new[] { 0, 2 }, quoted.QuotedEmpty.ToArray());
        var bare = Assert.IsType<WordPart.BracedTuple>(Assert.Single(BashParser.DecomposeWord("{,a}"), p => p is WordPart.BracedTuple));
        Assert.False(bare.IsQuotedEmpty(0));
    }

    /// <summary>A `{` whose closing brace belongs to a nested pair is literal, and a comma inside the nested pair
    /// does not make the outer one a list (bash 5.2: `{{a,b}` -> `{a {b`, `{{a,b}}` -> `{a} {b}`, `{a,{b}` stays).</summary>
    [Theory]
    [InlineData("echo {{a,b}", "Invoke-BashEcho @('{a','{b')")]
    [InlineData("echo {{a,b}}", "Invoke-BashEcho @('{a}','{b}')")]
    [InlineData("echo {{a,b},c}", "Invoke-BashEcho @('a','b','c')")]
    public void Transpile_BraceWithoutItsOwnClose_IsLiteral(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_BracedRange_EmitsPsRange()
    {
        var result = PsEmitter.Transpile("echo {1..10}");
        Assert.Equal("Invoke-BashEcho @(1..10)", result);
    }

    [Fact]
    public void Transpile_BracedRangeLeadingZeros_EmitsZeroPaddedArray()
    {
        var result = PsEmitter.Transpile("echo {01..05}");
        Assert.Equal("Invoke-BashEcho @('01','02','03','04','05')", result);
    }

    [Fact]
    public void Transpile_BracedTupleWithPrefixSuffix_EmitsExpandedArray()
    {
        var result = PsEmitter.Transpile("echo file{1,2,3}.txt");
        Assert.Equal("Invoke-BashEcho @('file1.txt','file2.txt','file3.txt')", result);
    }

    [Fact]
    public void Transpile_BracedRangeWithPrefix_EmitsExpandedArray()
    {
        var result = PsEmitter.Transpile("echo log{1..3}.txt");
        Assert.Equal("Invoke-BashEcho @('log1.txt','log2.txt','log3.txt')", result);
    }

    [Fact]
    public void Transpile_AdjacentBraceTuples_CrossMultiplies()
    {
        // bash {a,b}{1,2} -> Cartesian product, not literal second-brace text.
        var result = PsEmitter.Transpile("echo a{b,c}{1,2}");
        Assert.Equal("Invoke-BashEcho @('ab1','ab2','ac1','ac2')", result);
    }

    [Fact]
    public void Transpile_AdjacentBraceTuplesWithMidLiteral_CrossMultiplies()
    {
        var result = PsEmitter.Transpile("echo pre{a,b}post{1,2}");
        Assert.Equal("Invoke-BashEcho @('preapost1','preapost2','prebpost1','prebpost2')", result);
    }

    [Fact]
    public void Transpile_AdjacentBraceRanges_CrossMultiplies()
    {
        var result = PsEmitter.Transpile("echo {1..2}{3..4}");
        Assert.Equal("Invoke-BashEcho @('13','14','23','24')", result);
    }

    [Fact]
    public void Transpile_CommandSubContainingCase_DoesNotAbortParse()
    {
        // $(case $y in a) echo MATCH;; esac) — the pattern ')' must not close the
        // command-sub early. Previously this threw a ParseException and aborted the
        // whole transpile.
        var ex = Record.Exception(() => PsEmitter.Transpile("echo $(case $y in a) echo MATCH;; esac)"));
        Assert.Null(ex);

        var result = PsEmitter.Transpile("echo $(case $y in a) echo MATCH;; esac)");
        Assert.Contains("switch", result);   // case -> switch
        Assert.Contains("MATCH", result);
    }

    [Fact]
    public void Transpile_CommandSubCaseWithSubshellBody_DoesNotAbortParse()
    {
        // A subshell ( ... ) inside a case arm body: its ')' is a real close (deeper than
        // the case depth), distinct from the pattern terminator ')'.
        var ex = Record.Exception(() => PsEmitter.Transpile("x=$(case $y in a) (echo hi);; esac)"));
        Assert.Null(ex);
    }

    [Fact]
    public void Transpile_DiffWithTwoInputProcessSubs()
    {
        var result = PsEmitter.Transpile("diff <(ls dir1) <(ls dir2)");
        Assert.Equal("Invoke-BashDiff (Invoke-ProcessSub { Invoke-BashLs dir1 }) (Invoke-ProcessSub { Invoke-BashLs dir2 })", result);
    }

    [Fact]
    public void Transpile_DiffWithSeqProcessSubs_StaysOnTempFilePath()
    {
        var result = PsEmitter.Transpile("diff <(seq 1 10) <(seq 1 10)");
        Assert.Equal("Invoke-BashDiff (Invoke-ProcessSub { Invoke-BashSeq 1 10 }) (Invoke-ProcessSub { Invoke-BashSeq 1 10 })", result);
    }

    [Fact]
    public void Transpile_SortWithInputProcessSub_IsAFileOperand()
    {
        var result = PsEmitter.Transpile("sort -u <(cat foo)");
        Assert.Equal("Invoke-BashSort '-u' (Invoke-ProcessSub { Invoke-BashCat foo })", result);
    }

    [Fact]
    public void Transpile_HeadWithInputProcessSub_IsAFileOperand()
    {
        var result = PsEmitter.Transpile("head -n 1 <(seq 1 10)");
        Assert.Equal("Invoke-BashHead '-n' 1 (Invoke-ProcessSub { Invoke-BashSeq 1 10 })", result);
    }

    [Fact]
    public void Transpile_TailWithInputProcessSub_IsAFileOperand()
    {
        var result = PsEmitter.Transpile("tail -n 1 <(seq 1 10)");
        Assert.Equal("Invoke-BashTail '-n' 1 (Invoke-ProcessSub { Invoke-BashSeq 1 10 })", result);
    }

    [Fact]
    public void Transpile_UniqWithInputProcessSub_IsAFileOperand()
    {
        var result = PsEmitter.Transpile("uniq <(seq 1 3)");
        Assert.Equal("Invoke-BashUniq (Invoke-ProcessSub { Invoke-BashSeq 1 3 })", result);
    }

    [Fact]
    public void Transpile_WcWithInputProcessSub_StaysOnTempFilePath()
    {
        // RC-8b: wc reclassified off Tier-2 pipeline allowlist back to Tier-1 temp-file.
        // wc's output format depends on file-vs-stdin mode (file echoes filename, stdin doesn't),
        // so the stdin-substitutable assumption doesn't hold for wc.
        var result = PsEmitter.Transpile("wc -l <(seq 1 100)");
        Assert.Equal("Invoke-BashWc '-l' (Invoke-ProcessSub { Invoke-BashSeq 1 100 })", result);
    }

    [Fact]
    public void Transpile_SortWithTwoProcessSubs_StaysOnTempFilePath()
    {
        var result = PsEmitter.Transpile("sort <(seq 1 3) <(seq 4 6)");
        Assert.Equal("Invoke-BashSort (Invoke-ProcessSub { Invoke-BashSeq 1 3 }) (Invoke-ProcessSub { Invoke-BashSeq 4 6 })", result);
    }

    [Fact]
    public void Transpile_CommWithProcessSubs_StaysOnTempFilePath()
    {
        var result = PsEmitter.Transpile("comm <(sort left) <(sort right)");
        Assert.Equal("Invoke-BashComm (Invoke-ProcessSub { Invoke-BashSort left }) (Invoke-ProcessSub { Invoke-BashSort right })", result);
    }

    [Fact]
    public void Transpile_CmpWithProcessSubs_StaysOnTempFilePath()
    {
        var result = PsEmitter.Transpile("cmp <(sort left) <(sort right)");
        Assert.Equal("cmp (Invoke-ProcessSub { Invoke-BashSort left }) (Invoke-ProcessSub { Invoke-BashSort right })", result);
    }

    [Fact]
    public void Transpile_UnknownExternalWithProcessSub_StaysOnTempFilePath()
    {
        var result = PsEmitter.Transpile("external-tool <(seq 1 3)");
        Assert.Equal("external-tool (Invoke-ProcessSub { Invoke-BashSeq 1 3 })", result);
    }

    [Fact]
    public void Transpile_OutputProcessSub()
    {
        // `>(body)`: cmd writes a temp file named by the word; body reads it as stdin AFTER cmd (it used to run at once,
        // reading the shell's stdin: `seq 3 > >(tac)` hung).
        var result = PsEmitter.Transpile("cmd >(tee log.txt)")!;
        var m = System.Text.RegularExpressions.Regex.Match(result, @"^\$env:(__psbash_pso\d+) = New-BashProcessSubPath; try \{ (.*?) \} finally \{ (.*) \}$");
        Assert.True(m.Success, result);
        Assert.Contains("cmd ", m.Groups[2].Value);
        Assert.Contains("$env:" + m.Groups[1].Value, m.Groups[2].Value);
        Assert.DoesNotContain("Invoke-BashTee", m.Groups[2].Value);
        Assert.Contains("Invoke-BashTee log.txt", m.Groups[3].Value);
        Assert.Contains("-LiteralPath $env:" + m.Groups[1].Value, m.Groups[3].Value);
    }

    [Theory]
    [InlineData("{ echo 1; echo 2; } > >(tac)")]
    [InlineData("( echo 1 ) > >(tac)")]
    [InlineData("for i in 1 2; do echo $i; done > >(tac)")]
    [InlineData("while false; do :; done > >(tac)")]
    [InlineData("if true; then echo 1; fi > >(tac)")]
    public void Transpile_CompoundOutputProcessSub_FeedsBodyAfterCommand(string bash)
    {
        // A compound command's own `> >(body)` redirect got no hand-off: `{ echo 1; ...; } > >(tac)` printed nothing.
        var result = PsEmitter.Transpile(bash)!;
        var m = System.Text.RegularExpressions.Regex.Match(result, @"^\$env:(__psbash_pso\d+) = New-BashProcessSubPath; try \{ ");
        Assert.True(m.Success, result);
        Assert.DoesNotContain("Invoke-ProcessSub", result);
        // The command writes the file (its redirect names the variable), then the body reads it.
        int write = result.IndexOf(m.Groups[1].Value, m.Length, StringComparison.Ordinal);
        int body = result.LastIndexOf("Invoke-BashTac", StringComparison.Ordinal);
        Assert.True(write > 0 && body > write, result);
        Assert.EndsWith("}", result);
    }

    [Fact]
    public void Transpile_InputProcessSub_StillRunsAtOnce()
        => Assert.Equal("Invoke-BashCat (Invoke-ProcessSub { Invoke-BashSort f })", PsEmitter.Transpile("cat <(sort f)"));

    [Theory]
    [InlineData("[[ a = b ]] | [[ a = b ]]")]
    [InlineData("a=$(false) | a=$(false)")]
    [InlineData("x=1 | cat")]
    public void Transpile_ExpressionPipelineStage_ParsesAsPowerShell(string bash)
    {
        // `[[ ]]` and a bare assignment emit an expression, allowed only as the FIRST PowerShell pipeline element.
        var ps = PsEmitter.Transpile(bash);
        Assert.DoesNotContain("| $(", ps);
        Assert.DoesNotContain("| $global:", ps);
    }

    [Fact]
    public void Transpile_BraceExpandedRedirectTarget_IsAmbiguous()
        => Assert.Contains("if ($__rt.Count -eq 1)", PsEmitter.Transpile("echo hi > a-{one,two}"));

    [Theory]
    [InlineData("for i in 1 2; do ( continue; echo x ); done")]
    [InlineData("f() { ( break ); }; for i in 1; do f; done")]
    public void Transpile_LoopControlInSubshell_WarnsLikeBash(string bash)
    {
        // A subshell starts with no loop: bash warns and the subshell carries on.
        var ps = PsEmitter.Transpile(bash);
        Assert.Contains("only meaningful in a", ps);
    }

    [Theory]
    [InlineData("[[ foo == foo\n&& bar == bar\n]] && echo t")]
    [InlineData("[[\n a == a ]] && echo t")]
    [InlineData("[[ ( a == a\n) ]] && echo t")]
    public void Transpile_DoubleBracket_NewlineBetweenTerms_Parses(string bash)
        => Assert.Contains("echo", PsEmitter.Transpile(bash) ?? "", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Transpile_DoubleBracket_NewlineAfterOperator_IsASyntaxError()
        => Assert.ThrowsAny<Exception>(() => PsEmitter.Transpile("[[ a ==\na ]] && echo t"));

    [Theory]
    [InlineData("{1..10}")]
    [InlineData("{echo,hi} there")]
    public void Transpile_BraceExpandedCommandWord_IsLookedUp(string bash)
        => Assert.Contains("Resolve-BashCommand", PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_LocalWithRunTimeNames_RunsThroughEval_AndIsRestored()
    {
        // `local "$1"`: the name is known only at run time (it fell to command lookup: "local: command not found").
        var ps = PsEmitter.Transpile("f() { local \"$1\"; local $1; echo \"$x\"; }") ?? "";
        Assert.Contains("$__psbash_eval_src", ps);
        Assert.Contains("Invoke-BashPrintf", ps);                  // the quoted word stays one word
        Assert.Contains("Get-Variable -Name '__lsd_*'", ps);       // the function restores what the eval declared
        Assert.DoesNotContain("Resolve-BashCommand", ps);
    }

    [Theory]
    [InlineData("export a[7]=8", "export: `a[7]''")]     // '' = the quote escaped in a PS single-quoted string
    [InlineData("readonly b[7]=8", "readonly: `b[7]''")]
    public void Transpile_ExportOrReadonlyOfSubscript_IsNotAValidIdentifier(string bash, string message)
    {
        var ps = PsEmitter.Transpile(bash) ?? "";
        Assert.Contains(message + ": not a valid identifier", ps);
        Assert.Contains("$global:LASTEXITCODE = 1", ps);
    }

    [Fact]
    public void Transpile_LocalOfSubscript_IsAccepted()
    {
        Assert.DoesNotContain("not a valid identifier", PsEmitter.Transpile("f() { local c[7]=8; declare d[7]=8; }") ?? "");
    }

    // Oracle (bash 5.2): `readonly 1a=3` / `=x` / `"a b"` / `"z;"` name the whole word; the command fails with status 1.
    // Only `[` was checked, so the others were marked read-only under an impossible name and the status stayed 0.
    [Theory]
    [InlineData("readonly 1a=3", "readonly: `1a=3''")]
    [InlineData("readonly =x", "readonly: `=x''")]
    [InlineData("readonly \"a b\"", "readonly: `a b''")]
    [InlineData("readonly ok=1 'z;'", "readonly: `z;''")]
    [InlineData("readonly a\\;echo", "readonly: `a;echo''")]
    public void Transpile_ReadonlyOfInvalidName_IsNotAValidIdentifier(string bash, string message)
    {
        var ps = PsEmitter.Transpile(bash) ?? "";
        Assert.Contains(message + ": not a valid identifier", ps);
        Assert.Contains("$global:LASTEXITCODE = 1", ps);
    }

    // The reports are the command's stderr: `readonly 1a=3 2>/dev/null` printed them anyway (the redirect was dropped).
    [Theory]
    [InlineData("readonly 1a=3 2>/dev/null")]
    [InlineData("export 1x=2 ok=1 2>/dev/null")]
    public void Transpile_InvalidIdentifierReport_KeepsTheCommandsRedirect(string bash)
    {
        var ps = PsEmitter.Transpile(bash) ?? "";
        Assert.Matches(@"\. \{ Write-Error '[a-z]+: `1[ax]=[23]'': not a valid identifier' -ErrorAction Continue \} 2>\$null", ps);
    }

    // `readonly $names`: the emitter cannot know the names, and a function's static readonly set ends with it. Later plain
    // assignments then ask the run-time set (they were never refused). Scripts without either keep the static check only.
    [Theory]
    [InlineData("readonly $names\nx=1", true)]
    [InlineData("f() { readonly g=1; }\nf\nx=1", true)]
    [InlineData("readonly a=1\nx=1", false)]
    [InlineData("f() { local -r q=1; }\nf\nx=1", false)]
    public void Transpile_AssignmentAfterRunTimeReadonly_AsksTheRunTimeSet(string bash, bool guarded)
    {
        var ps = PsEmitter.Transpile(bash) ?? "";
        Assert.Equal(guarded, ps.Contains("::FirstReadonly('x')", StringComparison.Ordinal));
    }

    // `readonly $names` with names='a;echo pwned': each FIELD is %q-quoted before the eval (it ran `echo pwned`).
    [Fact]
    public void Transpile_ReadonlyOfRunTimeWord_QuotesEachFieldForTheEval()
    {
        var ps = PsEmitter.Transpile("readonly $names") ?? "";
        Assert.Contains("__psbash_declw", ps);
        Assert.Contains("Invoke-BashPrintf", ps);
    }

    // `readonly "$w" 2>/dev/null` / `local $n 2>/dev/null`: the run-time declaration keeps the redirect (it was dropped).
    [Theory]
    [InlineData("readonly \"$w\" 2>/dev/null")]
    [InlineData("f() { local $n 2>/dev/null; }")]
    public void Transpile_RunTimeDeclaration_KeepsItsRedirect(string bash)
    {
        var ps = PsEmitter.Transpile(bash) ?? "";
        Assert.Contains("$__psbash_eval_src", ps);
        Assert.Contains("} 2>$null", ps);
    }

    // `readonly x=(1 2) nv y=(3 4)`: every name of the list is read-only, not only the arrays.
    [Fact]
    public void Transpile_ReadonlyListWithArray_MarksEveryName()
    {
        var ps = PsEmitter.Transpile("readonly x=(1 2) nv y=(3 4)\nnv=x") ?? "";
        Assert.Contains("MarkReadonly('nv')", ps);
        Assert.Contains("nv: readonly variable", ps);
    }

    [Theory]
    [InlineData("((echo in; echo $? >&7) | true) 7>&1", "7")]
    [InlineData("{ echo a >&3; } 3>log.txt", "3")]
    [InlineData("while read -u 3 l; do echo $l; done 3<in.txt", "3")]
    public void Transpile_CompoundWithNumberedFdRedirect_OpensItForTheCommand(string bash, string fd)
    {
        // Left raw (`} 7>&1`), PowerShell took the `&` as its background operator and ran the command as a job.
        var ps = PsEmitter.Transpile(bash) ?? "";
        Assert.Contains("Invoke-BashExecFd " + fd + " ", ps);
        Assert.Contains("Save-BashFd " + fd + ";", ps);
        Assert.Contains("Restore-BashFd $__psbash_fdSave", ps);
        Assert.DoesNotContain("} " + fd + ">", ps);
        Assert.DoesNotContain("} " + fd + "<", ps);
    }

    [Fact]
    public void Transpile_LoopInsideSubshell_KeepsItsOwnLabels()
        => Assert.DoesNotContain("only meaningful", PsEmitter.Transpile("( for i in 1 2; do continue; done )"));

    [Fact]
    public void Transpile_NestedProcessSub()
    {
        var result = PsEmitter.Transpile("diff <(sort <(cat file1)) <(sort file2)");
        Assert.Equal(
            "Invoke-BashDiff (Invoke-ProcessSub { Invoke-BashSort (Invoke-ProcessSub { Invoke-BashCat file1 }) }) (Invoke-ProcessSub { Invoke-BashSort file2 })",
            result);
    }

    [Fact]
    public void Transpile_ProcessSubWithPipe()
    {
        var result = PsEmitter.Transpile("diff <(sort file1 | uniq) file2");
        Assert.Equal("Invoke-BashDiff (Invoke-ProcessSub { Invoke-BashSort file1 | Invoke-BashUniq }) file2", result);
    }

    [Theory]
    [InlineData("egrep 'a|b' f", "Invoke-BashGrep '-E' 'a|b' f")]
    [InlineData("fgrep a.b f", "Invoke-BashGrep '-F' a.b f")]
    public void Transpile_EgrepFgrep_ArePassthroughGrepWithTheModeFlag(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }
    [Fact]
    public void Transpile_GrepWithProcessSub()
    {
        var result = PsEmitter.Transpile("grep -f <(cat patterns.txt) data.txt");
        Assert.Equal("Invoke-BashGrep '-f' (Invoke-ProcessSub { Invoke-BashCat patterns.txt }) data.txt", result);
    }

    // --- T10 step 1+2: string-capture classifier for source/dot <(...) ---
    //
    // These tests lock in that the emitter classifies `source <(producer)` and
    // `. <(producer)` as the string-capture path (Invoke-ProcessSubSource), NOT
    // the temp-file path (Invoke-ProcessSub). Source-style consumers need the
    // producer's bash text captured + transpiled + executed in caller scope —
    // a temp-file path would only give them a file path back, which `source`
    // would treat as a script filename. See psm1 Invoke-ProcessSubSource.

    [Fact]
    public void Transpile_SourceWithProcessSub_RoutesToStringCapturePath()
    {
        var result = PsEmitter.Transpile("source <(echo 'PSBASH_T10_VAR=hello')");
        Assert.Equal(PsBuildTestText.WithSignalPoll(ProcessSubSourceExempt("Invoke-BashEcho 'PSBASH_T10_VAR=hello'") + "; " + ErrexitCheckOnLine1()), result);
    }

    [Fact]
    public void Transpile_DotWithProcessSub_RoutesToStringCapturePath()
    {
        // bash's `.` is a synonym for `source` and must classify identically.
        var result = PsEmitter.Transpile(". <(echo 'A=1')");
        Assert.Equal(PsBuildTestText.WithSignalPoll(ProcessSubSourceExempt("Invoke-BashEcho 'A=1'") + "; " + ErrexitCheckOnLine1()), result);
    }

    [Fact]
    public void Transpile_SourceWithProcessSubMultiCommand_PreservesProducerPipeline()
    {
        // The producer can be any pipeline; classifier must transpile it as a
        // nested command and wrap the whole thing in Invoke-ProcessSubSource.
        // (`source` may turn pipefail on, so the producer carries its pipefail capture: only its shape is asserted.)
        var result = PsEmitter.Transpile("source <(cat config.env | grep -v '^#')");
        Assert.StartsWith("Invoke-ProcessSubSource { ", result);
        Assert.Contains("Invoke-BashCat config.env", result);
        Assert.Contains("Invoke-BashGrep '-v' '^#'", result);
    }

    [Fact]
    public void Transpile_SourceWithLiteralFile_StaysOnPassthroughPath()
    {
        // Negative case: source with a real filename must NOT route through
        // the string-capture path — it goes through Invoke-BashSource as a
        // normal file argument. This guards against the classifier overreaching.
        var result = PsEmitter.Transpile("source script.sh");
        Assert.Equal(PsBuildTestText.WithSignalPoll(". $($__psbash_lm = 1; Invoke-BashSource -AsScriptBlock script.sh)" + "; " + ErrexitCheckOnLine1()), result);
    }

    // --- Array and associative array tests ---

    [Fact]
    public void Transpile_ArrayDeclaration_EmitsPsArray()
    {
        var result = PsEmitter.Transpile("arr=(a b c)");
        // Elements route through EmitAssignmentValue now (bare literals → double-quoted),
        // so a "$x" element expands and $'a\'b' stays balanced (var-expansion fix).
        Assert.Equal("$arr = @(\"a\",\"b\",\"c\"); if ($?) { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_ArrayIndexAccess_EmitsPsIndex()
    {
        var result = PsEmitter.Transpile("echo \"${arr[0]}\"");
        Assert.Contains("$(if ($null -eq $arr) { $env:arr } else { $arr['0'] })", result); // quoted: one word, no splitting
    }

    [Fact]
    public void Transpile_ArrayAllElements_EmitsPsArrayRef()
    {
        var result = PsEmitter.Transpile("echo ${arr[@]}");
        Assert.Contains("$(if ($arr -is [System.Collections.IDictionary]) { $arr.Values } else { $(if ($null -ne $arr) { $arr } else { @($env:arr) -ne $null }) })", result);
    }

    [Fact]
    public void Transpile_ArrayLength_EmitsPsCount()
    {
        var result = PsEmitter.Transpile("echo ${#arr[@]}");
        Assert.Contains("ConvertTo-BashWords", result);
        Assert.Contains("$(if ($arr -is [System.Collections.IDictionary]) { $arr.Count } elseif ($arr -is [System.Collections.ICollection]) { $arr.Count } elseif ($null -ne $arr) { @($arr).Count } elseif ($null -ne $env:arr) { 1 } else { 0 })", result);
    }

    [Fact]
    public void Transpile_ArrayIteration_EmitsForEachOverArray()
    {
        var result = PsEmitter.Transpile("for item in ${arr[@]}; do echo $item; done");
        // Unquoted, each element is split and globbed again (arr=('a b' c) iterates a, b, c).
        Assert.Contains(":__psbash_l0 foreach ($__psbash_lv0 in " + PsBuild.ListFieldsArray("@($(if ($arr -is [System.Collections.IDictionary]) { $arr.Values } else { $(if ($null -ne $arr) { $arr } else { @($env:arr) -ne $null }) }))") + ") {", result);
        Assert.Contains("[PsBash.Cmdlets.BashVariableStore]::Set('item', [string]($__psbash_lv0)); Invoke-BashEcho $env:item }", result);
    }

    [Fact]
    public void Transpile_DeclareAssociativeArray_EmitsHashtable()
    {
        var result = PsEmitter.Transpile("declare -A map");
        // A scalar map becomes element 0; an indexed map is refused (ArrayKindGuard).
        Assert.Equal(PsBuild.ArrayKindGuard("declare", "map", toAssoc: true,
            "if ($global:map -isnot [System.Collections.IDictionary]) { $global:map = [PsBash.Cmdlets.BashAssoc]::Unset(); if ($null -ne $env:map) { $global:map['0'] = $env:map } }; $global:LASTEXITCODE = 0"), result);
    }

    [Fact]
    public void Transpile_AssociativeArrayAssignment_EmitsHashtableEntry()
    {
        var result = PsEmitter.Transpile("map[key]=val");
        // A key that is not a plain integer may be arithmetic on an indexed array (`a[1/0]=x` discards the line).
        Assert.Equal(PsBuild.DiscardLineScope("$global:LASTEXITCODE = 0; if ($null -eq $map -and $null -ne $env:map) { $map = @($env:map) }; $map = Set-BashElement $map \"key\" \"val\" -Written 'map[key]'"), result);
    }

    // Oracle: `b=(1); i=-5; b[$i]=x; echo no` prints "t.sh: line 1: b[$i]: bad array subscript" and drops the rest of the
    // line: the element is named as written, and a negative literal index also gets the line scope. REGRESSION: it said
    // "bash: -5: bad array subscript" and ran `echo no`.
    [Theory]
    [InlineData("b[$i]=x; echo no", "-Written 'b[$i]'")]
    [InlineData("b[-5]=x; echo no", "-Written 'b[-5]'")]
    public void Transpile_ElementAssignment_NamesTheElementAsWrittenAndCanDropTheLine(string bash, string written)
    {
        var ps = PsEmitter.Transpile(bash)!;
        Assert.Contains(written, ps);
        Assert.True(PsBuild.CanDiscardLine(ps), ps);
    }

    // Oracle: bash `c[$i]=v` assigns element $i (the subscript was the literal text '$i') and `a[2]=x` on a
    // 2-element array appends (PowerShell threw "Index was outside the bounds of the array").
    [Theory]
    [InlineData("c[$i]=v", "Set-BashElement $c \"$env:i\" \"v\"")]
    [InlineData("a[i+1]=x", "Set-BashElement $a \"i+1\" \"x\"")]
    [InlineData("a[2]+=x", "Set-BashElement $a \"2\" \"x\" -Append")]
    public void Transpile_IndexedElementAssignment_GoesThroughSetBashElement(string bash, string expected)
    {
        Assert.Contains(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_AssociativeArrayAccess_EmitsHashtableAccess()
    {
        var result = PsEmitter.Transpile("echo \"${map[key]}\"");
        Assert.Contains("$($__psbI = $(if ($map -is [System.Collections.IDictionary]) { 'key' } else { [long]$(Invoke-BashArith 'key' -Subscript) }); if ($null -ne $map) { $map[$__psbI] } elseif ($__psbI -eq 0) { $env:map } elseif ($__psbI -lt 0) { ", result);
    }

    [Fact]
    public void Transpile_BasicHeredoc_EmitsDoubleQuoteHereString()
    {
        var result = PsEmitter.Transpile("cat <<EOF\nline 1\nline 2\nEOF");

        Assert.Equal("@\"\nline 1\nline 2\n\n\"@ | Emit-BashLine | Invoke-BashCat", result);
    }

    [Fact]
    public void Transpile_HeredocWithVariableExpansion_EmitsPsEnvVar()
    {
        var result = PsEmitter.Transpile("cat <<EOF\nhello $NAME\nEOF");

        Assert.Equal("@\"\nhello $env:NAME\n\n\"@ | Emit-BashLine | Invoke-BashCat", result);
    }

    [Fact]
    public void Transpile_QuotedDelimiter_EmitsSingleQuoteHereString()
    {
        var result = PsEmitter.Transpile("cat <<'EOF'\nhello $NAME\nEOF");

        Assert.Equal("@'\nhello $NAME\n\n'@ | Emit-BashLine | Invoke-BashCat", result);
    }

    // A body line that IS the PowerShell here-string terminator (`"@`) would close
    // the @"..."@ string early — bash prints it literally, ps-bash used to throw
    // "missing terminator". The emitter must fall back to an ordinary double-quoted
    // string (same value, expansion preserved) and never emit @".
    [Fact]
    public void Transpile_ExpandingHeredocBodyHasTerminatorLine_FallsBackToQuotedString()
    {
        var result = PsEmitter.Transpile("cat <<EOF\nbefore\n\"@\nafter\nEOF");

        Assert.DoesNotContain("@\"", result);
        Assert.Equal("\"before\n`\"@\nafter\n\" | Emit-BashLine | Invoke-BashCat", result);
    }

    // The literal-heredoc analogue: a body line of `'@` would close @'...'@ early.
    [Fact]
    public void Transpile_LiteralHeredocBodyHasTerminatorLine_FallsBackToSingleQuotedString()
    {
        var result = PsEmitter.Transpile("cat <<'EOF'\nbefore\n'@\nafter\nEOF");

        Assert.DoesNotContain("@'", result);
        Assert.Equal("'before\n''@\nafter\n' | Emit-BashLine | Invoke-BashCat", result);
    }

    // End-to-end: a command after a heredoc whose body has an unbalanced quote
    // must still be parsed. Before the lexer skipped bodies, the lone " folded the
    // delimiter line and `echo DONE` into one token, so the post-heredoc command
    // vanished from the transpiled output.
    [Fact]
    public void Transpile_CommandAfterHeredocWithUnbalancedQuoteInBody_NotSwallowed()
    {
        var result = PsEmitter.Transpile("cat <<EOF\nval=\"oops\nmore\nEOF\necho DONE");

        Assert.Contains("Invoke-BashCat", result);
        Assert.Contains("DONE", result);
    }

    // Stacked heredocs end-to-end: bash connects only the LAST heredoc to stdin (so
    // `beta`, not `alpha`, is the body), and the command after both bodies survives.
    // The first body must still be consumed by the scanner so its lines aren't
    // mistaken for commands.
    [Fact]
    public void Transpile_StackedHeredocs_LastBodyUsedAndTrailingCommandSurvives()
    {
        var result = PsEmitter.Transpile("cat <<A <<B\nalpha\nA\nbeta\nB\necho DONE");

        Assert.Contains("beta", result);     // last heredoc → stdin
        Assert.DoesNotContain("alpha", result); // first heredoc opened then discarded
        Assert.Contains("DONE", result);     // trailing command not swallowed
    }

    [Fact]
    public void Transpile_BackslashDelimiter_EmitsLiteralHereString()
    {
        // `<<\EOF` disables expansion exactly like `<<'EOF'` — $NAME must stay literal,
        // and the literal single-quote here-string form (@'...'@) must be used.
        var result = PsEmitter.Transpile("cat <<\\EOF\nhello $NAME\nEOF");

        Assert.Equal("@'\nhello $NAME\n\n'@ | Emit-BashLine | Invoke-BashCat", result);
    }

    [Fact]
    public void Transpile_MidWordBackslashDelimiter_EmitsLiteralHereString()
    {
        // A backslash ANYWHERE in the delimiter (here `E\OF`) disables expansion; the
        // backslash is stripped so the terminator line `EOF` still matches.
        var result = PsEmitter.Transpile("cat <<E\\OF\nhello $NAME\nEOF");

        Assert.Equal("@'\nhello $NAME\n\n'@ | Emit-BashLine | Invoke-BashCat", result);
    }

    [Fact]
    public void Transpile_StripTabsBackslashDelimiter_EmitsLiteralHereString()
    {
        // `<<-\EOF` combines tab-stripping with backslash-quoting (non-expanding).
        var result = PsEmitter.Transpile("cat <<-\\EOF\nhello $NAME\nEOF");

        Assert.Equal("@'\nhello $NAME\n\n'@ | Emit-BashLine | Invoke-BashCat", result);
    }

    // Bug: the heredoc body was rebuilt by space-joining lexer tokens, which
    // split punctuation (`(` `)` `<` `>`) into operator tokens and re-joined
    // them with spaces — so a git commit message piped through a heredoc came
    // back as "best-ranked ( score-desc, newest-first ) < x@y.z >". The body is
    // raw text and must be sliced verbatim from source.
    [Fact]
    public void Transpile_HeredocBodyWithPunctuation_PreservedVerbatim()
    {
        var result = PsEmitter.Transpile("cat <<'EOF'\nbest-ranked (score-desc, newest-first) <x@y.z>\nEOF");

        Assert.Equal("@'\nbest-ranked (score-desc, newest-first) <x@y.z>\n\n'@ | Emit-BashLine | Invoke-BashCat", result);
    }

    // Bug: the lexer collapses runs of whitespace, so a token-joined body lost
    // the original spacing. Raw slicing keeps it.
    [Fact]
    public void Transpile_HeredocBodyWithRunsOfSpaces_PreservesSpacing()
    {
        var result = PsEmitter.Transpile("cat <<'EOF'\na    b      c\nEOF");

        Assert.Equal("@'\na    b      c\n\n'@ | Emit-BashLine | Invoke-BashCat", result);
    }

    // Bug: the lexer drops '#' comment lines, so a body line beginning with '#'
    // vanished from the token stream. Raw slicing recovers it.
    [Fact]
    public void Transpile_HeredocBodyWithHashLine_NotDroppedAsComment()
    {
        var result = PsEmitter.Transpile("cat <<'EOF'\n# !/bin/sh style line\nEOF");

        Assert.Equal("@'\n# !/bin/sh style line\n\n'@ | Emit-BashLine | Invoke-BashCat", result);
    }

    // Bug: '#' begins a comment only at a word boundary in bash; a '#' mid-word
    // is literal. The lexer broke words on '#' and ate the rest as a comment, so
    // "abc#def" lost "#def" and URLs lost their fragment.
    [Fact]
    public void Transpile_HashMidWord_KeptAsLiteral()
    {
        Assert.Equal("Invoke-BashEcho abc#def", PsEmitter.Transpile("echo abc#def"));
        Assert.Equal("Invoke-BashEcho http://x/p#section", PsEmitter.Transpile("echo http://x/p#section"));
    }

    // Bug: command-substitution boundary scanning ignored quotes, so a ')' inside
    // a string closed the $( ) early — "$(grep \")\" f)" leaked "f)" out of the
    // sub. Boundary scanning is now quote-aware (shared with the lexer).
    [Fact]
    public void Transpile_CommandSub_QuotedCloseParen_NotTreatedAsClose()
    {
        var result = PsEmitter.Transpile("echo $(grep \")\" file.txt)");

        Assert.Contains("Invoke-BashGrep \")\" file.txt", result);
        Assert.DoesNotContain("file.txt)\"", result); // no leaked operand outside the sub
    }

    // Bug: the double-quote scanner terminated at the first inner '"', breaking a
    // $(...) embedded in a double-quoted word. It now recurses through $(...).
    [Fact]
    public void Transpile_NestedDoubleQuoteInCommandSubInDoubleQuote_Intact()
    {
        var result = PsEmitter.Transpile("echo \"$(echo \"hi there\")\"");

        // The quoted $( ) is emitted as a bare value, never inside a PS "…" string, so the
        // inner "hi there" is not nested in anything (see TryEmitJoinedWord: PowerShell finds
        // a string's $( ) end by naive paren counting, so command text never goes in one).
        Assert.Equal(
            "Invoke-BashEcho $((@(Invoke-BashEcho \"hi there\" | ConvertTo-BashCapture -Join)))",
            result);
    }

    // Bug: process-substitution boundary scanning ignored quotes too.
    [Fact]
    public void Transpile_ProcessSub_QuotedCloseParen_NotTreatedAsClose()
    {
        var result = PsEmitter.Transpile("cat <(grep \")\" a)");

        Assert.Contains("Invoke-BashGrep \")\" a", result);
    }

    [Fact]
    public void Transpile_DLessDash_StripsLeadingTabs()
    {
        var result = PsEmitter.Transpile("cat <<-EOF\n\tline 1\n\tline 2\nEOF");

        Assert.Equal("@\"\nline 1\nline 2\n\n\"@ | Emit-BashLine | Invoke-BashCat", result);
    }

    [Fact]
    public void Transpile_HeredocWithCommandArgs_PipesToCommand()
    {
        var result = PsEmitter.Transpile("grep -i foo <<EOF\nhello foo\nbar\nEOF");

        Assert.Equal("@\"\nhello foo\nbar\n\n\"@ | Emit-BashLine | Invoke-BashGrep '-i' foo", result);
    }

    // Bug: a heredoc followed by `| && ;` on the SAME line had its body computed
    // from the parser's token cursor, so the operator tail landed in the body AND
    // was parsed as code. The lexer already knows the exact body span; these pin
    // the three bash-oracle repros for that.
    [Fact]
    public void Transpile_HeredocFollowedByPipe_TailIsNotInBody()
    {
        var result = PsEmitter.Transpile("cat <<EOF | tr a-z A-Z\nlower $((2+3))\nEOF");

        // The here-string body is only the heredoc body line; the `| tr a-z A-Z`
        // tail must be a pipe to Invoke-BashTr, never text inside the body.
        Assert.Contains("@\"\nlower $(Invoke-BashArith '2+3')\n\n\"@", result);
        Assert.DoesNotContain("| tr a-z A-Z\\n", result);
        Assert.EndsWith("Invoke-BashTr a-z A-Z" + PsBuild.DiscardLineScope("").Substring(PsBuild.DiscardLineScope("").IndexOf(" } catch", StringComparison.Ordinal)), result);
    }

    [Fact]
    public void Transpile_HeredocFollowedByAndIf_TailIsNotInBody()
    {
        var result = PsEmitter.Transpile("cat <<EOF && echo ok\nhello\nEOF");

        Assert.Equal("@\"\nhello\n\n\"@ | Emit-BashLine | Invoke-BashCat; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) && Invoke-BashEcho ok", result);
    }

    [Fact]
    public void Transpile_TwoHeredocsOnSameLineSemicolon_BothBodiesCorrect()
    {
        var result = PsEmitter.Transpile("cat <<A; cat <<B\nfirst\nA\nsecond\nB");

        Assert.Contains("@\"\nfirst\n\n\"@", result);
        Assert.Contains("@\"\nsecond\n\n\"@", result);
        Assert.DoesNotContain("second\nB", result);
    }

    // ── Regression tests: bugs found in integration testing ─────────────────

    // Bug: BraceExpansionTransform/parser expanded awk '{print $1, $3}' as
    // comma brace expansion because it contained a comma inside braces.
    [Fact]
    public void Transpile_AwkWithCommaInsideBraces_NotBraceExpanded()
    {
        // awk standalone: mapped through Invoke-BashAwk; braces+comma must NOT be brace-expanded
        var result = PsEmitter.Transpile("awk '{print $1, $3}' file.txt");
        Assert.Equal("Invoke-BashAwk '{print $1, $3}' file.txt", result);
        Assert.DoesNotContain("@(", result); // no brace expansion array
    }

    [Fact]
    public void Transpile_AwkInPipelineWithFlagAndCommaExpression_NotBraceExpanded()
    {
        // awk in a pipeline gets Invoke-BashAwk; braces+comma still must not be expanded
        var result = PsEmitter.Transpile("echo \"a,b,c\" | awk -F, '{print $1, $3}'");
        Assert.Equal("Invoke-BashEcho \"a,b,c\" | Invoke-BashAwk '-F,' '{print $1, $3}'", result);
        Assert.DoesNotContain("@(", result);
    }

    [Fact]
    public void Transpile_AwkWithMultipleFields_NotBraceExpanded()
    {
        // standalone awk — braces with multiple commas must not be expanded
        var result = PsEmitter.Transpile("awk '{print $1, $2, $3}'");
        Assert.Equal("Invoke-BashAwk '{print $1, $2, $3}'", result);
        Assert.DoesNotContain("@(", result);
    }

    // Bug: parameter expansion inside double quotes wasn't subexpression-wrapped
    [Fact]
    public void Transpile_VarExpansionInsideDoubleQuotes_EmitsDollarEnvInString()
    {
        var result = PsEmitter.Transpile("echo \"hello $NAME\"");
        Assert.Equal("Invoke-BashEcho \"hello $env:NAME\"", result);
    }

    [Fact]
    public void Transpile_BracedVarInsideDoubleQuotes_EmitsDollarEnv()
    {
        var result = PsEmitter.Transpile("echo \"${FOO} world\"");
        Assert.Equal("Invoke-BashEcho \"$env:FOO world\"", result);
    }

    // Bug: [void]() wrapping needed when assignment is chained with && or ||
    [Fact]
    public void Transpile_ExportWithAndChain_WrapsInVoid()
    {
        // The export assignment keeps its [void](...) wrap; the `echo $FOO`
        // operand goes through the RC-7 word-split splat (bare unquoted env
        // var). The splat command is wrapped in $(& { ... }) so it stays a
        // single and-or-list element.
        var result = PsEmitter.Transpile("export FOO=bar && echo $FOO");
        Assert.Equal(
            "[void]($($global:LASTEXITCODE = 0; $env:FOO = \"bar\"; [PsBash.Cmdlets.BashVariableStore]::Export('FOO'))) && $(& { $__bashsplat0 = " +
            PsBuild.WordSplitArray("$env:FOO") + "; " +
            "Invoke-BashEcho @__bashsplat0 })",
            result);
    }

    [Fact]
    public void Transpile_AssignmentWithOrChain_WrapsInVoid()
    {
        var result = PsEmitter.Transpile("x=1 || Invoke-BashEcho failed");
        Assert.Contains("[void]", result);
        Assert.DoesNotContain("True\n", result);
    }

    // Bug: != in [ ] test — lexer splits ! and =word as separate tokens
    [Fact]
    public void Transpile_SingleBracketNotEqual_EmitsCorrectly()
    {
        var result = PsEmitter.Transpile("[ \"$A\" != \"$B\" ] && echo diff");
        Assert.Contains("$env:A -cne $env:B", result);   // case-sensitive string inequality
        Assert.Contains("$env:A", result);
        Assert.Contains("$env:B", result);
    }

    [Fact]
    public void Transpile_ExtendedTestNotEqual_UnquotedRhsIsRuntimePattern()
    {
        // Unquoted $B is pattern text (B='a*' matches abc); a wholly quoted "$B" is literal.
        var result = PsEmitter.Transpile("[[ $A != $B ]]");
        Assert.Contains("-not [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($env:A, ($env:B))", result);
        var quoted = PsEmitter.Transpile("[[ $A != \"$B\" ]]");
        Assert.Contains("-not [PsBash.Cmdlets.BashPatternMatch]::StringEquals($env:A,", quoted);
    }

    [Fact]
    public void Transpile_ExtendedTestEqual_QuotedPartOfRuntimePatternIsEscaped()
    {
        // "$S"b: the quoted expansion's glob chars are literal; /tmp/ in a pattern is text, not a path.
        var result = PsEmitter.Transpile("[[ $A == \"$S\"b ]]");
        Assert.Contains("MatchesPattern($env:A, ('' + ([PsBash.Cmdlets.BashGlobText]::Escape(\"$env:S\")) + 'b'))", result);
        var tmp = PsEmitter.Transpile("[[ $A == /tmp/$x ]]");
        Assert.Contains("MatchesPattern($env:A, ('' + '/tmp/' + ($env:x)))", tmp);
    }

    // IoNumber reclassification edge cases
    [Fact]
    public void Transpile_StderrToStdout_2And1Passthrough()
    {
        var result = PsEmitter.Transpile("cmd 2>&1");
        Assert.Equal("Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -MergeErrors", result);
    }

    [Fact]
    public void Transpile_StdoutAndStderrToDevNull_EmitsBothNulls()
    {
        var result = PsEmitter.Transpile("cmd > /dev/null 2>&1");
        Assert.Equal("cmd >$null 2>&1", result);
    }

    [Fact]
    public void Transpile_StderrToFile_EmitsFileRedirect()
    {
        var result = PsEmitter.Transpile("cmd 2> err.log");
        Assert.Equal("Invoke-BashNative -ExactOutput -- cmd 2>&1 | Invoke-BashRedirect -ErrorPath err.log", result);
    }

    // The fd model (AppendRedirectTail): bash applies redirects left to right, per fd, last wins.
    // PowerShell rejects redirecting a stream twice, so a repeated redirect was a parse error for
    // the whole script; superseded file targets are still opened (created / truncated) by bash.
    [Theory]
    [InlineData("cmd >/dev/null >/dev/null", "cmd >$null")]
    [InlineData("cmd 2>/dev/null 2>/dev/null", "cmd 2>$null")]
    [InlineData("cmd &>/dev/null 2>&1", "cmd >$null 2>&1")]
    [InlineData("cmd >a >b", "Invoke-BashNative -ExactOutput -- cmd | Invoke-BashRedirect -Path b -Truncate @(& { $args } a)")]
    [InlineData("cmd >p >q >r", "Invoke-BashNative -ExactOutput -- cmd | Invoke-BashRedirect -Path r -Truncate @(& { $args } p q)")]
    [InlineData("cmd >>s >u", "Invoke-BashNative -ExactOutput -- cmd | Invoke-BashRedirect -Path u -Touch @(& { $args } s)")]
    // -OpenPlan: an open error of f2 is reported into f1 (fd 2 pointed there); docs/specs/error-handling.md.
    [InlineData("cmd 2>f1 2>f2", "Invoke-BashNative -ExactOutput -- cmd 2>&1 | Invoke-BashRedirect -ErrorPath f2 -Truncate @(& { $args } f1) -OpenPlan 't0 e:t0'")]
    [InlineData("cmd >/dev/null >f", "Invoke-BashNative -ExactOutput -- cmd | Invoke-BashRedirect -Path f")]
    [InlineData("cmd >f >/dev/null", "Invoke-BashNative -ExactOutput -- cmd | Invoke-BashRedirect -Path $null -Truncate @(& { $args } f)")]
    [InlineData("cmd 2>>e", "Invoke-BashNative -ExactOutput -- cmd 2>&1 | Invoke-BashRedirect -ErrorPath e -ErrorAppend")]
    [InlineData("cmd >o 2>e", "Invoke-BashNative -ExactOutput -- cmd 2>&1 | Invoke-BashRedirect -Path o -ErrorPath e")]
    [InlineData("cmd >o 2>/dev/null", "Invoke-BashNative -ExactOutput -- cmd 2>$null | Invoke-BashRedirect -Path o")]
    [InlineData("cmd >/dev/null 2>e", "Invoke-BashNative -ExactOutput -- cmd 2>&1 | Invoke-BashRedirect -Path $null -ErrorPath e")]
    // `2>&1 >o`: stderr dup'd to the ORIGINAL stdout before stdout moves — it flows on, not into o.
    [InlineData("cmd 2>&1 >o", "Invoke-BashNative -ExactOutput -- cmd 2>&1 | Invoke-BashRedirect -Path o -PassErrors -OpenPlan 'p:out'")]
    [InlineData("cmd >o 2>&1", "Invoke-BashNative -- cmd 2>&1 | Invoke-BashRedirect -Path o")]
    public void Transpile_RedirectFdModel_LastWinsPerFd(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_RedirectFdModel_UserFd_IsOpenedAroundTheCommand()
    {
        // fd 3 is outside the model: the descriptor is opened for the command and put back after it (it was PowerShell's
        // warning stream, `cmd 3>f`). The command runs only when it opened: bash never runs `cmd 3>/nodir/f`.
        Assert.StartsWith("& { $__psbash_fdSave = Save-BashFd 3; Invoke-BashExecFd 3 '>' f; $__psbash_fdOk = $global:LASTEXITCODE -eq 0; try { if ($__psbash_fdOk) { cmd; $global:__BashRedirectFailed = $false } else { $global:LASTEXITCODE = 1;", PsEmitter.Transpile("cmd 3>f"));
    }

    // `echo hi 9>&1` / `9>f.txt` / `9>&-`: fd 7+ is no PowerShell stream. `9>f.txt` was a literal argument ("hi 9>f.txt"),
    // `9>&1` ended in PowerShell's background `&` (the command ran as a job). Opened around the command instead.
    [Theory]
    [InlineData("echo hi 9>&1", "& { $__psbash_fdSave = Save-BashFd 9; Invoke-BashExecFd 9 '>&' 1; $__psbash_fdOk = $global:LASTEXITCODE -eq 0; try { if ($__psbash_fdOk) { Invoke-BashEcho hi; $global:__BashRedirectFailed = $false } else { $global:LASTEXITCODE = 1;")]
    [InlineData("echo hi 9>f.txt", "& { $__psbash_fdSave = Save-BashFd 9; Invoke-BashExecFd 9 '>' f.txt; $__psbash_fdOk = $global:LASTEXITCODE -eq 0; try { if ($__psbash_fdOk) { Invoke-BashEcho hi; $global:__BashRedirectFailed = $false } else { $global:LASTEXITCODE = 1;")]
    [InlineData("echo hi 9>&-", "& { $__psbash_fdSave = Save-BashFd 9; Invoke-BashExecFd 9 '>&' -; $__psbash_fdOk = $global:LASTEXITCODE -eq 0; try { if ($__psbash_fdOk) { Invoke-BashEcho hi; $global:__BashRedirectFailed = $false } else { $global:LASTEXITCODE = 1;")]
    [InlineData("read -u 7 l 7<in.txt", "& { $__psbash_fdSave = Save-BashFd 7; Invoke-BashExecFd 7 '<' in.txt; $__psbash_fdOk = $global:LASTEXITCODE -eq 0; try { if ($__psbash_fdOk) {")]
    // `cmd 3<&0`: fd 3 names the shell's stdin for the command (the table's dup of 0). It was dropped as a comment.
    [InlineData("cmd 3<&0", "& { $__psbash_fdSave = Save-BashFd 3; Invoke-BashExecFd 3 '<&' 0; $__psbash_fdOk = $global:LASTEXITCODE -eq 0; try { if ($__psbash_fdOk) {")]
    public void Transpile_HighDescriptorOnASimpleCommand_IsOpenedAroundIt(string bash, string prefix)
        => Assert.StartsWith(prefix, PsEmitter.Transpile(bash));



    // `cmd >&2` pipes into Write-BashHostStderr, which writes each record to PowerShell's
    // ERROR STREAM (not $Host.UI.WriteErrorLine, which no redirection can see), so an
    // enclosing `2>/dev/null` / `2>&1` / `2> f` applies to it; the host delivers it as stderr.
    // `>&2` copies fd 2's CURRENT target (bash dup2, left to right): after `2>/dev/null` stdout is
    // discarded, before it stdout still reaches the terminal's stderr; `>f >&2` still truncates f;
    // `2>f >&2` sends both to f. Oracle: StderrRedirectDifferentialTests.
    [Theory]
    [InlineData("echo x >&2 2>/dev/null", "Invoke-BashEcho x 2>$null | Write-BashHostStderr")]
    [InlineData("echo x 2>/dev/null >&2", "Invoke-BashEcho x >$null 2>&1")]
    [InlineData("echo x 2>&1 >&2", "Invoke-BashEcho x 2>&1 | Invoke-BashRedirect -MergeErrors")]
    [InlineData("echo x >&2 2>&1", "Invoke-BashEcho x | Write-BashHostStderr")]
    [InlineData("echo x >f >&2", "Invoke-BashEcho x | Invoke-BashRedirect -Truncate @(& { $args } f) | Write-BashHostStderr")]
    [InlineData("echo x 2>f >&2", "Invoke-BashEcho x 2>&1 | Invoke-BashRedirect -Path f")]
    [InlineData("echo x >&2 2>f", "Invoke-BashEcho x 2>&1 | Invoke-BashRedirect -ErrorPath f | Write-BashHostStderr")]
    [InlineData("echo x >&2 >f", "Invoke-BashEcho x | Invoke-BashRedirect -Path f")]
    [InlineData("{ echo e >&2; } 2>/dev/null", ". { Invoke-BashEcho e | Write-BashHostStderr } 2>$null")]
    public void Transpile_StdoutDupToStderr_AppliedInRedirectOrder(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_StdoutToStderr_EmitsHostStderrPipe()
    {
        var result = PsEmitter.Transpile("echo hello >&2");
        Assert.Equal("Invoke-BashEcho hello | Write-BashHostStderr", result);
    }

    [Fact]
    public void Transpile_ExplicitFd1ToStderr_EmitsHostStderrPipe()
    {
        var result = PsEmitter.Transpile("echo hello 1>&2");
        Assert.Equal("Invoke-BashEcho hello | Write-BashHostStderr", result);
    }

    // Backslash escapes inside double quotes
    [Fact]
    public void Transpile_BackslashNInDoubleQuotes_PreservedAsLiteral()
    {
        // \n inside double quotes stays as-is in word output
        var result = PsEmitter.Transpile("echo \"line1\\nline2\"");
        Assert.Contains("line1", result);
        Assert.Contains("line2", result);
    }

    [Fact]
    public void Transpile_BackslashDollarInDoubleQuotes_LiteralDollar()
    {
        // \$ escapes the dollar — should not become $env:
        var result = PsEmitter.Transpile("echo \"cost \\$5\"");
        Assert.Contains("$5", result);
        Assert.DoesNotContain("$env:5", result);
    }

    [Fact]
    public void Transpile_BackslashQuoteInDoubleQuotes_LiteralQuote()
    {
        var result = PsEmitter.Transpile("echo \"say \\\"hi\\\"\"");
        Assert.Contains("hi", result);
    }

    // Brace expansion: leading-zero edge cases (real bug from IsPlainInteger)
    [Fact]
    public void Transpile_BraceRangeLeadingZero_EmitsStringArray()
    {
        var result = PsEmitter.Transpile("echo {01..05}");
        // Should emit padded strings, NOT 1..5 range operator
        Assert.Contains("'01'", result);
        Assert.Contains("'05'", result);
        Assert.DoesNotContain("1..5", result);
    }

    [Fact]
    public void Transpile_BraceRangeNoLeadingZero_EmitsRangeOperator()
    {
        var result = PsEmitter.Transpile("echo {1..5}");
        Assert.Contains("1..5", result);
        Assert.DoesNotContain("'01'", result);
    }

    // --- Regression tests for reported runtime issues ---

    [Fact]
    public void Transpile_XargsWithBraces_QuotesBracesToPreventScriptBlockParsing()
    {
        // Issue 14: -I{} was parsed by PowerShell as -I + empty scriptblock
        var result = PsEmitter.Transpile("echo test | xargs -I{} echo \"found: {}\"");

        Assert.Contains("'-I{}'", result);
    }

    // xargs is on OrderedArgCommands: xargs's own flags AND the flags of the command it runs
    // are all single-quoted, so none can prefix-match a cmdlet/common parameter (`-a` of
    // `basename -a` matched Invoke-BashXargs's -Arguments: "Missing an argument ... 'Arguments'").
    [Theory]
    [InlineData("xargs -0 basename -a", "Invoke-BashXargs '-0' basename '-a'")]
    [InlineData("xargs grep -i foo", "Invoke-BashXargs grep '-i' foo")]
    [InlineData("xargs -n1 echo -e x", "Invoke-BashXargs '-n1' echo '-e' x")]
    [InlineData("xargs -P2 -n1 ls -d", "Invoke-BashXargs '-P2' '-n1' ls '-d'")]
    [InlineData("xargs -I {} cp -v {} dst/", "Invoke-BashXargs '-I' \"{}\" cp '-v' \"{}\" dst/")]
    [InlineData("xargs -i echo x", "Invoke-BashXargs '-i' echo x")]
    [InlineData("xargs -d , -n 1 echo", "Invoke-BashXargs '-d' ',' '-n' 1 echo")]
    // Other wrappers that run a foreign command line: the inner argv is quoted too.
    [InlineData("env FOO=1 grep -i x f", "Invoke-BashEnv FOO=1 grep '-i' x f")]
    [InlineData("env basename -a a/b", "Invoke-BashEnv basename '-a' a/b")]
    [InlineData("find . -exec grep -i x {} \\;", "Invoke-BashFind . '-exec' grep '-i' x \"{}\" `;")]
    [InlineData("find . -exec basename -a {} +", "Invoke-BashFind . '-exec' basename '-a' \"{}\" +")]
    public void Transpile_XargsDashLiterals_AreAllSingleQuoted(string bash, string expected)
    {
        Assert.Contains(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_HeadWithHeredoc_ParsesCorrectly()
    {
        // Issue 7: head -n 2 << EOF was misparsed as head -n 2<<EOF
        // (2 was reclassified as IoNumber). Now 2 stays as a word arg.
        var result = PsEmitter.Transpile("head -n 2 << EOF\nline1\nline2\nline3\nEOF");

        Assert.Contains("Invoke-BashHead '-n' 2", result);
        Assert.Contains("line1", result);
    }

    [Fact]
    public void Transpile_WcHeredoc_EmitsHereStringPipedToWc()
    {
        // Issue 8: wc -l with heredoc input
        var result = PsEmitter.Transpile("wc -l << EOF\nhello\nworld\nEOF");

        Assert.Contains("Invoke-BashWc '-l'", result);
        Assert.Contains("hello", result);
        Assert.Contains("world", result);
    }

    [Fact]
    public void Transpile_MultipleHeredocs_UsesLastForStdin()
    {
        var result = PsEmitter.Transpile("cat <<EOF1 <<EOF2\nfirst\nEOF1\nsecond\nEOF2");

        Assert.Contains("second", result);
        Assert.Contains("Invoke-BashCat", result);
    }

    [Fact]
    public void Transpile_AwkWithFieldSepComma_QuotesFlag()
    {
        // Issue 6: awk -F, should quote the flag to prevent PS array interpretation
        var result = PsEmitter.Transpile("echo test | awk -F, '{print $1, $3}'");

        Assert.Contains("Invoke-BashAwk", result);
        Assert.Contains("'-F,'", result);
    }

    [Fact]
    public void Transpile_TrWithEscapeChar_PassesThrough()
    {
        // Issue 12: tr ' ' '\n' should pass through literal \n for runtime expansion
        var result = PsEmitter.Transpile("echo test | tr ' ' '\\n'");

        Assert.Contains("Invoke-BashTr", result);
    }

    // ── Real-world pattern coverage (from web audit) ──────────────────────────

    // Array literal: single-quoted elements must not double-quote
    [Fact]
    public void Transpile_ArrayLiteralSingleQuoted_NoDoubledQuotes()
    {
        var result = PsEmitter.Transpile("Fruits=('Apple' 'Banana' 'Orange')");
        Assert.Contains("@('Apple','Banana','Orange')", result);
        Assert.DoesNotContain("''Apple''", result);
    }

    [Fact]
    public void Transpile_ArrayAppend_EmitsPlusEquals()
    {
        var result = PsEmitter.Transpile("Fruits+=('Watermelon')");
        Assert.Contains("$Fruits = [PsBash.Cmdlets.BashIndexedArray]::Append(($Fruits ?? ${env:Fruits}), @('Watermelon'))", result);
    }

    [Theory]
    // No `declare -A` in sight: indexed with arithmetic subscripts, unless associative at run time (a sourced declare).
    [InlineData("a=([k1]=v1 [k2]=v2)", true)]
    [InlineData("b=([n]=x [0]=z)", true)]
    // Known associative: the keys are strings, no run-time choice.
    [InlineData("declare -A m=([k]=v)", false)]
    [InlineData("declare -A m; m=([k]=v)", false)]
    public void Transpile_KeyedArrayLiteral_PicksTheKindAtRunTimeUnlessKnownAssociative(string bash, bool runTimeChoice)
    {
        var ps = PsEmitter.Transpile(bash)!;
        Assert.Equal(runTimeChoice, ps.Contains("-is [PsBash.Cmdlets.BashAssoc]"));
        Assert.Contains("[PsBash.Cmdlets.BashAssoc]::FromPairs(", ps);
        if (runTimeChoice) Assert.Contains("[PsBash.Cmdlets.BashSparseArray]::FromEntries([string](Invoke-BashArith ", ps);
    }

    [Fact]
    public void Transpile_AllNumericSubscripts_StayTheSparseLiteral()
    {
        var ps = PsEmitter.Transpile("d=([1]=one [4]=four)");
        Assert.Contains("[PsBash.Cmdlets.BashSparseArray]::FromEntries('1', ", ps);
        Assert.DoesNotContain("BashAssoc", ps);
    }

    // while read -r VAR (with flag) takes the same labelled read-loop path as plain `read VAR`
    [Fact]
    public void Transpile_WhileReadDashR_EmitsLabelledReadLoop()
    {
        var result = PsEmitter.Transpile("while read -r line; do echo $line; done");
        Assert.Contains(":__psbash_l0r while ($null -ne ($__psbash_rec0 = " + PsBuild.SharedStdinNextLine + "))", result);
        Assert.Contains("BashVariableStore]::Set('line', [string]([PsBash.Cmdlets.ReadFields]::One($_, $false)))", result);
    }

    // read -p "prompt" VAR -> Invoke-BashRead -p "prompt" VAR
    [Fact]
    public void Transpile_ReadWithPrompt_EmitsInvokeBashRead()
    {
        var result = PsEmitter.Transpile("read -p \"Enter name: \" NAME");
        Assert.Contains("Invoke-BashRead", result);
        Assert.Contains("Enter name:", result);
        Assert.Contains("NAME", result);
    }

    [Fact]
    public void Transpile_ReadNoPrompt_EmitsInvokeBashRead()
    {
        var result = PsEmitter.Transpile("read -r LINE");
        Assert.Equal("Invoke-BashRead -r LINE", result);
    }

    [Theory]
    [InlineData("set -u", "$global:__BashNounset = $true")]
    [InlineData("set +u", "$global:__BashNounset = $false")]
    [InlineData("set -o nounset", "$global:__BashNounset = $true")]
    [InlineData("set -eu", "$global:__BashNounset = $true")]
    [InlineData("set -euo pipefail", "$global:__BashPipefail = $true")]
    public void Transpile_SetNounset_TogglesTheRuntimeFlag(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_Nounset_PlainReadsCheckTheFlagButDefaultsDoNot()
    {
        var result = PsEmitter.Transpile("set -u; echo \"$a\" \"${b:-d}\" \"${c-d}\"")!;
        Assert.Contains("unbound variable", result);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result, "unbound variable"));
    }

    [Fact]
    public void Transpile_Nounset_PositionalReadsCheckTheParameterCount()
    {
        var result = PsEmitter.Transpile("set -u; echo $1 $@ $# $0")!;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(result, "unbound variable"));
        Assert.Contains("Count -lt 1)", result);
    }

    [Fact]
    public void Transpile_InheritedOptions_ApplyToTextThatNeverMentionsThem()
    {
        const string text = "false | true; echo $x";
        Assert.DoesNotContain("Invoke-BashPipeStage", PsEmitter.Transpile(text));
        PsEmitter.InheritedPipefail = true;
        PsEmitter.InheritedNounset = true;
        try
        {
            var result = PsEmitter.Transpile(text, PsBash.Core.Transpiler.TranspileContext.Eval);
            Assert.Contains("Invoke-BashPipeStage", result);
            Assert.Contains("unbound variable", result);
        }
        finally
        {
            PsEmitter.InheritedPipefail = false;
            PsEmitter.InheritedNounset = false;
        }
    }

    /// <summary>
    /// REGRESSION (v0.15.2): <c>set -e; eval "echo x &gt;/nodir/f; echo still"</c> printed <c>still</c> - eval text is
    /// transpiled at run time at nesting 0, so it got none of the caller's errexit checks. bash ends at the redirect.
    /// </summary>
    [Fact]
    public void Transpile_InheritedErrexit_EvalTextGetsTheRedirectFailureCheck()
    {
        const string text = "echo x >/nodir/f; echo still";
        Assert.DoesNotContain("__BashErrexit -and", PsEmitter.Transpile(text, PsBash.Core.Transpiler.TranspileContext.Eval));
        PsEmitter.InheritedErrexit = true;
        try
        {
            var result = PsEmitter.Transpile(text, PsBash.Core.Transpiler.TranspileContext.Eval)!;
            Assert.Contains("__BashErrexit -and", result);
            Assert.True(result.IndexOf("__BashErrexit -and", StringComparison.Ordinal) < result.IndexOf("still", StringComparison.Ordinal),
                "the check must come between the failing echo and the next command: " + result);
        }
        finally { PsEmitter.InheritedErrexit = false; }
    }

    [Fact]
    public void Transpile_InheritedErrTrap_EvalTextGetsTheErrTrapCheck()
    {
        PsEmitter.InheritedErrTrap = true;
        try { Assert.Contains("__BashErrexit -and", PsEmitter.Transpile("false; echo x", PsBash.Core.Transpiler.TranspileContext.Eval)); }
        finally { PsEmitter.InheritedErrTrap = false; }
    }

    [Theory]
    [InlineData("set -C", "__BashNoclobber = $true")]
    [InlineData("set +C", "__BashNoclobber = $false")]
    [InlineData("set -o noclobber", "__BashNoclobber = $true")]
    [InlineData("set -eC", "__BashNoclobber = $true")]
    public void Transpile_SetNoclobber_TogglesTheRuntimeFlag(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    /// <summary>
    /// <c>set -o errtrace</c> went only to the shopt table and <c>set -eE</c> dropped the <c>E</c> as inert, so the ERR trap
    /// never ran inside functions, subshells or jobs. Each spelling sets the flag the trap checks.
    /// </summary>
    [Theory]
    [InlineData("set -E", "__BashErrtrace = $true")]
    [InlineData("set +E", "__BashErrtrace = $false")]
    [InlineData("set -eE", "__BashErrtrace = $true")]
    [InlineData("set -Eeuo pipefail", "__BashErrtrace = $true")]
    [InlineData("set -eo errtrace", "__BashErrtrace = $true")]
    public void Transpile_SetErrtrace_TogglesTheRuntimeFlag(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    /// <summary><c>set -o errtrace</c> alone goes through the shopt table, which owns the flag (as for errexit).</summary>
    [Fact]
    public void Transpile_SetOErrtrace_GoesThroughTheShoptTable()
        => Assert.Contains("Invoke-BashShopt '-o' '-s' 'errtrace'", PsEmitter.Transpile("set -o errtrace"));

    /// <summary><c>[[ -o opt ]]</c> is the option-on test the test cmdlet owns; it was refused as an unsupported operator.</summary>
    [Theory]
    [InlineData("[[ -o pipefail ]]")]
    [InlineData("[[ ! -o errtrace ]]")]
    public void Transpile_DoubleBracketOptionTest_RunsTheTestCmdlet(string bash)
    {
        var ps = PsEmitter.Transpile(bash);
        Assert.Contains("Invoke-BashTest", ps);
        Assert.DoesNotContain("unsupported test operator", ps);
    }

    /// <summary>
    /// A background job is a subshell: under <c>set -e</c> its body leaves the JOB on a failure (<c>return</c>, never the
    /// script's <c>exit</c>), and its ERR trap is gated on errtrace. The body ran with no check at all.
    /// </summary>
    [Fact]
    public void Transpile_BackgroundGroup_ChecksErrexitInsideTheJob()
    {
        var ps = PsEmitter.Transpile("set -e\n{ false; echo x; } &\nwait")!;
        int job = ps.IndexOf("Invoke-BashBackground", StringComparison.Ordinal);
        Assert.True(job >= 0, ps);
        string body = ps[job..ps.IndexOf("Invoke-BashWait", StringComparison.Ordinal)];
        Assert.Contains("-ne 0) { return }", body);
        Assert.DoesNotContain("exit $global:LASTEXITCODE", body);
        Assert.Contains("$global:__BashErrtrace -and", body);
    }

    /// <summary>
    /// The ERR trap's <c>$LINENO</c>: an assignment, <c>[[ ]]</c> and <c>(( ))</c> report their own line (they kept the last
    /// simple command's), and inside <c>$( )</c> under errtrace a statement is checked with its line in the SCRIPT (the body
    /// is parsed from its own text, so its line 1 is the line it starts on).
    /// </summary>
    [Fact]
    public void Transpile_ErrTrapLine_IsTheScriptLineOfAssignmentsTestsAndSubstitutionBodies()
    {
        var ps = PsEmitter.Transpile("trap 'echo $LINENO' ERR\nset -E\n\nx=$(false)\n\n[[ a == b ]]\n(( 0 ))")!;
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(ps, @"__psbLine = 4;").Count); // inside $( ) and after the assignment
        Assert.Contains("__psbLine = 6;", ps);
        Assert.Contains("__psbLine = 7;", ps);
        Assert.Contains("$global:__BashErrexit = $false; ", ps);                                    // set -e is not inherited by $( )
    }

    /// <summary>Without errtrace a substitution body keeps the cheap unchecked form.</summary>
    [Fact]
    public void Transpile_SubstitutionWithoutErrtrace_HasNoChecksInside()
    {
        var ps = PsEmitter.Transpile("trap 'echo $LINENO' ERR\nx=$(false; true)")!;
        Assert.DoesNotContain("$global:__BashErrexit = $false", ps);
        // One check after `trap`, one after the assignment; none between `false` and `true`.
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(ps, @"& \$global:__BashTrapERR\b").Count);
    }

    [Fact]
    public void Transpile_PlainCommandUnderErrTrap_RecordsPipestatusBeforeTheTrapRuns()
    {
        // bash: `trap 'echo ${PIPESTATUS[@]}' ERR; false` prints 1. The record came after the check: the trap saw the old value.
        var ps = PsEmitter.Transpile("trap 'echo ${PIPESTATUS[@]}' ERR\nfalse")!;
        int record = ps.LastIndexOf("$global:PIPESTATUS = @([int]$global:LASTEXITCODE)", StringComparison.Ordinal);
        int trap = ps.LastIndexOf("& $global:__BashTrapERR", StringComparison.Ordinal);
        Assert.True(record >= 0 && record < trap, ps);
    }

    [Theory]
    [InlineData("{ false\n  true\n} > /nodir/f")]
    [InlineData("for i in 1; do echo y; done >> log")]
    [InlineData("if true; then false; fi &> log")]
    [InlineData("while false; do :; done >| log")]
    [InlineData("{ false; } 2> /nodir/log")] // bash: a stderr file that cannot open is an ERR too
    public void Transpile_RedirectedCompoundUnderErrTrap_ChecksAFailedOpen(string compound)
    {
        var ps = PsEmitter.Transpile("trap 'echo $LINENO' ERR\n" + compound);
        Assert.Contains("if ($global:__BashRedirectFailed)", ps);
    }

    [Theory]
    [InlineData("trap 'echo $LINENO' ERR\n{ false; } > /dev/null")]
    [InlineData("trap 'echo $LINENO' ERR\n{ false; }")]
    [InlineData("{ false; } > log")]
    public void Transpile_CompoundWithoutAnOpenedFile_HasNoRedirectCheck(string script)
        => Assert.DoesNotContain("__BashRedirectFailed", PsEmitter.Transpile(script));

    // Oracle: `set -e; : "$(cat < /nonexistent 2>/dev/null || true)" < f; echo ok` prints ok (and so with `{ }`, a function
    // call or `<( )` in the word). REGRESSION: the handled inner failure raised the flag the builtin's check read, and the
    // shell ended. The input guard lowers it once the command ran; an output file of the command's own reports instead.
    [Theory]
    [InlineData("set -e\n: \"$(nf || true)\" < f", true)]
    [InlineData("set -e\ntrue \"$(nf || :)\" < f", true)]
    [InlineData("set -e\n: \"$(nf || true)\" < f > out", false)]
    [InlineData("set -e\n: \"$(nf || true)\" < f 2> err", false)]
    [InlineData("set -e\n: \"$(nf || true)\" < f > /dev/null", true)]
    public void Transpile_NeutralBuiltinWithAnInputFile_ChecksOnlyItsOwnOpen(string script, bool guardLowers)
    {
        var ps = PsEmitter.Transpile(script)!;
        Assert.Contains("if ($global:__BashRedirectFailed)", ps);
        Assert.Equal(guardLowers, ps.Contains("; $global:__BashRedirectFailed = $false } else { ", StringComparison.Ordinal));
    }

    // Oracle: `set -e; export Q="$(cat < /nonexistent 2>/dev/null || true)" < f; echo ok` prints ok, and so for local.
    // With a value's `$( )` the declaration's redirects are not applied, so the flag the check reads after it is lowered
    // once it ran. REGRESSION: the handled inner failure ended the shell. (A top-level `declare` / `readonly` / `x=` with
    // a redirect is a simple command: its input guard lowers the flag, above.)
    [Theory]
    [InlineData("set -e\nexport Q=\"$(nf || true)\" < f")]
    [InlineData("set -e\ng() { local L=\"$(nf || true)\" < f; }")]
    [InlineData("set -e\nexport Q=\"$(nf || true)\" > out")]
    public void Transpile_DeclarationWithACommandSubAndARedirect_LowersTheFlagBeforeTheCheck(string script)
        => Assert.Contains(PsBuild.LowerRedirectFailure + "; if (" + PsBuild.RedirectFailedVariable + ")", PsEmitter.Transpile(script)!);

    [Theory]
    [InlineData("true | (false)", 3)]
    [InlineData("(false) | (false) | (false; false)", 3)]
    [InlineData("true | { false; }", 2)]
    [InlineData("(false) | true", 2)]
    public void Transpile_PipelineEndingInASubshell_RunsTheErrTrapTwice(string pipeline, int checks)
    {
        // One check after `trap` itself, then the pipeline's: bash runs the trap twice when the last stage is `( )`.
        var ps = PsEmitter.Transpile("trap 'echo x' ERR\n" + pipeline)!;
        Assert.Equal(checks, System.Text.RegularExpressions.Regex.Matches(ps, @"& \$global:__BashTrapERR\b").Count);
    }
    [Fact]
    public void Transpile_NegatedPipeline_SuppressesErrexitOnlyWhenOnAsItStarts()
    {
        // `f() { set -e; false; echo never; }; ! f` exits in bash: -e turned on inside a `!` takes effect at once.
        var ps = PsEmitter.Transpile("f() { set -e; false; echo never; }\n! f\necho after")!;
        Assert.Contains("$__psbNeg0 = [bool]$global:__BashErrexit; if ($__psbNeg0) { $global:__BashErrexitSuppress++ }", ps);
        // A nested `!` remembers its own decision.
        Assert.Contains("$__psbNeg1 = [bool]$global:__BashErrexit", PsEmitter.Transpile("set -e\n! { ! false; }"));
    }

    [Fact]
    public void Transpile_ScriptReadingBashLineno_RecordsEachStatementsLine()
    {
        var ps = PsEmitter.Transpile("f() { echo ${BASH_LINENO[0]}; }\n\nf");
        Assert.Contains("[PsBash.Cmdlets.VarFrameStack]::SetLine(3); ", ps);
        Assert.DoesNotContain("SetLine(", PsEmitter.Transpile("f() { echo hi; }\necho done"));
        // A call to a function the text defines records the line: the function's BASH_LINENO[0] / `caller` is read by
        // code this text cannot see (a sourced library). REGRESSION: it reported an earlier statement's line.
        Assert.Contains("[PsBash.Cmdlets.VarFrameStack]::SetLine(2); f", PsEmitter.Transpile("f() { echo hi; }\nf"));
    }

    [Fact]
    public void TranspileTrapAction_ErrAction_ChecksItsOwnFailures()
    {
        // `trap 'false; echo x' ERR` under DEBUG/ERR: the action's commands run the other trap; ERR does not re-enter itself.
        var ps = PsBash.Core.Transpiler.BashTranspiler.TranspileTrapAction("false; echo x", "ERR");
        Assert.Contains("& $global:__BashTrapDEBUG", ps);
        Assert.Contains("& $global:__BashTrapERR", ps);
        Assert.DoesNotContain("__psbLine =", ps);
        // bash 5.2: a failure in an EXIT action runs the ERR trap (`trap 'echo E' ERR; trap false EXIT` prints E).
        Assert.Contains("& $global:__BashTrapERR", PsBash.Core.Transpiler.BashTranspiler.TranspileTrapAction("false; echo x", "EXIT"));
    }
    [Fact]
    public void Transpile_RedirectedCompoundTrapLine_IsTheCommandBeforeIt()
    {
        // bash leaves $LINENO at the last command run: the body never ran.
        var ps = PsEmitter.Transpile("trap 'echo $LINENO' ERR\nfalse\n\n{ false\n  true\n} > /zz")!;
        var tail = ps[ps.IndexOf("if ($global:__BashRedirectFailed)", StringComparison.Ordinal)..];
        Assert.Contains("$env:__psbLine = 2;", tail);
    }
    [Fact]
    public void Transpile_ForceClobberRedirect_PassesForce()
    {
        Assert.Contains("-Force", PsEmitter.Transpile("echo a >| f"));
        Assert.DoesNotContain("-Force", PsEmitter.Transpile("echo a > f"));
    }

    [Fact]
    public void Transpile_Nounset_ArithmeticReadsAreGuarded()
    {
        Assert.Contains("__BashUnbound", PsEmitter.Transpile("set -u; echo $((x + 1))"));
        Assert.Contains("__BashUnbound", PsEmitter.Transpile("set -u; (( x++ ))"));
        Assert.DoesNotContain("__BashUnbound", PsEmitter.Transpile("echo $((x + 1))"));
    }

    [Theory]
    [InlineData("[[ 1 -eq 1 ]] 2>/dev/null")]
    [InlineData("(( 1 )) >/dev/null")]
    [InlineData("[[ x == y ]] 2>/dev/null || echo no")]
    public void Transpile_TestAndArithCommandsAcceptTrailingRedirects(string bash)
        => Assert.DoesNotContain("parse error", PsEmitter.Transpile(bash + "; echo after"));

    [Fact]
    public void Transpile_WithoutNounset_PlainReadsAreUnchanged()
        => Assert.DoesNotContain("unbound variable", PsEmitter.Transpile("echo \"$a\""));

    /// <summary>
    /// `set -o "$option"` / `set "$flags"`: the option is known only at run time, so `set` runs then as its static form
    /// (PsBuild.BuiltinAtRunTime, the runner of a builtin named at run time); it was refused before the script ran.
    /// Behavior vs bash: Differential DynamicBuiltinDifferentialTests.XtraceNounset_TurnedOnThroughARunTimeWord.
    /// </summary>
    [Theory]
    [InlineData("set \"$flags\"")]
    [InlineData("set -o \"$option\"")]
    public void Transpile_SetRunTimeOptionWord_RunsSetAtRunTime(string bash)
        => Assert.Contains(PsBuild.BuiltinAtRunTime("set") + " ", PsEmitter.Transpile(bash + "; echo after"));

    [Fact]
    public void Transpile_SetPositionalParameters_AllowsDynamicValuesAfterSeparator()
    {
        var result = PsEmitter.Transpile("set -- \"$flags\" -u -C");
        Assert.Contains("$global:BashPositional", result);
        Assert.Contains("'-u'", result);
        Assert.Contains("'-C'", result);
    }

    [Fact]
    public void Transpile_SetOErrexit_EmitsErrorActionStop()
    {
        var result = PsEmitter.Transpile("set -o errexit");
        // `set -o NAME` can fail (`set -o bogus`, status 2), so it is checked like any builtin.
        Assert.Equal("$ErrorActionPreference = 'Stop'; $global:__BashErrexit = $true; if (-not (Test-Path variable:global:__BashErrexitSuppress)) { $global:__BashErrexitSuppress = 0 }; " + PsBuild.SetStatus(0) + "; " + ErrexitCheckOnLine1(), result);
    }

    // errexit: a failing command at statement position must end a `set -e` script. Only the
    // `false` builtin and PowerShell-terminating errors did — `set -e; cat /nofile; echo after`
    // printed "after" and exited 0.

    [Theory]
    [InlineData("set -e", true)]
    [InlineData("set '-e'", true)]
    [InlineData("set -o 'errexit'", true)]
    [InlineData("set -'e'", true)]
    [InlineData("set -euo pipefail", true)]
    [InlineData("set -o errexit", true)]
    [InlineData("set -o pipefail -e", true)]
    [InlineData("eval 'set -e; cat x'", true)]
    [InlineData("set -o pipefail", false)]
    [InlineData("set -u; echo reset -e", false)]
    [InlineData("echo set", false)]
    public void EnablesErrexit_DetectsSetE(string bash, bool expected)
        => Assert.Equal(expected, PsEmitter.EnablesErrexit(bash));

    [Fact]
    public void Transpile_WithoutSetE_EmitsNoErrexitChecks()
    {
        // Scripts that never use set -e must emit exactly what they always did.
        var result = PsEmitter.Transpile("cat /nofile; if f; then g; fi; a && b");
        Assert.DoesNotContain("__BashErrexit", result);
    }

    [Fact]
    public void Transpile_SetE_ChecksStatementButNotExemptOperands()
    {
        var result = PsEmitter.Transpile("set -e; cat /nofile; echo after")!;
        var check = PsBuild.ErrexitCheck("exit $global:LASTEXITCODE");
        Assert.Contains("Invoke-BashCat /nofile; " + check + "; Invoke-BashEcho after", result);

        // `a || b`: a is exempt; the script leaves only when the FINAL command ran and failed.
        var chain = PsEmitter.Transpile("set -e; cat /nofile || echo fallback")!;
        Assert.Contains("$global:__BashErrexitTail -ne 0", chain);
        Assert.DoesNotContain("Invoke-BashCat /nofile; " + check, chain);
    }

    [Fact]
    public void Transpile_SetE_ConditionRunsSuppressed_AndUntakenIfIsStatusZero()
    {
        // A function called from a condition keeps going past its own failures (bash ignores -e
        // there), and an `if` whose branch is not taken has status 0.
        var result = PsEmitter.Transpile("set -e; if f; then echo y; fi")!;
        Assert.Contains("$global:__BashErrexitSuppress++; try {", result);
        Assert.Contains("else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_SetE_ExportOfCommandSub_HasExportsStatusBeforeItsCheck()
    {
        // bash: `export X=$(false)` has export's status (0); a bare `X=$(false)` fails. export itself can fail (a
        // read-only name, a redirect), so it is checked, after its own status 0.
        var check = ErrexitCheckOnLine1();
        Assert.EndsWith("Export('X'); " + PsBuild.SetStatus(0) + "; " + check, PsEmitter.Transpile("set -e; export X=$(false)")!);
        Assert.Contains(check, PsEmitter.Transpile("set -e; X=$(false)")!);
    }

    // Inside a function/subshell/command-sub the ERR-trap half of the check is gated on errtrace (set -E).
    // A subshell, function or `$( )` body: the runtime puts the ERR trap aside on entry (ErrTrapInheritance), so its
    // check is not gated on errtrace; a compound pipeline stage still is (errtraceGated).
    private static string ErrexitCheckInsideScope(string exit, bool errtraceGated = false)
    {
        bool saved = PsBuild.ErrTrapNeedsErrtrace; PsBuild.ErrTrapNeedsErrtrace = errtraceGated;
        try { return PsBuild.ErrexitCheck(exit); } finally { PsBuild.ErrTrapNeedsErrtrace = saved; }
    }

    [Fact]
    public void Transpile_SetE_InsideSubshell_LeavesOnlyTheSubshell()
    {
        var result = PsEmitter.Transpile("set -e; (cat /nofile; echo in); echo after")!;
        Assert.Contains(ErrexitCheckInsideScope("return"), result);
        Assert.Contains("& { $__psbash_ss = ", result);
    }

    // A compound pipe stage is a subshell that inherits -e: `{ echo one; false; echo two; } | cat` ends the
    // STAGE at false (two never prints), the pipeline still runs, and only its last stage's status counts.
    [Theory]
    [InlineData("set -e; { echo one; false; echo two; } | cat")]
    [InlineData("set -e; echo a | while read l; do echo \"[$l]\"; false; done")]
    [InlineData("set -e; echo a | if true; then false; echo in; fi | cat")]
    public void Transpile_SetECompoundPipeStage_ChecksErrexitInsideTheStage(string bash)
    {
        var result = PsEmitter.Transpile(bash)!;
        Assert.Contains(PsBuild.ErrexitLifted("\u0001", "$__psbash_eb0").Split('\u0001')[0], result);
        Assert.Contains(ErrexitCheckInsideScope("return", errtraceGated: true), result);
    }

    // bash ignores -e in a stage of a pipeline that is a condition, a non-final && / || operand or negated,
    // and without set -e (an ERR trap alone included) no stage gets checks. (The final && / || operand lifts the
    // list's suppression with the same text as a stage, so the stage's scoped `return` check is what tells them apart.)
    [Theory]
    [InlineData("set -e; if { false; echo c; } | cat; then echo ok; fi")]
    [InlineData("set -e; ! { false; echo n; } | cat")]
    [InlineData("set -e; { false; echo a; } | cat && echo and")]
    [InlineData("set -e; echo x | { read v; false; echo \"$v\"; } || echo or")]
    [InlineData("{ echo one; false; echo two; } | cat")]
    [InlineData("trap 'echo x' ERR\n{ echo one; false; echo two; } | cat")]
    public void Transpile_CompoundPipeStageWhereErrexitIsIgnored_HasNoStageChecks(string bash)
        => Assert.DoesNotContain(ErrexitCheckInsideScope("return", errtraceGated: true), PsEmitter.Transpile(bash)!);

    // Oracle: `set -e; g() { false; echo in-g; }; g | cat; echo end` prints only `end`: a function stage inherits -e too,
    // so g ends at false. The stage lifts the pipeline's suppression around the call, and the body's errexit check
    // leaves through the run-time exit, which a subshell scope (the stage) catches. ps-bash printed in-g.
    [Fact]
    public void Transpile_SetEFunctionPipeStage_LiftsSuppressionAroundTheCall()
    {
        var result = PsEmitter.Transpile("set -e; g() { false; echo in-g; }; g | cat; echo end")!;
        Assert.Contains(PsBuild.ErrexitLifted("g", "$__psbash_eb0"), result);
        Assert.Contains(ErrexitCheckInsideScope(PsBuild.DynamicExit("$global:LASTEXITCODE")), result);
    }

    // bash ignores -e in a function stage of a pipeline that is a condition or a non-final && operand, and a stage
    // never inherits an errexit that only an ERR trap (no set -e word) asked for.
    [Theory]
    [InlineData("set -e; g() { false; echo in-g; }; if g | cat; then echo ok; fi")]
    [InlineData("set -e; g() { false; echo in-g; }; g | cat && echo and")]
    [InlineData("set -e; g() { false; echo in-g; }; ! g | cat")]
    [InlineData("trap 'echo x' ERR\ng() { false; echo in-g; }; g | cat")]
    public void Transpile_SetEFunctionPipeStageWhereErrexitIsIgnored_IsNotLifted(string bash)
        => Assert.DoesNotContain(PsBuild.ErrexitLifted("g", "$__psbash_eb0"), PsEmitter.Transpile(bash)!);

    [Fact]
    public void Transpile_ErrexitLifted_SetsTheSuppressionBackToItsValueBeforeThePipeline()
        => Assert.Equal("$ml = $global:__BashErrexitSuppress; $global:__BashErrexitSuppress = $m; try { x } finally { $global:__BashErrexitSuppress = $ml }",
            PsBuild.ErrexitLifted("x", "$m"));

    [Fact]
    public void Transpile_SetPlusE_TurnsErrexitOff()
        => Assert.Equal("$ErrorActionPreference = 'Continue'; $global:__BashErrexit = $false" + "; " + PsBuild.SetStatus(0),
            PsEmitter.Transpile("set +e"));

    [Fact]
    public void Transpile_SetX_EmitsPSDebugTrace()
    {
        var result = PsEmitter.Transpile("set -x");
        // The flag lets a subshell scope (BashShellState) undo a `set -x` made inside it.
        // The statement is itself traced first (a no-op unless xtrace is already on, as in bash).
        Assert.Equal("Write-BashXtrace 'set' '-x'; Set-PSDebug -Trace 1; $global:__BashXtrace = $true" + "; " + PsBuild.SetStatus(0), result);
    }

    [Fact]
    public void Transpile_SourceFileNamedLikeTheCmdlet_KeepsTheSwitchOnTheCmdlet()
    {
        Assert.Equal(PsBuildTestText.WithSignalPoll(". $($__psbash_lm = 1; Invoke-BashSource -AsScriptBlock Invoke-BashSource.sh)" + "; " + ErrexitCheckOnLine1()),
            PsEmitter.Transpile("source Invoke-BashSource.sh"));
        var split = PsEmitter.Transpile("source $f Invoke-BashSource.sh");
        Assert.Contains("Invoke-BashSource -AsScriptBlock @__bashsplat0 Invoke-BashSource.sh", split);
    }

    // `source FILE`: the file's `set -e` / ERR trap stays on in this shell, so the unit carries the statement checks.
    private static string ErrexitCheckOnLine1()
    {
        int prior = PsBuild.TrapLine;
        PsBuild.TrapLine = 1;
        try { return PsBuild.ErrexitCheck("exit $global:LASTEXITCODE"); }
        finally { PsBuild.TrapLine = prior; }
    }

    // A process substitution's body runs exempt from errexit.
    private static string ProcessSubSourceExempt(string body) =>
        "Invoke-ProcessSubSource { $global:__BashErrexitSuppress++; try { " + body + " } finally { $global:__BashErrexitSuppress-- } }";

    // source file.sh -> the CALLER dot-sources the prepared block, so the file's output streams
    [Fact]
    public void Transpile_SourceShFile_EmitsInvokeBashSource()
    {
        var result = PsEmitter.Transpile("source ./lib.sh");
        Assert.Equal(PsBuildTestText.WithSignalPoll(". $($__psbash_lm = 1; Invoke-BashSource -AsScriptBlock ./lib.sh)" + "; " + ErrexitCheckOnLine1()), result);
    }

    [Fact]
    public void Transpile_DotSourceShFile_EmitsInvokeBashSource()
    {
        var result = PsEmitter.Transpile(". ./lib.sh");
        Assert.Equal(PsBuildTestText.WithSignalPoll(". $($__psbash_lm = 1; Invoke-BashSource -AsScriptBlock ./lib.sh)" + "; " + ErrexitCheckOnLine1()), result);
    }

    [Fact]
    public void Transpile_SourceShFileWithArgs_EmitsInvokeBashSourceWithArgs()
    {
        var result = PsEmitter.Transpile("source ./setup.sh arg1 arg2");
        Assert.Equal(PsBuildTestText.WithSignalPoll(". $($__psbash_lm = 1; Invoke-BashSource -AsScriptBlock ./setup.sh arg1 arg2)" + "; " + ErrexitCheckOnLine1()), result);
        // A dash argument is $1.. for the file — single-quoted, so it never binds a cmdlet parameter.
        Assert.Equal(PsBuildTestText.WithSignalPoll(". $($__psbash_lm = 1; Invoke-BashSource -AsScriptBlock ./setup.sh '-x' '-AsScriptBlock')" + "; " + ErrexitCheckOnLine1()), PsEmitter.Transpile("source ./setup.sh -x -AsScriptBlock"));
    }

    // -e file exists test
    [Fact]
    public void Transpile_FileExistsTest_EmitsTestPath()
    {
        var result = PsEmitter.Transpile("if [[ -e file.txt ]]; then echo yes; fi");
        Assert.Contains("Test-BashPath", result);
        Assert.Contains("file.txt", result);
    }

    [Fact]
    public void Transpile_DeclareInt_RecordsTheAttributeOnly()
    {
        // bash: `declare -i count` leaves count unset (`${count-u}` is u); it was set to 0.
        Assert.DoesNotContain("$env:count =", PsEmitter.Transpile("declare -i count")!);
        // With a declare -p in the script the attribute is recorded so the unset name still prints.
        var printed = PsEmitter.Transpile("declare -i count; declare -p count")!;
        Assert.Contains("MarkAttribute('count', 'i')", printed);
        Assert.DoesNotContain("$env:count =", printed);
    }

    // ${str/foo/bar} -> replace first
    [Fact]
    public void Transpile_ParamReplaceFirst_EmitsRegexReplace()
    {
        var result = PsEmitter.Transpile("echo ${str/foo/bar}");
        // The first match (mode 0 = SubstituteForm.First), the replacement a bash template (`&`), never .NET's `$1`.
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::Substitute($env:str, 'foo', 'bar', 0)", result);
        Assert.DoesNotContain("[regex]", result);
    }

    // ${str//foo/bar} -> replace all (literal find, escaped)
    [Fact]
    public void Transpile_ParamReplaceAll_EmitsEscapedLiteralReplace()
    {
        var result = PsEmitter.Transpile("echo ${str//foo/bar}");
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::Substitute($env:str, 'foo', 'bar', 1)", result);
    }

    // ${p//./_} -> the dot must be a LITERAL, not a regex "any char". Regression for
    // the regex-injection bug where raw `-replace '.','_'` matched every character.
    [Fact]
    public void Transpile_ParamReplaceAllRegexMetachar_EscapesFind()
    {
        var result = PsEmitter.Transpile("echo ${p//./_}");
        // `.` is no pattern character: the canonical text is `.` and the compiler matches it literally.
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::Substitute($env:p, '.', '_', 1)", result);
        Assert.DoesNotContain("-replace", result);
    }

    // ${name:0:2} -> substring
    [Fact]
    public void Transpile_ParamSlice_EmitsSubstring()
    {
        var result = PsEmitter.Transpile("echo ${name:0:2}");
        Assert.Contains("([string]$env:name).Substring([Math]::Min(0, ([string]$env:name).Length)", result);
    }

    [Fact]
    public void Transpile_ParamSlice_NegativeOffset_CountsFromEnd()
    {
        // ${s: -2} (space disambiguates from the :-default operator) = last 2
        // chars; offset maps to Length - 2. Regression: was ignored, returning $s.
        var result = PsEmitter.Transpile("echo ${s: -2}");
        Assert.Contains("Substring([Math]::Max(0, ([string]$env:s).Length - 2))", result);
    }

    [Fact]
    public void Transpile_ParamRemoveShortestSuffix_KeepsGreedyPrefix()
    {
        // ${p%.*} removes the SHORTEST suffix matching `.*` -> keep `foo.bar`, not `foo` (suffix, shortest).
        var result = PsEmitter.Transpile("echo ${p%.*}");
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::Remove($env:p, '.*', $true, $false)", result);
    }

    // ${str^^} -> ToUpper
    [Fact]
    public void Transpile_ParamUpperCase_EmitsToUpper()
    {
        var result = PsEmitter.Transpile("echo ${str^^}");
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::ModifyCase($env:str, $null, $true, $true)", result);
    }

    // ${str,,} -> ToLower
    [Fact]
    public void Transpile_ParamLowerCase_EmitsToLower()
    {
        var result = PsEmitter.Transpile("echo ${str,,}");
        Assert.Contains("[PsBash.Cmdlets.BashPatternMatch]::ModifyCase($env:str, $null, $false, $true)", result);
    }

    // ${!arr[@]} -> .Keys
    [Fact]
    public void Transpile_ArrayKeys_EmitsDotKeys()
    {
        var result = PsEmitter.Transpile("echo ${!sounds[@]}");
        Assert.Contains("$sounds.Keys", result);
    }

    // {5..50..5} brace range with step
    [Fact]
    public void Transpile_BraceRangeWithStep_ExpandsCorrectly()
    {
        var result = PsEmitter.Transpile("echo {5..50..5}");
        Assert.Contains("5", result);
        Assert.Contains("50", result);
        Assert.DoesNotContain("5..50..5", result);
    }

    [Fact]
    public void Transpile_PipeToRev_EmitsInvokeBashRev()
    {
        var result = PsEmitter.Transpile("echo hello | rev");

        Assert.Equal("Invoke-BashEcho hello | Invoke-BashRev", result);
    }

    [Fact]
    public void Transpile_PipeToJqWithFilter_EmitsInvokeBashJq()
    {
        var result = PsEmitter.Transpile("curl http://api | jq .name");

        Assert.Equal("curl http://api | Invoke-BashJq .name", result);
    }

    [Fact]
    public void Transpile_PipeToNlWithFlags_EmitsInvokeBashNl()
    {
        var result = PsEmitter.Transpile("cat file | nl -ba");

        // All-mapped, terminal-bound, literal-arg pipeline → fused lane with a
        // phase-2b streaming -Stages list + phase-2a scriptblock Fallback.
        Assert.Equal(
            "Invoke-BashFusedPipeline -Stages @(@('cat', 'file'), @('nl', '-ba')) "
                + "-Fallback { Invoke-BashCat file | Invoke-BashNl '-ba' }",
            result);
    }

    [Fact]
    public void Transpile_PipeToColumnWithFlag_EmitsInvokeBashColumn()
    {
        var result = PsEmitter.Transpile("cat data.csv | column -t");

        Assert.Equal("Invoke-BashCat data.csv | Invoke-BashColumn '-t'", result);
    }

    [Fact]
    public void Transpile_PipeToTee_EmitsInvokeBashTee()
    {
        var result = PsEmitter.Transpile("echo hello | tee output.txt");

        Assert.Equal("Invoke-BashEcho hello | Invoke-BashTee output.txt", result);
    }

    // --- Standalone mapped command tests ---

    [Fact]
    public void Transpile_StandaloneHead_EmitsInvokeBashHead()
    {
        var result = PsEmitter.Transpile("head -n 5 file.txt");

        Assert.Equal("Invoke-BashHead '-n' 5 file.txt", result);
    }

    [Fact]
    public void Transpile_StandaloneWc_EmitsInvokeBashWc()
    {
        var result = PsEmitter.Transpile("wc -l file.txt");

        Assert.Equal("Invoke-BashWc '-l' file.txt", result);
    }

    [Fact]
    public void Transpile_StandaloneFind_EmitsInvokeBashFind()
    {
        var result = PsEmitter.Transpile("find . -name '*.txt'");

        Assert.Equal("Invoke-BashFind . '-name' '*.txt'", result);
    }

    [Fact]
    public void Transpile_StandaloneGrep_EmitsInvokeBashGrep()
    {
        var result = PsEmitter.Transpile("grep error log.txt");

        Assert.Equal("Invoke-BashGrep error log.txt", result);
    }

    [Fact]
    public void Transpile_BracedVarDefaultInsideDoubleQuotes_EmitsSubexpression()
    {
        var result = PsEmitter.Transpile("echo \"${UNSET_VAR:-fallback}\"");
        // RC3: the default word is decomposed, but a PURE LITERAL is emitted single-quoted
        // (EmitBracedArgWordValue) — a nested double-quoted string inside "$( … )" mis-parses
        // when empty or quote-bearing, so literals must stay single-quoted here.
        Assert.Equal("Invoke-BashEcho \"$($env:UNSET_VAR ? $env:UNSET_VAR : 'fallback')\"", result);
    }

    [Fact]
    public void Transpile_BracedVarSuffixRemovalInsideDoubleQuotes_EmitsSubexpression()
    {
        // The pattern text goes to the one compiler at run time (suffix, longest).
        var result = PsEmitter.Transpile("echo \"${FOO%%l*}\"");
        Assert.Equal("Invoke-BashEcho \"$([PsBash.Cmdlets.BashPatternMatch]::Remove($env:FOO, 'l*', $true, $true))\"", result);
    }

    [Fact]
    public void Transpile_BracedVarLengthInsideDoubleQuotes_EmitsSubexpression()
    {
        var result = PsEmitter.Transpile("echo \"${#VAR}\"");
        Assert.Equal("Invoke-BashEcho \"$([PsBash.Cmdlets.BashLocale]::Length($env:VAR))\"", result);
    }

    [Fact]
    public void Transpile_BracedVarPrefixRemovalInsideDoubleQuotes_EmitsSubexpression()
    {
        // The pattern text goes to the one compiler at run time (prefix, longest).
        var result = PsEmitter.Transpile("echo \"${PATH##*/}\"");
        Assert.Equal("Invoke-BashEcho \"$([PsBash.Cmdlets.BashPatternMatch]::Remove($env:PATH, '*/', $false, $true))\"", result);
    }

    [Fact]
    public void Transpile_BracedVarAlternativeInsideDoubleQuotes_EmitsSubexpression()
    {
        var result = PsEmitter.Transpile("echo \"${VAR:+yes}\"");
        // RC3: alternative word decomposed; a pure literal stays single-quoted (see above).
        Assert.Equal("Invoke-BashEcho \"$($env:VAR ? 'yes' : '')\"", result);
    }

    [Fact]
    public void Transpile_SimpleBracedVarInsideDoubleQuotes_NoSubexpression()
    {
        var result = PsEmitter.Transpile("echo \"${USER}\"");
        Assert.Equal("Invoke-BashEcho \"$env:USER\"", result);
    }

    [Fact]
    public void Transpile_TrapCommandExit_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("trap 'echo cleanup' EXIT");
        Assert.Equal(PsBuildTestText.WithSignalPoll("Invoke-BashTrap 'echo cleanup' EXIT"), result);
    }

    [Fact]
    public void Transpile_TrapCommandErr_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("trap 'echo error' ERR");
        Assert.StartsWith("Invoke-BashTrap 'echo error' ERR", result);
    }

    [Fact]
    public void Transpile_ErrTrap_InFunctionNeedsErrtrace_AndLineIsLastCommandOfList()
    {
        var result = PsEmitter.Transpile("trap 'echo e' ERR\nf() { false; }\nfalse || false\nset -E");
        Assert.Contains("$global:__BashErrtrace", result);          // gate inside the function body
        Assert.Contains("$global:__BashErrtrace = $true", result);   // `set -E` turns it on
        Assert.Contains("$env:__psbLine = 3", result);              // top-level list: its line
    }

    [Theory]
    [InlineData("echo ${v@a}")]
    [InlineData("echo ${a[0]@a}")]
    public void Transpile_AttributeTransform_AsksTheRuntimeForTheLetters(string src)
        => Assert.Contains("BashQuoteText]::Attributes(", PsEmitter.Transpile(src));

    [Fact]
    public void Transpile_ReadonlyArray_MarksTheNameReadonly()
        => Assert.Contains("MarkReadonly('arr')", PsEmitter.Transpile("readonly arr=(a b)"));

    // Quote removal comes before the builtin reads its operands: `readonly 'q'` is `readonly q`. The quoted name was
    // dropped (readonly 'q' emitted nothing) and `export 'z'` ran as an external command "export".
    [Theory]
    [InlineData("readonly 'q'", "MarkReadonly('q')")]
    [InlineData("readonly \"q\" 'r'", "MarkReadonly('r')")]
    [InlineData("readonly 'q=1'", "MarkReadonly('q')")]
    [InlineData("export 'z'", "$env:z = $env:z")]
    public void Transpile_QuotedDeclarationOperand_IsTheName(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_QuotedInvalidReadonlyName_IsRefused()
        => Assert.Contains("not a valid identifier", PsEmitter.Transpile("readonly '1a=3'"));

    [Fact]
    public void Transpile_Alias_ExpandedAtTranspileTimeOnLaterLines()
    {
        var result = PsEmitter.Transpile("shopt -s expand_aliases\nalias hi='echo hello world'\nhi there")!;
        Assert.Contains("-NoFunction", result);                    // no run-time function: `'hi'` / `$cmd` are not aliases
        Assert.Matches(@"Invoke-BashEcho \S*hello\S* \S*world\S* \S*there\S*", result);
    }

    [Fact]
    public void Transpile_Alias_UsedOnItsOwnLine_IsNotExpanded()
    {
        var result = PsEmitter.Transpile("shopt -s expand_aliases\nalias e=echo; e one")!;
        Assert.DoesNotContain("Invoke-BashEcho", result);
    }

    [Theory]
    [InlineData("(alias hi='echo inner')")]
    [InlineData("alias hi='echo inner' &")]
    [InlineData("alias hi='echo inner' | cat")]
    public void Transpile_AliasDefinedInASubshell_DoesNotExpandTheParentsLaterLines(string definition)
    {
        var result = PsEmitter.Transpile("shopt -s expand_aliases\n" + definition + "\nhi")!;
        Assert.DoesNotContain("Invoke-BashEcho", result);
    }

    [Theory]
    [InlineData("alias LEFT='{'\nLEFT echo one; echo two; }", "Invoke-BashEcho one")]
    [InlineData("alias LEFT='('\nLEFT echo one; echo two )", "Invoke-BashEcho two")]
    [InlineData("alias a=\na (( v = 0 ))\necho done", "Invoke-BashEcho done")]
    [InlineData("alias e_='for i in 1 2 3; do echo $i;'\ne_ done", "foreach")]
    [InlineData("alias FOR1='for '\nalias FOR2='FOR1 '\nalias eye1='i '\nalias eye2='eye1 '\nalias IN='in '\nFOR2 eye2 IN 1 2; do echo $i; done", "BashVariableStore]::Set('i'")]
    public void Transpile_AliasHoldingPartOfACompoundCommand_IsReadAsItsText(string script, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile("shopt -s expand_aliases\n" + script));

    [Fact]
    public void Transpile_AliasHoldingPartOfACompoundCommand_WithoutExpandAliases_StaysAParseError()
        => Assert.Throws<ParseException>(() => PsEmitter.Transpile("alias LEFT='{'\nLEFT echo one; }"));

    [Fact]
    public void Transpile_SplicedAlias_DoesNotExpandItselfAgain()
    {
        // `ls` inside `alias ls='ls -l'` is the command, not the alias again; the brace group forces the splice path.
        var result = PsEmitter.Transpile("shopt -s expand_aliases\nalias ls='ls -l'\nalias L='{'\nL ls; }")!;
        Assert.DoesNotContain("-l -l", result);
        Assert.Contains("-l", result);
    }

    [Fact]
    public void Transpile_AliasDefinedInABraceGroup_ExpandsLaterLines()
        => Assert.Contains("Invoke-BashEcho", PsEmitter.Transpile("shopt -s expand_aliases\n{ alias hi='echo x'; }\nhi"));

    [Fact]
    public void Transpile_Alias_TrailingBlankExpandsTheNextWord()
    {
        var result = PsEmitter.Transpile("shopt -s expand_aliases\nalias a='echo A '\nalias b='B'\na b")!;
        Assert.DoesNotContain("Invoke-Bash b", result);
        Assert.Matches(@"Invoke-BashEcho \S*A\S* \S*B\S*", result);
    }

    [Fact]
    public void Transpile_TypesetN_OnAnAssignedString_MakesThatStringTheTarget()
    {
        var result = PsEmitter.Transpile("x=foo\nref=x\ntypeset -n ref\necho $ref")!;
        Assert.Contains("$env:x", result.Substring(result.LastIndexOf("& {", StringComparison.Ordinal)));
    }

    [Fact]
    public void Transpile_TypesetN_BeforeAnyValue_TakesTheNextLiteralAssignmentAsTarget()
    {
        var result = PsEmitter.Transpile("typeset -n ref\nref=x\necho $ref")!;
        Assert.Contains("$env:x", result.Substring(result.LastIndexOf("& {", StringComparison.Ordinal)));
    }

    [Fact]
    public void Transpile_TypesetPlusN_DropsTheNamerefAttribute()
    {
        var result = PsEmitter.Transpile("x=foo\nref=x\ntypeset -n ref\ntypeset +n ref\necho $ref")!;
        Assert.DoesNotContain("Invoke-BashDeclare", result);
        Assert.Contains("$env:ref", result.Substring(result.LastIndexOf("& {", StringComparison.Ordinal)));
    }

    [Fact]
    public void Transpile_ReadonlyArray_RefusesLaterAssignmentAndAppend()
    {
        var result = PsEmitter.Transpile("typeset -ar arr=(1 2)\narr=(c)\narr+=(e)")!;
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(result, "arr: readonly variable").Count);
    }

    [Fact]
    public void Transpile_TrapEmptyInt_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("trap '' INT");
        Assert.Equal(PsBuildTestText.WithSignalPoll("Invoke-BashTrap '' INT"), result);
    }

    [Fact]
    public void Transpile_ReadlinkCanonical_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("readlink -f /some/path");
        Assert.Equal("Invoke-BashReadlink '-f' /some/path", result);
    }

    [Fact]
    public void Transpile_ReadlinkBare_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("readlink /some/link");
        Assert.Equal("Invoke-BashReadlink /some/link", result);
    }

    [Fact]
    public void Transpile_Mktemp_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("mktemp");
        Assert.Equal("Invoke-BashMktemp", result);
    }

    [Fact]
    public void Transpile_MktempDirectory_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("mktemp -d");
        Assert.Equal("Invoke-BashMktemp -d", result);
    }

    [Fact]
    public void Transpile_TypeCommand_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("type echo");
        Assert.Equal("Invoke-BashType echo", result);
    }

    [Fact]
    public void Transpile_TypeWithFlag_EmitsPassthrough()
    {
        // type is on OrderedArgCommands: flags arrive quoted, so `-p` and `-P` keep their case.
        Assert.Equal("Invoke-BashType '-t' echo", PsEmitter.Transpile("type -t echo"));
        Assert.Equal("Invoke-BashType '-P' cd", PsEmitter.Transpile("type -P cd"));
    }

    [Fact]
    public void Transpile_InstallCommand_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("install -m 755 ./build/myapp /usr/local/bin/myapp");
        Assert.Equal("Invoke-BashInstall -m 755 ./build/myapp /usr/local/bin/myapp", result);
    }

    [Fact]
    public void Transpile_InstallInPipeline_EmitsPassthrough()
    {
        var result = PsEmitter.Transpile("echo myapp | install -t /usr/local/bin");
        Assert.Contains("Invoke-BashInstall", result);
    }

    [Fact]
    public void Transpile_WriteAndAppendChain_EmitsBashRedirectPipes()
    {
        var result = PsEmitter.Transpile("echo line1 > /tmp/test.txt && echo append >> /tmp/test.txt");

        Assert.Contains("Invoke-BashEcho line1 | Invoke-BashRedirect -Path \"$([PsBash.Cmdlets.BashRuntime]::TmpDir() ?? (Stop-BashWithoutTmp))/test.txt\"", result);
        Assert.Contains("Invoke-BashEcho append | Invoke-BashRedirect -Path \"$([PsBash.Cmdlets.BashRuntime]::TmpDir() ?? (Stop-BashWithoutTmp))/test.txt\" -Append", result);
    }

    [Fact]
    public void Transpile_OutputToDevNull_KeepsNativeRedirect()
    {
        var result = PsEmitter.Transpile("cmd > /dev/null");

        Assert.Equal("cmd >$null", result);
    }

    [Fact]
    public void Transpile_PasteWithProcessSubs()
    {
        var result = PsEmitter.Transpile("paste <(echo a) <(echo b)");
        Assert.Equal("Invoke-BashPaste (Invoke-ProcessSub { Invoke-BashEcho a }) (Invoke-ProcessSub { Invoke-BashEcho b })", result);
    }

    [Fact]
    public void Transpile_ProcessSubWithSemicolon()
    {
        var result = PsEmitter.Transpile("diff <(cmd1; cmd2) file");
        // A multi-command <( ) is a subshell: its own scope, so `exit`/`cd` there stay in it.
        Assert.Equal("Invoke-BashDiff (Invoke-ProcessSub { " + PsBuild.ShellStateScope("cmd1; cmd2") + " }) file", result);
    }

    [Fact]
    public void Transpile_PasteWithSemicolonProcessSubs()
    {
        var result = PsEmitter.Transpile("paste <(echo a; echo c) <(echo b; echo d)");
        Assert.Equal(
            "Invoke-BashPaste (Invoke-ProcessSub { " + PsBuild.ShellStateScope("Invoke-BashEcho a; Invoke-BashEcho c") + " }) (Invoke-ProcessSub { "
            + PsBuild.ShellStateScope("Invoke-BashEcho b; Invoke-BashEcho d") + " })",
            result);
    }

    [Fact]
    public void Transpile_PasteAsPipeTarget()
    {
        var result = PsEmitter.Transpile("cat file.txt | paste -d, -s");
        Assert.Equal("Invoke-BashCat file.txt | Invoke-BashPaste '-d,' '-s'", result);
    }

    [Fact]
    public void Transpile_BraceRangeNonDivisibleStep_DoesNotOvershoot()
    {
        var result = PsEmitter.Transpile("echo {1..10..7}");
        Assert.Equal("Invoke-BashEcho @(1,8)", result);
    }

    [Fact]
    public void Transpile_BraceRangeNonDivisibleStepReverse_DoesNotOvershoot()
    {
        var result = PsEmitter.Transpile("echo {10..1..3}");
        Assert.Equal("Invoke-BashEcho @(10,7,4,1)", result);
    }

    [Fact]
    public void Transpile_BraceRangeStepDivisible_IncludesEnd()
    {
        var result = PsEmitter.Transpile("echo {1..10..3}");
        Assert.Equal("Invoke-BashEcho @(1,4,7,10)", result);
    }

    [Fact]
    public void Transpile_BraceRangeDefaultStep_Works()
    {
        var result = PsEmitter.Transpile("echo {1..5}");
        Assert.Equal("Invoke-BashEcho @(1..5)", result);
    }

    [Fact]
    public void Transpile_BraceRangeReverseDefaultStep_Works()
    {
        var result = PsEmitter.Transpile("echo {5..1}");
        Assert.Equal("Invoke-BashEcho @(5..1)", result);
    }

    [Fact]
    public void Transpile_Loops_HaveNoPassLimit()
    {
        // bash has no loop pass limit: a `while read` over a long file or a server's `while true` runs on.
        // REGRESSION: every loop threw "loop iteration limit exceeded" after 100000 passes.
        foreach (var bash in new[] { "while true; do echo hi; done", "for ((i=0;i<9;i++)); do :; done", "for x in a b; do :; done", "until false; do :; done" })
        {
            var result = PsEmitter.Transpile(bash);
            Assert.DoesNotContain("PSBASH_MAX_ITERATIONS", result);
            Assert.DoesNotContain("limit exceeded", result);
            Assert.DoesNotContain("++$__psbash_iter", result);
        }
    }

    [Fact]
    public void Transpile_ForIn_MarksAPassWithoutALimit()
    {
        // `for x in` records that it ran a pass (its zero-pass status); there is no pass limit.
        var result = PsEmitter.Transpile("for x in a b; do echo $x; done");
        Assert.Contains("$__psbash_iter = 0;", result);
        Assert.Contains("$__psbash_iter = 1;", result);
        Assert.DoesNotContain("++$__psbash_iter", result);
    }

    [Fact]
    public void Transpile_ForArith_HasNoPassCounter()
    {
        var result = PsEmitter.Transpile("for ((i=0; i<10; i++)); do echo $i; done");
        Assert.DoesNotContain("$__psbash_iter", result);
    }

    [Fact]
    public void Transpile_WhileReadLine_NoIterGuard()
    {
        var result = PsEmitter.Transpile("while read line; do echo $line; done");
        Assert.DoesNotContain("$__psbash_iter", result);
    }

    [Fact]
    public void Transpile_WhileRead_SplitsEachRecordThroughTheJoiner()
    {
        // A loop over its own input's records (a body that reads nothing) splits each record into lines in the runtime
        // (ReadLoopJoiner, BashRuntime.ReadLoopLines: one final newline dropped, a CRLF's CR dropped), never in emitted text: the
        // emitted `-split "`n"` kept a CR at the end of every line of a Windows file.
        var result = PsEmitter.Transpile("while read -r x; do echo $x; done < f");
        Assert.Contains("$__psbash_rj0 = [PsBash.Cmdlets.ReadLoopJoiner]::new($true); ", result);
        Assert.Contains("foreach ($_ in $__psbash_rj0.Lines($__psbash_rec0))", result);
        // The `read` that ends the loop assigns the file's unterminated last line.
        Assert.Contains("::Set('x', [string]([PsBash.Cmdlets.ReadFields]::One($__psbash_rj0.Rest, $false))); } while ($false)", result);
        // Without -r a backslash may join a line to the next one.
        Assert.Contains("[PsBash.Cmdlets.ReadLoopJoiner]::new($false); ", PsEmitter.Transpile("while read x; do echo $x; done < f"));
        Assert.DoesNotContain(@"-split ""`n""", result);
    }

    // Bug fix: $1-$9 inside double quotes need $() subexpression wrapping

    [Fact]
    public void Transpile_PositionalVarInDoubleQuotes_EmitsSubexpression()
    {
        var result = PsEmitter.Transpile("echo \"hello $1\"");
        Assert.Equal("Invoke-BashEcho \"hello $(if ($null -ne $global:BashPositional) { $global:BashPositional[0] } else { $args[0] })\"",
            result);
    }

    [Fact]
    public void Transpile_MultiplePositionalVarsInDoubleQuotes_EmitsSubexpressions()
    {
        var result = PsEmitter.Transpile("echo \"$1 and $2\"");
        Assert.Equal("Invoke-BashEcho \"$(if ($null -ne $global:BashPositional) { $global:BashPositional[0] } else { $args[0] }) and $(if ($null -ne $global:BashPositional) { $global:BashPositional[1] } else { $args[1] })\"", result);
    }

    [Fact]
    public void Transpile_PositionalVarOutsideQuotes_IsWordSplit()
    {
        // bash splits an unquoted `$1` on IFS and globs each field, like any unquoted `$x`: `set -- 'a b'; echo $1`
        // passes TWO args. ps-bash passed one.
        var result = PsEmitter.Transpile("echo $1");
        Assert.Contains("ConvertTo-BashWords", result);
        Assert.Contains("$(if ($null -ne $global:BashPositional) { $global:BashPositional[0] } else { $args[0] })", result);
        Assert.DoesNotContain("ConvertTo-BashWords", PsEmitter.Transpile("echo \"$1\""));
    }

    [Theory]
    [InlineData("for w in $1; do :; done")]
    [InlineData("printf '%s\\n' $2")]
    [InlineData("a=($1)")]
    [InlineData("f() { local $1; }")]
    public void Transpile_UnquotedPositionalInAWordList_IsWordSplit(string bash)
        => Assert.Contains("ConvertTo-BashWords", PsEmitter.Transpile(bash));

    [Theory]
    [InlineData("builtin ls", false)]
    [InlineData("builtin 'x;echo pwned'", false)]
    [InlineData("builtin echo hi", true)]
    [InlineData("builtin cd /", true)]
    public void Transpile_BuiltinOfANonBuiltin_IsRefused(string bash, bool runs)
    {
        // bash: `builtin ls` is "builtin: ls: not a shell builtin", status 1. It ran the ls file. The name reaches
        // the report as a quoted literal, never as code.
        var ps = PsEmitter.Transpile(bash)!;
        Assert.Equal(!runs, ps.Contains(": not a shell builtin"));
        if (!runs)
        {
            Assert.DoesNotContain("Invoke-BashLs", ps);
            Assert.Contains("$global:LASTEXITCODE = 1", ps);
        }
    }

    [Fact]
    public void Transpile_BuiltinRefusal_KeepsTheCommandsRedirect()
        => Assert.Matches(@"^\. \{ Write-Error .*not a shell builtin.* \}.*2>\$null", PsEmitter.Transpile("builtin ls 2>/dev/null"));

    [Fact]
    public void Transpile_ArgCountInDoubleQuotes_EmitsSubexpression()
    {
        var result = PsEmitter.Transpile("echo \"count: $#\"");
        Assert.Equal("Invoke-BashEcho \"count: $(if ($null -ne $global:BashPositional) { $global:BashPositional.Count } else { $args.Count })\"", result);
    }

    [Fact]
    public void Transpile_Var0InDoubleQuotes_EmitsSubexpression()
    {
        var result = PsEmitter.Transpile("echo \"script: $0\"");
        Assert.Equal("Invoke-BashEcho \"script: $(if ($global:BashPositional0) { $global:BashPositional0 } else { 'bash' })\"", result);
    }

    [Fact]
    public void Transpile_NewlineSeparatedCommands_EmitsBoth()
    {
        var result = PsEmitter.Transpile("array=(one two three)\necho ${#array[@]}");
        Assert.NotNull(result);
        Assert.Contains("@(\"one\",\"two\",\"three\")", result);
        Assert.Contains("Invoke-BashEcho", result);
        Assert.Contains(".Count", result);
    }

    [Fact]
    public void Transpile_SortWithColonDelimiter_QuotesColonFlag()
    {
        var result = PsEmitter.Transpile("echo test | sort -t: -k2");
        Assert.Contains("Invoke-BashSort '-t:' '-k2'", result);
    }

    [Fact]
    public void Transpile_AwkWithColonDelimiter_QuotesColonFlag()
    {
        var result = PsEmitter.Transpile("cat file | awk -F: '{print}'");
        Assert.Contains("Invoke-BashAwk '-F:'", result);
    }

    [Fact]
    public void Transpile_VarFollowedByColon_EmitsBracedVar()
    {
        var result = PsEmitter.Transpile("x=hello; echo \"$x: world\"");
        Assert.Contains("${env:x}:", result);
    }

    [Fact]
    public void Transpile_LoopVarFollowedByColon_EmitsBracedVar()
    {
        var result = PsEmitter.Transpile("for dir in a b; do echo \"$dir: done\"; done");
        Assert.Contains("${env:dir}:", result);
    }

    [Fact]
    public void Transpile_AssignmentFlattenVarFollowedByColon_EmitsBracedVar()
    {
        // Regression: EmitAssignmentValue's multi-part path (SingleQuoted + SimpleVarSub +
        // Literal, e.g. 'a'$x:b) goes through FlattenPartsToDoubleQuotedString, a SEPARATE
        // code path from AppendDoubleQuotedInner (which the "$x: world" test above already
        // covers). The flatten path was missing the same drive-reference guard: unbraced
        // "a$env:x:b" is a PowerShell drive-qualified path ($env:x:b), not string concatenation.
        var result = PsEmitter.Transpile("x=hello; y='a'$x:b");
        Assert.Contains("${env:x}:", result);
        Assert.DoesNotContain("$env:x:b", result);
    }

    [Fact]
    public void Transpile_VarNotFollowedByColonOrDot_NoBracing()
    {
        var result = PsEmitter.Transpile("echo \"$x world\"");
        Assert.Contains("$env:x", result);
        Assert.DoesNotContain("${env:x}", result);
    }

    [Fact]
    public void Transpile_VarFollowedByDot_EmitsBracedVar()
    {
        var result = PsEmitter.Transpile("echo \"$file.txt\"");
        Assert.Contains("${env:file}.txt", result);
    }

    [Fact]
    public void Transpile_LoopVarFollowedByDot_EmitsBracedVar()
    {
        var result = PsEmitter.Transpile("for f in a b; do echo \"$f.log\"; done");
        Assert.Contains("${env:f}.log", result);
    }

    [Fact]
    public void Transpile_FindExecWithBraces_PreservesBraces()
    {
        var result = PsEmitter.Transpile("find src -name '*.cs' -exec wc -l {} +");
        Assert.Contains("Invoke-BashFind src '-name' '*.cs' '-exec' wc '-l' \"{}\" +", result);
    }

    [Fact]
    public void Transpile_EchoWithEmptyBraces_PreservesBraces()
    {
        var result = PsEmitter.Transpile("echo {} test");
        Assert.Contains("{}", result);
        Assert.Contains("test", result);
    }

    [Fact]
    public void Transpile_EchoEmptyString_PreservesEmptyArg()
    {
        var result = PsEmitter.Transpile("echo \"\"");
        Assert.Contains("Invoke-BashEcho \"\"", result);
    }

    // --- bash command mapping tests ---

    [Fact]
    public void Transpile_BashWithDashC_EmitsInvokeBashBash()
    {
        var result = PsEmitter.Transpile("bash -c \"echo hello\"");
        Assert.Equal("Invoke-BashBash '-c' \"echo hello\"", result);
    }

    [Fact]
    public void Transpile_BashScriptFile_EmitsInvokeBashBash()
    {
        var result = PsEmitter.Transpile("bash script.sh");
        Assert.Equal("Invoke-BashBash script.sh", result);
    }

    [Fact]
    public void Transpile_BashVersion_EmitsInvokeBashBash()
    {
        var result = PsEmitter.Transpile("bash --version");
        Assert.Equal("Invoke-BashBash '--version'", result);
    }

    [Fact]
    public void Transpile_BashPipeToGrep_EmitsMappedPipeline()
    {
        var result = PsEmitter.Transpile("bash -c \"echo hello\" | grep hello");
        Assert.Equal("Invoke-BashBash '-c' \"echo hello\" | Invoke-BashGrep hello", result);
    }

    [Fact]
    public void Transpile_Jobs_EmitsInvokeBashJobs()
    {
        var result = PsEmitter.Transpile("jobs");
        Assert.Equal("Invoke-BashJobs", result);
    }

    [Fact]
    public void Transpile_Wait_NoArgs_EmitsInvokeBashWait()
    {
        var result = PsEmitter.Transpile("wait");
        Assert.Equal("Invoke-BashWait", result);
    }

    [Fact]
    public void Transpile_Wait_WithPid_EmitsInvokeBashWaitPid()
    {
        var result = PsEmitter.Transpile("wait 1234");
        Assert.Equal("Invoke-BashWait 1234", result);
    }

    [Fact]
    public void Transpile_Wait_MultiplePids()
    {
        var result = PsEmitter.Transpile("wait 1234 5678");
        Assert.Equal("Invoke-BashWait 1234 5678", result);
    }

    [Fact]
    public void Transpile_Background_ThenWait()
    {
        var result = PsEmitter.Transpile("sleep 1 & wait");
        Assert.Equal("Invoke-BashBackground -Live { Invoke-BashSleep 1 } -Text 'sleep 1'; Invoke-BashWait", result);
    }

    // -----------------------------------------------------------------------
    // if condition: AndOrList (&&  / ||) — DART-6BxDBlSHAp6A
    // PowerShell's && / || are pipeline chain operators that cannot appear
    // inside if (...). The emitter must convert them to -and / -or.
    // -----------------------------------------------------------------------

    [Fact]
    public void Transpile_If_AndCondition_TrueAndTrue_EmitsAndExpr()
    {
        // if true && true; then echo yes; fi
        // EmitCondition returns "($true -and $true)"; EmitIf wraps in parens again.
        var result = PsEmitter.Transpile("if true && true; then echo yes; fi");
        Assert.Equal("if (((($global:LASTEXITCODE = 0) -eq 0) -and (($global:LASTEXITCODE = 0) -eq 0))) { Invoke-BashEcho yes } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_If_AndCondition_FalseAndTrue_EmitsAndExpr()
    {
        // if false && true; then echo yes; fi
        var result = PsEmitter.Transpile("if false && true; then echo yes; fi");
        Assert.Equal("if (((($global:LASTEXITCODE = 1) -eq 0) -and (($global:LASTEXITCODE = 0) -eq 0))) { Invoke-BashEcho yes } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_If_OrCondition_FalseOrTrue_EmitsOrExpr()
    {
        // if false || true; then echo yes; fi
        var result = PsEmitter.Transpile("if false || true; then echo yes; fi");
        Assert.Equal("if (((($global:LASTEXITCODE = 1) -eq 0) -or (($global:LASTEXITCODE = 0) -eq 0))) { Invoke-BashEcho yes } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_If_AndCondition_BoolExprAndBoolExpr_EmitsAndWithTestExprs()
    {
        // if [ 1 -eq 1 ] && [ 2 -eq 2 ]; then echo yes; fi
        // Both sides are tests: each sets the status as it is evaluated (PsBuild.ConditionStatus), so the branch sees the last.
        var result = PsEmitter.Transpile("if [ 1 -eq 1 ] && [ 2 -eq 2 ]; then echo yes; fi");
        Assert.Equal("if (((($global:LASTEXITCODE = $($global:__BashTestBad = $false; $__psbTestR = ((Invoke-BashTestInt (1)) -eq (Invoke-BashTestInt -Second (1))); if ($global:__BashTestBad) { 2 } elseif ($__psbTestR) { 0 } else { 1 })) -eq 0) -and (($global:LASTEXITCODE = $($global:__BashTestBad = $false; $__psbTestR = ((Invoke-BashTestInt (2)) -eq (Invoke-BashTestInt -Second (2))); if ($global:__BashTestBad) { 2 } elseif ($__psbTestR) { 0 } else { 1 })) -eq 0))) { Invoke-BashEcho yes } else { $global:LASTEXITCODE = 0 }", result);
    }

    [Fact]
    public void Transpile_If_AndCondition_WithElse_EmitsCorrectBranches()
    {
        // if true && true; then echo yes; else echo no; fi
        var result = PsEmitter.Transpile("if true && true; then echo yes; else echo no; fi");
        Assert.Equal("if (((($global:LASTEXITCODE = 0) -eq 0) -and (($global:LASTEXITCODE = 0) -eq 0))) { Invoke-BashEcho yes } else { Invoke-BashEcho no }", result);
    }

    // -----------------------------------------------------------------------
    // trap 'CMD' DEBUG -> Register-BashChpwdHook
    // -----------------------------------------------------------------------

    [Fact]
    public void Transpile_TrapDebug_SingleQuotedCmd_EmitsRegisterBashChpwdHook()
    {
        // trap 'do_something' DEBUG
        // rawCmd = "do_something", hash = d66c2688
        // transpiledCmd = "do_something" (unknown cmd passes through as-is)
        var result = PsEmitter.Transpile("trap 'do_something' DEBUG");

        const string warnGuard =
            "if (-not $global:__BashHookDebugTrapWarned) { " +
            "$global:__BashHookDebugTrapWarned = $true; " +
            "Write-Warning 'ps-bash: trap DEBUG mapped to Register-BashChpwdHook (fires on directory change, not every command)' }";
        Assert.NotNull(result);
        Assert.Contains("Register-BashChpwdHook -Name 'd66c2688'", result);
        Assert.Contains(warnGuard, result);
        Assert.Contains("Invoke-Expression", result);
    }

    [Fact]
    public void Transpile_TrapDebug_EmitsFirstUseWarningGuard()
    {
        // The emitted code must include the $global:__BashHookDebugTrapWarned guard.
        var result = PsEmitter.Transpile("trap 'fnm use' DEBUG");

        Assert.NotNull(result);
        Assert.Contains("$global:__BashHookDebugTrapWarned", result);
        // hook name derived from "fnm use" = d0104599
        Assert.Contains("Register-BashChpwdHook -Name 'd0104599'", result);
    }

    [Fact]
    public void Transpile_TrapDashDebug_EmitsUnregisterBashChpwdHook()
    {
        // trap - DEBUG  ->  Unregister-BashChpwdHook -Name '<hash of "-">'
        // hash("-") = 336d5ebc
        var result = PsEmitter.Transpile("trap - DEBUG");

        Assert.Equal(PsBuildTestText.WithSignalPoll("Unregister-BashChpwdHook -Name '336d5ebc'"), result);
    }

    [Fact]
    public void Transpile_TrapDebug_MultiStatementScript_RunsTrapBeforeEachCommand()
    {
        // A multi-statement script gets real DEBUG semantics, not the chpwd-hook mapping.
        var result = PsEmitter.Transpile("trap 'echo T' DEBUG\necho a\necho b");

        Assert.Contains("Invoke-BashTrap", result);
        Assert.Contains("__BashTrapDEBUG", result);
        Assert.DoesNotContain("Register-BashChpwdHook", result);
    }

    // DEBUG semantics apply to a script of 3+ lines (a lone `trap … DEBUG` is a prompt hook); the body starts on line 3.
    private const string DebugScript = ":\ntrap 'echo T' DEBUG\n";
    private const int DebugScriptRuns = 2; // before `:` and before the `trap` line

    // Oracle (bash 5.2): DEBUG runs before every simple command with its own $LINENO, `[[ ]]`, `(( ))` and assignments
    // included; before each `for` pass and `case`; for each simple pipeline stage in the parent; never inside `$( )`, a
    // subshell or a function. ps-bash ran it only before a top-level plain command (and inside `$( )` / subshells).
    [Theory]
    [InlineData("[[ a == a ]]", 3)]
    [InlineData("(( h = 1 ))", 3)]
    [InlineData("v=1", 3)]
    [InlineData("readonly r=1", 3)]
    [InlineData("case x in x) :;; esac", 3)]
    [InlineData("for x in 1; do\n:\ndone", 3)]
    [InlineData("for ((i=0; i<1; i++)); do :; done", 3)]
    [InlineData("echo d && echo e", 3)]
    [InlineData("true | cat\n", 3)]
    [InlineData("if true; then :; fi", 3)]
    public void Transpile_TrapDebug_RunsBeforeEachCommandWithItsLine(string body, int line)
    {
        var result = PsEmitter.Transpile(DebugScript + body);
        Assert.Contains("$env:__psbLine = " + line + ";", result);
    }

    [Fact]
    public void Transpile_TrapDebug_AndOr_RunsEachOperandAsAStatement()
    {
        var result = PsEmitter.Transpile(DebugScript + "echo d && echo e || echo f");
        // Chain operands cannot hold the action's statement: the list is lowered to status tests.
        Assert.Contains("if ($global:LASTEXITCODE -eq 0) {", result);
        Assert.Contains("if ($global:LASTEXITCODE -ne 0) {", result);
        Assert.DoesNotContain(" && ", result);
    }

    [Theory]
    [InlineData("echo \"$(echo in)\"", 1)]
    [InlineData("( echo in\necho two )", 0)]
    [InlineData("f() {\necho in\n}", 0)]
    [InlineData("{ echo x; echo y; } | cat", 1)]
    public void Transpile_TrapDebug_NotInSubshellsFunctionsOrCompoundStages(string body, int runs)
    {
        var result = PsEmitter.Transpile(DebugScript + body)!;
        int count = System.Text.RegularExpressions.Regex.Matches(result, @"\$env:__psbLine = \d+;").Count;
        Assert.Equal(DebugScriptRuns + runs, count);
    }

    [Fact]
    public void Transpile_TrapDebug_UnderErrexit_AFailingActionEndsTheScript()
    {
        var result = PsEmitter.Transpile("set -e\ntrap 'false' DEBUG\necho a");
        Assert.Contains("finally { $global:__BashInDebug = $false }; if ($global:__BashErrexit", result);
    }

    [Fact]
    public void Transpile_NoDebugTrap_AndOrStaysAChain()
    {
        // The DEBUG lowering is gated: a script without `trap … DEBUG` emits as before.
        Assert.Contains(" && ", PsEmitter.Transpile("echo d && echo e"));
        Assert.DoesNotContain("__psbLine", PsEmitter.Transpile("[[ a == a ]]\nfor x in 1; do :; done"));
    }

    [Fact]
    public void Transpile_TrapDebug_LoneLine_KeepsChpwdHookMapping()
    {
        var result = PsEmitter.Transpile("trap 'echo T' DEBUG");

        Assert.Contains("Register-BashChpwdHook", result);
    }

    [Fact]
    public void Transpile_EvalDashDash_DropsTheSeparator()
    {
        var r = PsEmitter.Transpile("eval -- \"echo hi\"");
        Assert.DoesNotContain("'--'", r);
    }

    [Fact]
    public void Transpile_TypesetWithQuotedDynamicArg_DeclaresAtRunTime()
    {
        // The operand is known only at run time: the declaration runs through the run-time eval (status 0, as bash).
        Assert.Contains("$__psbash_eval_src", PsEmitter.Transpile("typeset -a \"$code\""));
    }

    [Fact]
    public void Transpile_FunctionNamedLikeMappedCommand_CallsTheFunction()
    {
        var r = PsEmitter.Transpile("seq() { echo my; }\nseq 3")!;
        Assert.DoesNotContain("Invoke-BashSeq", r);
        Assert.Contains("-CommandType Function", r);
    }

    [Fact]
    public void Transpile_FunctionNamedCd_SkipsTheInlineCd()
    {
        var r = PsEmitter.Transpile("cd() { echo hi; }\ncd /")!;
        Assert.DoesNotContain("__psbash_cd_target", r);
    }

    [Fact]
    public void Transpile_BuiltinCd_BypassesAFunctionOfTheSameName()
    {
        var r = PsEmitter.Transpile("cd() { echo hi; }\nbuiltin cd /")!;
        Assert.Contains("__psbash_cd_target", r.Substring(r.IndexOf("}; ", StringComparison.Ordinal)));
    }

    // `builtin() { …; }` / `command() { …; }`: neither is a special builtin, so a function of that name wins (it ran the
    // builtin). Before the definition runs, or after `unset -f`, `builtin` falls back to the run-time wrapper (it has no alias).
    [Theory]
    [InlineData("builtin() { echo r; }\nbuiltin echo b", "& ((Get-Command -Name 'builtin' -CommandType Function -ErrorAction SilentlyContinue) ?? { $__psbash_argv = [string[]]$args; Invoke-BashCommand 'builtin' @__psbash_argv })")]
    [InlineData("command() { echo r; }\ncommand echo c", "& ((Get-Command -Name 'command' -CommandType Function -ErrorAction SilentlyContinue) ?? 'command')")]
    public void Transpile_FunctionNamedBuiltinOrCommand_CallsTheFunction(string bash, string call)
    {
        var r = PsEmitter.Transpile(bash)!;
        Assert.Contains(call, r);
        Assert.DoesNotContain("Invoke-BashEcho b", r);
        Assert.DoesNotContain("Invoke-BashCommand echo", r);
    }

    [Fact]
    public void Transpile_TopLevelReturn_IsRefusedWithStatus2()
    {
        var top = PsEmitter.Transpile("return 7; echo after")!;
        Assert.Contains("can only `return'' from a function or sourced script", top);
        Assert.Contains("$global:LASTEXITCODE = 2", top);
        Assert.DoesNotContain("; return", top);
        // In a function it returns, also as the keyword ending an && / || chain.
        Assert.Contains("$global:LASTEXITCODE = 7; return", PsEmitter.Transpile("f() { return 7; }")!);
        Assert.Contains("-ne 0) { return }", PsEmitter.Transpile("f() { cmd || return; }")!);
    }

    [Fact]
    public void Transpile_ReturnInEvalText_FlagsTheEvalSite()
    {
        // eval text's return leaves only the Invoke-Expression: it flags the eval site, which returns from the function.
        Assert.Contains("$global:LASTEXITCODE = 3; $global:__BashEvalReturn = $true; return",
            PsEmitter.Transpile("return 3", PsBash.Core.Transpiler.TranspileContext.Eval)!);
        Assert.DoesNotContain("__BashEvalReturn", PsEmitter.Transpile("g() { return 3; }", PsBash.Core.Transpiler.TranspileContext.Eval)!);
        Assert.DoesNotContain("__BashEvalReturn = $true", PsEmitter.Transpile("f() { return 3; }")!);
        Assert.Contains("if ($global:__BashEvalReturn) { $global:__BashEvalReturn = $false; return }",
            PsEmitter.Transpile("f() { eval \"$1\"; echo end; }")!);
        // At the top of a script the eval site has nothing to return from.
        Assert.DoesNotContain("if ($global:__BashEvalReturn)", PsEmitter.Transpile("eval \"$1\"")!);
    }

    [Theory]
    [InlineData("exit 257", "$global:LASTEXITCODE = 1; exit")]
    [InlineData("( exit -2 )", "$global:LASTEXITCODE = 254; return")]
    [InlineData("exit $v", "% 256")]
    [InlineData("exit $((n+1))", "% 256")]
    public void Transpile_ExitStatus_KeepsTheLowEightBits(string bash, string expected)
    {
        Assert.Contains(expected, PsEmitter.Transpile(bash)!);
    }

    [Theory]
    [InlineData("echo \\ ", "Invoke-BashEcho \" \"")]
    [InlineData("echo \\ x", "Invoke-BashEcho \" x\"")]
    public void Transpile_WordStartingWithAnEscapedSpace_IsOneString(string bash, string expected)
    {
        Assert.Equal(expected, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_CommandSubCommandWordWithOperands_IsResolvedFirstAtRunTime()
    {
        var r = PsEmitter.Transpile("$(exit 42) $(exit 43)")!;
        Assert.Contains("$__bashhead = (Resolve-BashCommand -Words @(if ($null -eq ($__psbash_wf = [PsBash.Cmdlets.BashWordFields]::Words(", r);
        Assert.Contains("-KeepStatus)", r);
        Assert.True(r.IndexOf("$__bashhead =", StringComparison.Ordinal) < r.IndexOf("$__bashsplat0 =", StringComparison.Ordinal));
        Assert.StartsWith("& (Resolve-BashCommand -Words", PsEmitter.Transpile("`true` X")!);
    }

    [Fact]
    public void Transpile_BuiltinWithNoCommand_Succeeds()
    {
        Assert.Contains("LASTEXITCODE = 0", PsEmitter.Transpile("builtin")!);
    }

    [Fact]
    public void Transpile_BashRematchElement_ReadsByIntKey()
    {
        var r = PsEmitter.Transpile("echo ${BASH_REMATCH[1]}")!;
        Assert.Contains("$BASH_REMATCH[1]", r);
        Assert.DoesNotContain("$BASH_REMATCH['1']", r);
    }

    [Fact]
    public void Transpile_SetDashO_Alone_ListsOptions()
    {
        Assert.Contains("Invoke-BashShopt '-o'", PsEmitter.Transpile("set -o")!);
        Assert.Contains("Invoke-BashShopt '-po'", PsEmitter.Transpile("set +o")!);
    }

    [Fact]
    public void Transpile_SetLoneDash_EndsOptionsLikeDashDash()
    {
        var r = PsEmitter.Transpile("set - a b")!;
        Assert.Contains("BashPositional", r);
        Assert.Contains("'a', 'b'", r);
    }

    [Fact]
    public void Transpile_Hostname_IsLowerCasedLikeTheHostnameCommand()
    {
        Assert.Contains("MachineName.ToLowerInvariant()", PsEmitter.Transpile("echo $HOSTNAME"));
    }

    [Theory]
    [InlineData("[[ { =~ \"{\" ]]")]
    [InlineData("[[ a=x =~ a=(x) ]]")]
    [InlineData("[[ 'a  b' =~ (a  b) ]]")]
    public void Transpile_RegexMatch_OddOperandsAndSpacedGroup_Parses(string src)
    {
        Assert.NotNull(PsEmitter.Transpile(src));
    }

    [Fact]
    public void Transpile_TrapOtherSignal_PassesThroughToInvokeBashTrap()
    {
        // trap 'cleanup' EXIT  ->  Invoke-BashTrap 'cleanup' EXIT  (not a hook)
        var result = PsEmitter.Transpile("trap 'cleanup' EXIT");

        Assert.NotNull(result);
        Assert.Contains("Invoke-BashTrap", result);
        Assert.DoesNotContain("Register-BashChpwdHook", result);
    }

    [Fact]
    public void Transpile_TrapDebug_TranspilesBodyCmd()
    {
        // trap 'update_terminal_title' DEBUG
        // rawCmd = "update_terminal_title", hash = b680c740
        var result = PsEmitter.Transpile("trap 'update_terminal_title' DEBUG");

        Assert.NotNull(result);
        Assert.Contains("Register-BashChpwdHook -Name 'b680c740'", result);
        Assert.Contains("ScriptBlock", result);
    }

    // -----------------------------------------------------------------------
    // PROMPT_COMMAND='CMD' -> Register-BashPromptHook
    // -----------------------------------------------------------------------

    [Fact]
    public void Transpile_PromptCommandSingleQuoted_EmitsRegisterBashPromptHook()
    {
        // PROMPT_COMMAND='do_something'
        var result = PsEmitter.Transpile("PROMPT_COMMAND='do_something'");

        Assert.NotNull(result);
        // The variable is set too: $PROMPT_COMMAND reads it and the REPL / piped bash -i run it (bash: echo $PROMPT_COMMAND).
        Assert.Contains("$env:PROMPT_COMMAND = 'do_something'; Register-BashPromptHook", result);
        Assert.Contains("Register-BashPromptHook -Name 'prompt-command'", result);
        Assert.Contains("ScriptBlock", result);
        Assert.Contains("Invoke-Expression", result);
    }

    [Fact]
    public void Transpile_PromptCommandDoubleQuoted_EmitsRegisterBashPromptHook()
    {
        // PROMPT_COMMAND="do_something"
        var result = PsEmitter.Transpile("PROMPT_COMMAND=\"do_something\"");

        Assert.NotNull(result);
        Assert.Contains("Register-BashPromptHook -Name 'prompt-command'", result);
        Assert.Contains("Invoke-Expression", result);
    }

    [Fact]
    public void Transpile_UnsetPromptCommand_EmitsUnregisterBashPromptHook()
    {
        // unset PROMPT_COMMAND
        var result = PsEmitter.Transpile("unset PROMPT_COMMAND");

        Assert.Equal("Unregister-BashPromptHook -Name 'prompt-command'; $env:PROMPT_COMMAND = $null", result);
    }

    [Fact]
    public void Transpile_UnsetOtherVar_PassesThroughToInvokeBashUnset()
    {
        // unset FOO  ->  Invoke-BashUnset FOO  (not a hook)
        var result = PsEmitter.Transpile("unset FOO");

        Assert.NotNull(result);
        Assert.Contains("Invoke-BashUnset", result);
        Assert.DoesNotContain("Unregister-BashPromptHook", result);
    }

    [Fact]
    public void Transpile_PromptCommandWithComplexValue_EmitsEnvVarFallback()
    {
        // PROMPT_COMMAND="$(some_cmd)" — complex value with command substitution
        // Cannot statically transpile; falls back to env var assignment
        var result = PsEmitter.Transpile("PROMPT_COMMAND=\"$(some_cmd)\"");

        Assert.NotNull(result);
        Assert.Contains("$env:PROMPT_COMMAND", result);
        Assert.DoesNotContain("Register-BashPromptHook", result);
    }

    [Fact]
    public void ShortHash_KnownInput_ReturnsExpected8HexChars()
    {
        // Regression guard: hash must be stable across builds.
        Assert.Equal("d66c2688", PsEmitter.ShortHash("do_something"));
        Assert.Equal("336d5ebc", PsEmitter.ShortHash("-"));
        Assert.Equal("b680c740", PsEmitter.ShortHash("update_terminal_title"));
        Assert.Equal("d0104599", PsEmitter.ShortHash("fnm use"));
    }

    // ---- RC-7: unquoted variable word-splitting ----------------------------

    [Fact]
    public void Transpile_UnquotedVarArg_EmitsSplatWithWordSplit()
    {
        // bash: an unquoted $x operand is word-split on IFS and elided when
        // empty. The emitter hoists it to a temp var holding the split array
        // and PowerShell-splats it.
        var result = PsEmitter.Transpile("echo a $x b");

        Assert.Contains("$__bashsplat0 = " + PsBuild.WordSplitArray("$env:x"), result);
        Assert.Contains("@__bashsplat0", result);
        // Wrapped in & { } so the temp assignment never leaks into a pipeline.
        Assert.Contains("& {", result);
    }

    [Fact]
    public void Transpile_QuotedVarArg_NotSplat()
    {
        // "$x" (quoted) keeps the existing single-argument expansion — only
        // bare unquoted $x triggers word-splitting.
        var result = PsEmitter.Transpile("echo \"$x\"");

        Assert.DoesNotContain("__bashsplat", result);
    }

    [Fact]
    public void Transpile_CommandWordIsVar_NotSplat()
    {
        // The command word itself must resolve to a name; it is never splat.
        var result = PsEmitter.Transpile("$cmd arg");

        Assert.DoesNotContain("__bashsplat", result);
    }

    [Fact]
    public void Transpile_UnquotedPositionalList_SplitsEachParameterOnIfs()
    {
        // Unquoted $@ is joined with IFS[0] and split again (IFS='' keeps each parameter whole), through
        // the splat so a custom IFS and globbing apply per parameter.
        var result = PsEmitter.Transpile("echo $@");

        Assert.Contains("$__psbash_wp = @(4, (@(", result);
    }

    [Fact]
    public void Transpile_MappedCommandUnquotedVarArg_EmitsSplat()
    {
        // The passthrough path (mapped Invoke-Bash* cmdlets) also routes a pure
        // unquoted variable operand through the splat.
        var result = PsEmitter.Transpile("grep $pattern file.txt");

        Assert.Contains("__bashsplat0", result);
        Assert.Contains("@__bashsplat0", result);
    }

    [Fact]
    public void Transpile_MultipleUnquotedVarArgs_DistinctTempVars()
    {
        var result = PsEmitter.Transpile("echo $a $b");

        Assert.Contains("$__bashsplat0", result);
        Assert.Contains("$__bashsplat1", result);
    }

    [Fact]
    public void Transpile_ExitWithUnquotedVar_DoesNotSplat()
    {
        // `exit` is a PowerShell STATEMENT keyword, not a command, so
        // `exit @__bashsplat0` is a hard parse error that poisons the whole
        // emitted file. Found by the real-world .sh corpus sweep on
        // scripts/test.sh (`exit $test_exit`).
        var result = PsEmitter.Transpile("exit $code");

        Assert.DoesNotContain("@__bashsplat", result);
        // The status goes into $LASTEXITCODE first (a host-less runspace drops exit's argument: NestedShell), then exit.
        Assert.StartsWith("$global:LASTEXITCODE = $(", result);
        Assert.EndsWith("; exit $global:LASTEXITCODE", result);
        // Empty unquoted operand is elided in bash, so `exit` keeps $? —
        // modeled as the $global:LASTEXITCODE fallback.
        Assert.Contains("$global:LASTEXITCODE", result);
    }

    [Fact]
    public void Transpile_ExitWithUnquotedVar_EmitsParseableSplitValue()
    {
        var result = PsEmitter.Transpile("exit $code");

        // The word-split array is still built (bash word-splitting semantics),
        // it is just consumed as a VALUE rather than splatted.
        Assert.Contains(PsBuild.WordSplitArray("$env:code"), result);
        Assert.Contains("$__bashexit[0]", result);
    }

    // ---- `:`-form empty test / statement keyword in a &&-|| chain ----------

    [Theory]
    // The `:` forms act on unset OR EMPTY, the colon-less forms on unset ONLY.
    // `$env:X` is $null when unset but "" when set-to-empty, so `??` is EXACT for
    // the colon-less forms and was WRONG for the `:` forms.
    [InlineData("echo ${V:-d}", "split:($env:V ? $env:V : \"d\")")]
    [InlineData("echo ${V-d}", "split:($env:V ?? \"d\")")]
    [InlineData("echo ${V:=d}", "($env:V ? $env:V : ($env:V = \"d\"))")]
    [InlineData("echo ${V=d}", "($env:V ?? ($env:V = \"d\"))")]
    public void Transpile_ParamExpansionColonForm_TestsEmptyNotJustUnset(
        string bash, string expected)
        => Assert.Equal(SplitEcho(expected.StartsWith("split:") ? expected[6..] : expected), PsEmitter.Transpile(bash));

    [Theory]
    // PowerShell's &&/|| chain wants a COMMAND on the right; a statement keyword
    // there is parsed as a command NAME. `&& break` printed "The term 'break' is
    // not recognized" and the loop ran on, and `|| exit 1` simply DID NOT EXIT —
    // the script sailed past the guard it was written to enforce.
    [InlineData("cmd || exit 1", "-ne 0) { $global:LASTEXITCODE = 1; exit $global:LASTEXITCODE }")]
    public void Transpile_ChainEndingInStatementKeyword_RewritesToIf(
        string bash, string expectedTail)
    {
        var result = PsEmitter.Transpile(bash);

        Assert.StartsWith("cmd; if ($global:LASTEXITCODE ", result);
        Assert.EndsWith(expectedTail, result);
    }

    [Theory]
    [InlineData("for i in 1 2; do cmd && continue; done", "-eq 0) { $global:LASTEXITCODE = 0; continue ")]
    [InlineData("for i in 1 2; do cmd && break; done", "-eq 0) { $global:LASTEXITCODE = 0; break ")]
    public void Transpile_LoopControlEndingAChainInALoop_RewritesToIf(string bash, string expectedPart)
    {
        // Same rewrite as above, inside the loop the keyword needs (a loop-less top-level one is a warning no-op).
        Assert.Contains(expectedPart, PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_ChainOfOrdinaryCommands_KeepsNativeChainOperator()
    {
        // Only a trailing statement KEYWORD forces the rewrite.
        Assert.Equal("a; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) && b", PsEmitter.Transpile("a && b"));
    }

    [Fact]
    public void Transpile_LongerChainEndingInKeyword_ConditionIsTheWholePrefix()
    {
        var result = PsEmitter.Transpile("a && b || exit 1");

        Assert.Equal("a; $(if (-not $? -or $global:LASTEXITCODE -ne 0) { Write-Error '' -ErrorAction SilentlyContinue }) && b; if ($global:LASTEXITCODE -ne 0) { $global:LASTEXITCODE = 1; exit $global:LASTEXITCODE }", result);
    }

    // ---- subshell exit scoping / glob class with an expansion --------------

    [Fact]
    public void Transpile_ExitInsideSubshell_IsScopedNotProcessExit()
    {
        // bash: `exit` in `( … )` leaves only the SUBSHELL and sets $? in the
        // parent, so `(exit 7); echo $?` prints 7 and keeps running. Emitted as a
        // bare PowerShell `exit` it terminated the WHOLE shell and the `echo $?`
        // never ran — found by the oracle differential sweep.
        var result = PsEmitter.Transpile("(exit 7); echo $?");

        Assert.StartsWith("& { $__psbash_ss = ", result);
        Assert.Contains("$global:LASTEXITCODE = 7; return", result);
        Assert.EndsWith("Invoke-BashEcho $global:LASTEXITCODE", result);
    }

    [Fact]
    public void Transpile_ExitOutsideSubshell_StaysProcessExit()
    {
        Assert.Equal("$global:LASTEXITCODE = 5; exit $global:LASTEXITCODE", PsEmitter.Transpile("exit 5"));
    }

    [Fact]
    public void Transpile_CommandSub_ScopeOnlyWhenTheBodyCouldChangeShellState()
    {
        // A pipeline of mapped, inert commands cannot change shell state: it keeps the cheap form.
        Assert.DoesNotContain("$__psbash_ss", PsEmitter.Transpile("v=$(echo a | tr a b)"));
        Assert.DoesNotContain("$__psbash_ss", PsEmitter.Transpile("v=$(printf '%s' x)"));
        // A possible function, a state builtin, `printf -v`, or a list must get the subshell scope.
        foreach (var bash in new[] { "v=$(f)", "v=$(cd /)", "v=$(printf -v q x)", "v=$(x=1; echo $x)", "v=$(shopt -s nullglob)" })
            Assert.Contains("[PsBash.Cmdlets.BashShellState]::Save(", PsEmitter.Transpile(bash));
    }

    [Theory]
    [InlineData("set -o pipefail", "$true")]
    [InlineData("set +o pipefail", "$false")]
    public void Transpile_SetPipefail_TogglesTheRuntimeFlag(string bash, string value)
    {
        // Used to fall through to a bare `set …` (PowerShell's Set-Variable alias), then to a silent no-op.
        Assert.Equal($"$global:__BashPipefail = {value}; " + PsBuild.SetStatus(0), PsEmitter.Transpile(bash));
    }

    [Theory]
    [InlineData("set -o pipefail -e")]
    [InlineData("set -e -o pipefail")]
    [InlineData("set -eo pipefail")]
    public void Transpile_SetPipefailWithOtherOptions_AppliesBoth(string bash)
    {
        var result = PsEmitter.Transpile(bash);
        Assert.Contains("$global:__BashPipefail = $true", result);
        Assert.Contains("$global:__BashErrexit = $true", result);
    }

    [Fact]
    public void Transpile_PipelineInPipefailScript_RecordsEveryStageAndFoldsTheStatus()
    {
        var result = PsEmitter.Transpile("set -o pipefail; false | true");
        Assert.Contains("$__pf = [int[]]::new(2);", result);
        Assert.Contains("Invoke-BashPipeStage -Slot $__pf -Index 0 -Script {", result);
        Assert.Contains("Invoke-BashPipeStage -Slot $__pf -Index 1 -Script {", result);
        Assert.Contains("if ($global:__BashPipefail)", result);
        Assert.DoesNotContain("Invoke-BashFusedPipeline", result);
    }

    [Fact]
    public void Transpile_PipeStatusReference_RecordsPerStageStatus()
    {
        var result = PsEmitter.Transpile("true | false | true; echo ${PIPESTATUS[1]}");
        Assert.Contains("$global:PIPESTATUS = $__pf", result);
        // A failing `false` in the MIDDLE of the pipeline must still report its own status.
        Assert.Contains("Invoke-BashPipeStage -Slot $__pf -Index 1 -Script { & { Out-Null; $($global:LASTEXITCODE = 1", result);
    }

    [Theory]
    [InlineData("echo hi | sh -c 'cat; exit 33' | cat; echo ${PIPESTATUS[1]}", "-Index 1 -Script { Invoke-BashBash '-c' 'cat; exit 33' }")]
    [InlineData("echo hi | grep \"a; b\" | cat; echo ${PIPESTATUS[1]}", "-Index 1 -Script { Invoke-BashGrep \"a; b\" }")]
    public void Transpile_PipeStageWithSemicolonInAQuotedArg_KeepsItsPipedInput(string bash, string stage)
    {
        // `& { }` does not pass $input on, so a stage wrapped for the `;` inside its quoted operand ran with no stdin:
        // `echo hi | sh -c 'cat; exit 33' | wc -l` printed 0 whenever the script read PIPESTATUS (bash prints 1).
        Assert.Contains(stage, PsEmitter.Transpile(bash)!);
    }

    [Theory]
    [InlineData("r() { echo x; }", true)]
    [InlineData("h() { echo x; }", true)]
    [InlineData("greet() { echo x; }", false)]
    [InlineData("cd() { echo x; }", false)] // a bash command: the emitter maps it, never the alias
    public void Transpile_FunctionNamedLikeAPsAlias_DropsTheAliasFirst(string bash, bool dropsAlias)
        => Assert.Equal(dropsAlias, PsEmitter.Transpile(bash)!.Contains("Remove-Item -LiteralPath 'Alias:", StringComparison.Ordinal));

    [Fact]
    public void Transpile_PipelineWithoutPipefail_IsUnchanged()
        => Assert.DoesNotContain("Invoke-BashPipeStage", PsEmitter.Transpile("false | true"));

    [Theory]
    [InlineData("x=old; x=new echo \"$x\"", "Invoke-BashEcho \"$env:__psbash_ea_x\"")]
    [InlineData("a=2 b=$a env", "$env:b = \"$env:__psbash_ea_a\"")]
    public void Transpile_EnvPrefix_ArgumentsExpandBeforeTheAssignment(string bash, string expected)
    {
        var result = PsEmitter.Transpile(bash);
        Assert.Contains(expected, result);
        Assert.Contains("$env:__psbash_ea_", result);
    }

    [Fact]
    public void Transpile_EnvPrefixNotReadByTheCommand_KeepsTheOriginalText()
        => Assert.DoesNotContain("__psbash_ea_", PsEmitter.Transpile("x=1 env"));

    [Fact]
    public void Transpile_SetPlusOXtrace_TurnsTracingOffAndClearsTheFlag()
        => Assert.Equal("Set-PSDebug -Off; $global:__BashXtrace = $false" + "; " + PsBuild.SetStatus(0), PsEmitter.Transpile("set +o xtrace"));

    [Fact]
    public void Transpile_CommandSubWithOwnSetE_StartsErrexitOffAndChecksItsBody()
    {
        // bash: errexit is not inherited into $( ), but a set -e inside applies there.
        var result = PsEmitter.Transpile("v=$(set -e; false; echo after)");
        Assert.Contains("$global:__BashErrexit = $false; " + PsBuild.ErrexitSuppressVar + " = 0; ", result);
        Assert.Contains(ErrexitCheckInsideScope("return"), result);
    }

    [Fact]
    public void Transpile_PlainSubshell_GetsTheShellStateScope()
    {
        // Every subshell is the full scope: even `(echo a)` could not be proven free of state
        // changes once its body grows, and a scope-less subshell let `( set -e )` / `( x=1 )`
        // leak into the parent. The script block also serves the scoped `exit` return.
        Assert.Equal(Sub("Invoke-BashEcho a"), PsEmitter.Transpile("(echo a)"));
    }

    [Fact]
    public void Transpile_GlobClassContainingExpansion_PreservesTheVariable()
    {
        // `[$x]` was swallowed whole into a GlobPart, so the emitted pattern text
        // `[$x]` made PowerShell read `$x` as ITS OWN (undefined) variable and
        // `x="a b"; echo [$x]` printed `[]` — total, silent data loss.
        // Unquoted, the value is split too: the text is glued to the first and last field.
        Assert.Contains("$__psbash_wp = @(2, '[', 3, ($env:x), 2, ']')", PsEmitter.Transpile("echo [$x]"));
        Assert.Contains("$__psbash_wp = @(2, 'x[', 3, ($env:y), 2, ']z')", PsEmitter.Transpile("echo x[$y]z"));
    }

    [Fact]
    public void Transpile_StaticGlobClass_StillAGlob()
    {
        // A class with no expansion keeps its glob handling.
        Assert.Equal(GlobSplat("[abc]"), PsEmitter.Transpile("echo [abc]"));
        Assert.Equal(GlobSplat("[[:digit:]]"), PsEmitter.Transpile("echo [[:digit:]]"));
    }

    // ---- redirect / test-operator / unmodelable-expansion degradations -----

    [Fact]
    public void Transpile_RedundantStderrMerge_EmittedOnce()
    {
        // `&>` already emits the 2>&1 merge, so the redundant-but-legal bash
        // `cmd &>/dev/null 2>&1` emitted `>$null 2>&1 2>&1` — PowerShell rejects
        // redirecting a stream twice ("The error stream ... already redirected").
        Assert.Equal("cmd >$null 2>&1", PsEmitter.Transpile("cmd &>/dev/null 2>&1"));
    }

    [Fact]
    public void Transpile_StdoutFileRedirectWithStderrMerge_KeepsBoth()
    {
        // The dedupe must drop ONLY a bare duplicate merge, never a fragment that
        // also carries a stdout redirect.
        Assert.Equal("cmd >$null 2>&1", PsEmitter.Transpile("cmd >/dev/null 2>&1"));
    }

    [Theory]
    // Oracle-verified: inside [[ ]] both == and != GLOB-match, and quoting is
    // per-SEGMENT — bash drops the quotes and the quoted chars stay literal.
    [InlineData("[[ \"$x\" != \"http\"* ]]", "-not [PsBash.Cmdlets.BashPatternMatch]::MatchesPattern($env:x, 'http*')")]
    [InlineData("[[ \"$x\" == \"http\"* ]]", "MatchesPattern($env:x, 'http*')")]
    [InlineData("[[ \"$x\" == http* ]]", "MatchesPattern($env:x, 'http*')")]
    // A fully-quoted pattern is LITERAL: a string compare, the `*` never active.
    [InlineData("[[ \"$x\" == \"a*b\" ]]", "StringEquals($env:x, 'a*b')")]
    // A quoted `*` beside an active one: escaped in the canonical pattern text.
    [InlineData("[[ \"$x\" == \"a*\"* ]]", "MatchesPattern($env:x, 'a\\**')")]
    public void Transpile_ExtendedTestGlob_NormalizesPatternPerSegment(
        string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_UnmodelableExpansion_DegradesToEmptyStringNotBrokenEnvRef()
    {
        // ZSH-only syntax in a dual-shell script's dead branch (git-completion.bash
        // guards it with [[ -n ${ZSH_VERSION-} ]]). bash PARSES the file fine, so
        // rejecting it would be stricter than the oracle — but the bare `$env:` we
        // used to emit is not valid PowerShell and killed the whole file's parse.
        var result = PsEmitter.Transpile("unset ${(M)${(k)parameters[@]}:#pat*}");

        Assert.DoesNotContain("$env:", result);
    }

    // ---- nested-context quoting / general-path arg quoting -----------------

    [Fact]
    public void Transpile_ParamExpansionInsideCommandSubInString_UsesInertSingleQuotes()
    {
        // A command substitution resets `inDoubleQuote` for its body but does NOT
        // leave the enclosing double-quoted string. Keying the quote character on
        // inDoubleQuote alone emitted `… ? "--dir=$env:x" : "" …` inside
        // `"$( … )"`, and the empty `""` closed the OUTER string ("The string is
        // missing the terminator") — it broke git-completion.bash.
        var result = PsEmitter.Transpile("echo \"$(git ${x:+--dir=$x} rev-parse)\"");

        // The quoted $( ) is a bare value now, so the body is not inside any string and the
        // `""` alternative is safe; what must hold is that no outer "$( … )" string exists.
        // `git` is not a mapped command (it could be a function), so the body gets the subshell scope.
        Assert.StartsWith("Invoke-BashEcho $((@(& { $__psbash_ss = ", result);
        Assert.Contains("$__psbash_wp = @(3, ((($env:x ? ", result);
        Assert.DoesNotContain("\"$(", result);
    }

    [Fact]
    public void Transpile_ParamExpansionUnnested_KeepsDoubleQuotedForm()
    {
        // Un-nested, the readable double-quoted shape is retained.
        Assert.Equal(SplitEcho("($env:x ? \"alt\" : \"\")"),
            PsEmitter.Transpile("echo ${x:+alt}"));
    }

    [Fact]
    public void Transpile_ExternalCommandCommaFlag_IsQuoted()
    {
        // `,` is PowerShell's array separator: `cc -Wp,-v` emitted "Missing
        // argument in parameter list". The mapped-cmdlet path already quoted
        // these; the general/external path did not (Loom's build script).
        Assert.Equal("cc \"-Wp,-v\" -x c++ -", PsEmitter.Transpile("cc -Wp,-v -x c++ -"));
    }

    [Fact]
    public void Transpile_ExternalCommandColonFlag_QuotedSoItArrivesWhole()
    {
        // A bare `-Foo:bar` reaches a PowerShell callee (a bash function, a program's stand-in) as `-Foo:` and `bar`;
        // a program gets the same text quoted or not. A Verb-Noun cmdlet keeps it bare (PsEmitterDashOperandTests).
        Assert.Equal("cmd '-Foo:bar'", PsEmitter.Transpile("cmd -Foo:bar"));
    }

    [Fact]
    public void Transpile_ExternalCommandAlreadyQuotedFlag_NotDoubleWrapped()
    {
        // Re-wrapping an already-quoted arg is the `-F","` -> `"-F","` array-split trap.
        Assert.Equal("cmd \"-a,b\"", PsEmitter.Transpile("cmd \"-a,b\""));
    }

    // ---- bare `,` literal in an ARGUMENT word (PowerShell array separator) ----

    [Theory]
    [InlineData("sed -n 725,750p f", "Invoke-BashSed '-n' '725,750p' f")]
    [InlineData("cut -f1,3 f", "Invoke-BashCut -f1,3 f")]   // placeholder, asserted below
    [InlineData("echo a,b", "Invoke-BashEcho 'a,b'")]
    [InlineData("printf '%s\\n' x,y", "Invoke-BashPrintf '%s\\n' 'x,y'")]
    [InlineData("git log --format=%h,%s", "git log \"--format=%h,%s\"")]
    [InlineData("cmd 1,2 3,4", "cmd '1,2' '3,4'")]
    public void Transpile_UnquotedCommaLiteralArg_IsQuotedNotArray(string bash, string expected)
    {
        var result = PsEmitter.Transpile(bash);
        if (bash.StartsWith("cut"))
        {
            // cut is on OrderedArgCommands: every dash literal is single-quoted.
            Assert.Equal("Invoke-BashCut '-f1,3' f", result);
            return;
        }
        Assert.Equal(expected, result);
    }

    // A glob word that also carries a bare `,` was emitted bare: PowerShell bound it as an
    // ARRAY (`*.c,x` -> @('*.c','x')). Bash keeps the comma literal inside the pattern.
    [Theory]
    [InlineData("ls *.c,x", "*.c,x", "Invoke-BashLs")]
    [InlineData("echo a*,b", "a*,b", "Invoke-BashEcho")]
    [InlineData("cat f*,g", "f*,g", "Invoke-BashCat")]
    [InlineData("cat f?,g[12]", "f?,g[12]", "Invoke-BashCat")]
    public void Transpile_GlobWordWithCommaLiteral_IsOneQuotedPattern(
        string bash, string pattern, string command)
    {
        // The comma stays inside ONE single-quoted pattern string (an array in PowerShell otherwise).
        Assert.Equal(GlobSplat(pattern, command), PsEmitter.Transpile(bash));
    }

    [Fact]
    public void Transpile_CommaWordMixedWithVariable_FlattensToOneString()
    {
        var result = PsEmitter.Transpile("cmd $x,y a,\"b\"");
        Assert.DoesNotContain(" $env:x,y", result);
        // `$x,y` unquoted splits $x; the comma stays inside the quoted suffix.
        Assert.Contains("$__psbash_wp = @(3, ($env:x), 2, ',y')", result);
        Assert.Contains("\"a,b\"", result);
    }

    [Fact]
    public void Transpile_CommaLiteralInSplatPath_IsQuoted()
    {
        var result = PsEmitter.Transpile("cmd $x 1,2");
        Assert.Contains("'1,2'", result);
    }

    [Fact]
    public void Transpile_BraceExpansionAndQuotedComma_Unchanged()
    {
        Assert.Equal("Invoke-BashEcho @('a','b')", PsEmitter.Transpile("echo {a,b}"));
        Assert.Equal("Invoke-BashEcho \"a,b\"", PsEmitter.Transpile("echo \"a,b\""));
        Assert.Equal("Invoke-BashEcho 'a,b'", PsEmitter.Transpile("echo 'a,b'"));
    }

    [Theory]
    [InlineData("echo hi > a,b", "Invoke-BashEcho hi | Invoke-BashRedirect -Path 'a,b'")]
    [InlineData("echo /tmp/a,b", "Invoke-BashEcho \"$([PsBash.Cmdlets.BashRuntime]::TmpDir() ?? (Stop-BashWithoutTmp))/a,b\"")]
    [InlineData("echo a\\,b", "Invoke-BashEcho a`,b")]
    [InlineData("x=a,b", "$env:x = \"a,b\"; $global:LASTEXITCODE = 0")]
    [InlineData("arr=(a,b c)", "$arr = @(\"a,b\",\"c\"); if ($?) { $global:LASTEXITCODE = 0 }")]
    [InlineData("for i in a,b c; do :; done", null)]
    public void Transpile_CommaInOtherContexts_StaysOneWord(string bash, string? expected)
    {
        var result = PsEmitter.Transpile(bash);
        if (expected is not null)
            Assert.Equal(expected, result);
        else
            Assert.Contains("'a,b','c'", result);
    }

    // ---- positional-parameter slices ${@:off[:len]} ------------------------

    [Theory]
    [InlineData("echo \"${@: -1}\"")]
    [InlineData("echo \"${@:1}\"")]
    [InlineData("echo \"${@:2}\"")]
    [InlineData("echo \"${@:1:2}\"")]
    [InlineData("echo \"${*: -2}\"")]
    public void Transpile_PositionalSlice_DoesNotEmitEmptyEnvReference(string bash)
    {
        // `@`/`*` are not var chars, so the braced-var name read as EMPTY and the
        // emitter produced the bare `$env:` — not valid PowerShell, and it broke
        // the whole file's parse. `${@: -1}` is how zoxide's shell hook reads its
        // target directory, so this hit every copy of that script.
        var result = PsEmitter.Transpile(bash);

        Assert.DoesNotContain("$env:\"", result);
        Assert.DoesNotContain("$env: ", result);
        Assert.Contains("$global:BashPositional", result);
    }

    [Theory]
    // Oracle-verified index mapping: bash counts positionals from $1, but the
    // emitted array's index 0 already holds $1, so a POSITIVE offset shifts down
    // by one while a NEGATIVE offset (counting from the end) passes through.
    [InlineData("echo \"${@:1}\"", "$__psbO = 1;")]
    [InlineData("echo \"${@:2}\"", "$__psbO = 2;")]
    [InlineData("echo \"${@: -1}\"", "$__psbO = -1;")]
    [InlineData("echo \"${@: -2}\"", "$__psbO = -2;")]
    public void Transpile_PositionalSlice_MapsOffsetToArrayIndex(
        string bash, string expectedOffset)
        => Assert.Contains(expectedOffset, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_BarePositionalAll_UnaffectedBySliceParsing()
    {
        // The suffix-less ${@} must keep its dedicated expansion; alone it splats, one argument per parameter.
        Assert.Equal(
            "& { $__bashsplat0 = @($(if ($null -ne $global:BashPositional) { $global:BashPositional } else { $args })); Invoke-BashEcho @__bashsplat0 }",
            PsEmitter.Transpile("echo \"${@}\""));
    }

    // ---- composed command words / subshell redirect / file-compare tests ---

    [Theory]
    // A command word that is not a bare NAME needs the `&` call operator AND must
    // be one PowerShell token. Every multi-part form below used to emit bare
    // concatenated parts, which PowerShell read as an expression — unparseable.
    [InlineData("$gobin/go help", "& \"$env:gobin/go\" help")]
    [InlineData("$dir/$name x", "& \"$env:dir/$env:name\" x")]
    [InlineData("\"$d\"/go v", "& \"$env:d/go\" v")]
    [InlineData("~/bin/foo a", "& \"$HOME/bin/foo\" a")]
    public void Transpile_ComposedCommandWord_EmitsCallOperatorAndSingleToken(
        string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    [Theory]
    // A word made only of literals stays a bare command name, as in bash.
    [InlineData("echo hi", "Invoke-BashEcho hi")]
    [InlineData("ls -la", "Invoke-BashLs '-la'")]
    public void Transpile_LiteralCommandWord_StaysBareName(string bash, string expected)
        => Assert.Equal(expected, PsEmitter.Transpile(bash));

    [Fact]
    public void Transpile_SubshellWithStdoutRedirect_WrapsBodyAsPipelineHead()
    {
        // The subshell body is `try { … } finally { … }` — a statement, which
        // cannot head the `| Invoke-BashRedirect` pipe. Hit Go's mkerrors.sh.
        var result = PsEmitter.Transpile("(echo a; echo b) > f");

        Assert.StartsWith("& { $__psbash_ss = ", result);
        Assert.Contains("} } | Invoke-BashRedirect -Path f", result);
    }

    [Fact]
    public void Transpile_SubshellWithoutRedirect_KeepsUnwrappedFastPath()
    {
        var result = PsEmitter.Transpile("(echo a; echo b)");

        Assert.DoesNotContain("& { try {", result);
    }

    [Theory]
    [InlineData("-nt")]
    [InlineData("-ot")]
    [InlineData("-ef")]
    public void Transpile_FileComparisonTestOperator_EmitsRealTest(string op)
    {
        // Previously unimplemented: the emitter joined the operands with spaces
        // and produced the never-valid `$env:a -ef $env:b` (Go's etetest.sh).
        var result = PsEmitter.Transpile($"[ \"$a\" {op} \"$b\" ]");

        Assert.DoesNotContain($" {op} ", result);
        Assert.Contains("Get-BashTestItem $env:a", result);
        Assert.Contains("Get-BashTestItem $env:b", result);
    }

    [Fact]
    public void Transpile_NewerThanTest_MissingOperandsFollowBash()
    {
        // Oracle-verified: `a -nt b` is true when a exists and b does not, and
        // false when a does not exist (regardless of b).
        var result = PsEmitter.Transpile("[ a -nt b ]");

        Assert.Contains("if ($null -eq $__psbash_ftA) { $false }", result);
        Assert.Contains("elseif ($null -eq $__psbash_ftB) { $true }", result);
        Assert.Contains("LastWriteTimeUtc -gt", result);
    }

    // ---- command-sub pipeline head / bare @ sigil --------------------------

    [Fact]
    public void Transpile_CommandSubOfEnvPrefixedCommand_WrapsStatementListAsPipelineHead()
    {
        // `LC_TIME=C date` emits `$__saved… = …; try { … } finally { … }` — a
        // statement LIST, which cannot head a pipeline. Unwrapped it emitted
        // "An empty pipe element is not allowed" (Go's make.bash).
        var result = PsEmitter.Transpile("echo x$(LC_TIME=C date)");

        Assert.Contains("$((@(& { $__psbash_ss = ", result);
        Assert.Contains("try { $__saved_LC_TIME", result);
        Assert.Contains("} | ConvertTo-BashCapture -Join)", result);
    }

    [Fact]
    public void Transpile_CommandSubOfCd_WrapsStatementListAsPipelineHead()
    {
        // cd emits an if/else statement list from a Command.Simple node — the
        // AST-type-only check called it pipeable and broke the parse.
        var result = PsEmitter.Transpile("echo x$(cd /tmp)");

        // Wrapped in the subshell scope (cd changes shell state), whose body is the cd list.
        Assert.Contains("$((@(& { $__psbash_ss = ", result);
        Assert.Contains("try { $__psbash_cd_target", result);
    }

    [Fact]
    public void Transpile_CommandSubOfPlainPipeline_KeepsUnwrappedFastPath()
    {
        // A genuine single pipeline must NOT pay for a redundant & { } wrap.
        var result = PsEmitter.Transpile("x=$(grep a b | head -1)");

        Assert.DoesNotContain("& {", result);
    }

    [Fact]
    public void Transpile_CommandSubWithSemicolonInsideQuotedOperand_KeepsFastPath()
    {
        // The pipeline-head classifier is quote-aware: a ';' inside a string
        // operand is not a statement separator.
        var result = PsEmitter.Transpile("echo x$(echo \"a;b\")");

        // The only block is the split word's own; the substitution body is not wrapped as a statement list.
        Assert.DoesNotContain("$__psbash_ss", result);
        Assert.Contains("$((@(Invoke-BashEcho \"a;b\" | ConvertTo-BashCapture -Join)))", result);
    }

    [Fact]
    public void Transpile_BareAtSignLiteral_EscapesPowerShellSplatSigil()
    {
        // `@` is an ordinary character in bash but PowerShell's splat sigil.
        // Bare `echo @` emitted an unparseable "Unrecognized token".
        var result = PsEmitter.Transpile("echo @");

        Assert.Equal("Invoke-BashEcho `@", result);
    }

    [Fact]
    public void Transpile_BareAtSignPrefixedLiteral_EscapesToAvoidSilentSplat()
    {
        // This one PARSED but was silently WRONG: `cmd @arg` splatted the
        // PowerShell variable $arg instead of passing the literal text `@arg`.
        var result = PsEmitter.Transpile("cmd @arg");

        Assert.Equal("cmd `@arg", result);
    }

    [Fact]
    public void Transpile_AtSignNotLeading_NotEscaped()
    {
        // Only a LEADING @ is a PowerShell sigil.
        Assert.Equal("Invoke-BashEcho a@b", PsEmitter.Transpile("echo a@b"));
    }

    [Fact]
    public void Transpile_BraceExpansionArray_NotEscapedAsSplatSigil()
    {
        // The emitter's OWN @(...) array is real PowerShell syntax — escaping it
        // would break brace expansion.
        Assert.Equal("Invoke-BashEcho @('a','b')", PsEmitter.Transpile("echo {a,b}"));
    }

    [Theory]
    [InlineData("exit $code")]
    [InlineData("return $code")]
    [InlineData("code=1; exit $code")]
    [InlineData("f() { return $rc; }")]
    [InlineData("break $n")]
    [InlineData("continue $n")]
    public void Transpile_StatementKeywordWithUnquotedVar_NeverSplats(string bash)
    {
        // Regression guard for the whole PsStatementKeywordCommands set: a
        // splatted argument after a PowerShell statement keyword never parses.
        // The parse itself is asserted by the parseability contract suite
        // (PsBash.Host.Tests/Transpiler) — Core.Tests has no PowerShell SDK.
        var result = PsEmitter.Transpile(bash);

        Assert.DoesNotContain("@__bashsplat", result);
    }

    [Fact]
    public void CompactCommandChain_GitAddCommitPush_ReturnsStableRouteAndSummary()
    {
        var chain = MakeAndOrChain("&&", "&&",
            MakeSimple("git", "add", "."),
            MakeSimple("git", "commit", "-m", "message"),
            MakeSimple("git", "push"));

        Assert.True(CompactCommandChain.TryClassify(chain, out var result));
        Assert.NotNull(result);
        Assert.Equal("git.stage-commit-push.v1", result.RouteKey);
        Assert.Equal("Stage changes, create a commit, and push it.", result.ActionSummary);
    }

    [Theory]
    [InlineData("||", "&&")]
    [InlineData("&&", "||")]
    [InlineData("||", "||")]
    public void CompactCommandChain_OrOrOrMixedOperators_IsRejected(string first, string second)
    {
        var chain = MakeAndOrChain(first, second,
            MakeSimple("git", "add", "."), MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(chain, out var result));
        Assert.Null(result);
    }

    [Fact]
    public void CompactCommandChain_PipelineNode_IsRejected()
    {
        var pipeline = new Command.Pipeline(
            ImmutableArray.Create<Command>(MakeSimple("git", "add", "."), MakeSimple("cat")),
            ImmutableArray.Create("|"), false);
        var chain = MakeAndOrChain("&&", "&&", pipeline,
            MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Fact]
    public void CompactCommandChain_CompoundNode_IsRejected()
    {
        var subshell = new Command.Subshell(MakeSimple("git", "add", "."), ImmutableArray<Redirect>.Empty);
        var chain = MakeAndOrChain("&&", "&&", subshell,
            MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Fact]
    public void CompactCommandChain_Redirect_IsRejected()
    {
        var add = MakeSimple("git", "add", ".") with
        {
            Redirects = ImmutableArray.Create(new Redirect(">", 1, MakeWord("log")))
        };
        var chain = MakeAndOrChain("&&", "&&", add,
            MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Fact]
    public void CompactCommandChain_EnvironmentPrefix_IsRejected()
    {
        var add = MakeSimple("git", "add", ".") with
        {
            EnvPairs = ImmutableArray.Create(new EnvPair("MODE", MakeWord("safe")))
        };
        var chain = MakeAndOrChain("&&", "&&", add,
            MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Fact]
    public void CompactCommandChain_HereDocument_IsRejected()
    {
        var add = MakeSimple("git", "add", ".") with
        {
            HereDocs = ImmutableArray.Create(new HereDoc("input", false, false))
        };
        var chain = MakeAndOrChain("&&", "&&", add,
            MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Fact]
    public void CompactCommandChain_ExtraCommand_IsRejected()
    {
        var chain = new Command.AndOrList(
            ImmutableArray.Create<Command>(MakeSimple("git", "add", "."),
                MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"), MakeSimple("echo", "done")),
            ImmutableArray.Create("&&", "&&", "&&"));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Fact]
    public void CompactCommandChain_DynamicCommandWord_IsRejected()
    {
        var dynamicGit = new CompoundWord(ImmutableArray.Create<WordPart>(new WordPart.SimpleVarSub("git")));
        var add = new Command.Simple(
            ImmutableArray.Create(dynamicGit, MakeWord("add"), MakeWord(".")),
            ImmutableArray<EnvPair>.Empty, ImmutableArray<Redirect>.Empty);
        var chain = MakeAndOrChain("&&", "&&", add,
            MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Fact]
    public void CompactCommandChain_DynamicArgument_IsRejected()
    {
        var dynamicArg = new CompoundWord(ImmutableArray.Create<WordPart>(new WordPart.SimpleVarSub("files")));
        var add = new Command.Simple(
            ImmutableArray.Create(MakeWord("git"), MakeWord("add"), dynamicArg),
            ImmutableArray<EnvPair>.Empty, ImmutableArray<Redirect>.Empty);
        var chain = MakeAndOrChain("&&", "&&", add,
            MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Theory]
    [InlineData("status", "commit", "push")]
    [InlineData("add", "status", "push")]
    [InlineData("add", "commit", "fetch")]
    public void CompactCommandChain_DifferentGitSequence_IsRejected(string first, string second, string third)
    {
        var chain = MakeAndOrChain("&&", "&&",
            MakeSimple("git", first, "."), MakeSimple("git", second, "-m", "x"), MakeSimple("git", third));

        Assert.False(CompactCommandChain.TryClassify(chain, out _));
    }

    [Fact]
    public void CompactCommandChain_MissingRequiredAddOrCommitOperand_IsRejected()
    {
        var noAddOperand = MakeAndOrChain("&&", "&&",
            MakeSimple("git", "add"), MakeSimple("git", "commit", "-m", "x"), MakeSimple("git", "push"));
        var noCommitOperand = MakeAndOrChain("&&", "&&",
            MakeSimple("git", "add", "."), MakeSimple("git", "commit"), MakeSimple("git", "push"));

        Assert.False(CompactCommandChain.TryClassify(noAddOperand, out _));
        Assert.False(CompactCommandChain.TryClassify(noCommitOperand, out _));
    }

    // -----------------------------------------------------------------------
    // R16 lowering regressions: IFS in while-read, brace group pipe stdin,
    // BASH_REMATCH population.
    // -----------------------------------------------------------------------

    [Fact]
    public void Transpile_WhileReadWithIfsPrefix_SplitsOnIfs()
    {
        // REGRESSION. The while-read fast path hard-coded `-split '\s+'` and never
        // looked at the `IFS=` env prefix on the read command, so `while IFS=: read`
        // gave the whole line to the first variable.
        var result = PsEmitter.Transpile("while IFS=: read -r a b; do echo $a; done")!;

        Assert.Contains("[PsBash.Cmdlets.ReadFields]::Split($_, 2, $false, \":\")", result);
    }

    [Fact]
    public void Transpile_BraceGroupPipeTarget_ForwardsInput()
    {
        // REGRESSION. A brace group as a pipe target was emitted as `& { }` with no
        // stdin forwarding, so `read` inside the body saw no stdin. The fix drains
        // `$input` into the shared bash stdin queue the read builtin consumes.
        var result = PsEmitter.Transpile("echo hi | { read y; echo y=$y; }")!;

        Assert.Contains("$global:__BashStdIn", result);
        Assert.Contains("in $input", result);
    }

    [Fact]
    public void Transpile_RegexMatch_PopulatesBashRematch()
    {
        // REGRESSION. `=~` emitted `-match` but nothing copied `$Matches` into
        // `$global:BASH_REMATCH`, so `${BASH_REMATCH[1]}` indexed a null array.
        var result = PsEmitter.Transpile("[[ $s =~ (a)(b) ]]")!;

        Assert.Contains("::EreTest(", result);
        Assert.Contains("$global:BASH_REMATCH = $__psbash_ere.Groups", result);
    }

    [Fact]
    public void Transpile_PipeToNativeCommand_ConvertsObjectsToBashText()
    {
        // R21-2. A pipe target ps-bash does not map (a native/external program
        // such as xxd) receives the pipeline through PowerShell's native binder,
        // which FORMATS each object — a BashObject rendered as its property
        // table ("BashText NoTrai…"), so `printf 'a\n' | sed s/a/b/ | xxd -c 4`
        // saw a table, not "b\n". bash pipes bytes, so every upstream object must
        // be converted to its bash text first. This is the ONE shared rule for
        // cmdlet-output → native stdin: a real program gets the exact bytes (ConvertTo-BashNativeStdin), a
        // function or alias of that name the text — either way never the formatted object.
        var result = PsEmitter.Transpile("printf 'a\\n' | sed s/a/b/ | xxd -c 4")!;

        Assert.Contains("| ConvertTo-BashNativeStdin 'xxd' | Invoke-BashNative -PipedInput -- xxd '-c' 4", result);
    }

    [Fact]
    public void Transpile_FunctionBodyWithTrailingRedirect_AppliesRedirectInsideFunction()
    {
        // bash applies `f() { …; } >/dev/null` on every CALL, so the redirect belongs
        // inside the emitted function, and the statement after the definition survives.
        var result = PsEmitter.Transpile("f() { echo in; } >/dev/null; echo after")!;

        var fnStart = result.IndexOf("function f {", StringComparison.Ordinal);
        Assert.True(fnStart >= 0, result);
        var nullAt = result.IndexOf("$null", fnStart, StringComparison.Ordinal);
        var afterAt = result.IndexOf("after", StringComparison.Ordinal);
        Assert.True(nullAt > fnStart && nullAt < afterAt, result);
    }

    [Fact]
    public void Transpile_ExportWithStderrRedirect_KeepsAssignmentAndTail()
    {
        var result = PsEmitter.Transpile("export A=1 2>/dev/null; echo after")!;

        Assert.Contains("$env:A", result);
        Assert.Contains("after", result);
    }

    private static Command.Simple MakeSimple(params string[] words) =>
        new(words.Select(MakeWord).ToImmutableArray(), ImmutableArray<EnvPair>.Empty, ImmutableArray<Redirect>.Empty);

    private static Command.AndOrList MakeAndOrChain(string firstOp, string secondOp, params Command[] commands) =>
        new(commands.ToImmutableArray(), ImmutableArray.Create(firstOp, secondOp));

    private static CompoundWord MakeWord(string value) =>
        new(ImmutableArray.Create<WordPart>(new WordPart.Literal(value)));

    [Theory]
    [InlineData("\\echo hi")]
    [InlineData("echo a\\bc")]
    [InlineData("echo a\\ea")]
    public void Transpile_BackslashLetter_IsPlainLetterNotPowerShellEscape(string bash)
    {
        // `b `e `n... are PowerShell escapes (bell, ESC, LF); bash treats \b \e \n outside quotes as the bare letter.
        var result = PsEmitter.Transpile(bash)!;
        Assert.DoesNotMatch("`[a-zA-Z0-9]", result);
    }

    [Theory]
    [InlineData("readonly", "-pr")]
    [InlineData("readonly -p", "-pr")]
    [InlineData("export", "-px")]
    [InlineData("export -p", "-px")]
    public void Transpile_BareReadonlyOrExport_ListsThroughDeclare(string bash, string selector)
    {
        // Bare `readonly` / `export` list their variables as `declare -r` / `declare -x`; they are not external commands.
        var result = PsEmitter.Transpile(bash);
        Assert.Contains("Invoke-BashDeclare", result);
        Assert.Contains(selector, result);
    }

    // assign-extended "declare -p var": `export -p test_var{0..5}` ran a command named export, `local -p v{0..5}` one
    // named local, and `readonly -p v{0..1}` was dropped. A brace word of plain text is the names it expands to.
    [Theory]
    [InlineData("export -p a{0..1}", "export -p a0 a1")]
    [InlineData("export a{x,y}", "export ax ay")]
    [InlineData("readonly -p a{0..1}", "readonly -p a0 a1")]
    [InlineData("f() { local x=1 a0=2; local -p {x,a0}; }", "f() { local x=1 a0=2; local -p x a0; }")]
    [InlineData("f() { declare -p v{1,2}; }", "f() { declare -p v1 v2; }")]
    public void Transpile_DeclarationWithBraceNames_IsTheSpelledOutDeclaration(string braced, string spelled)
    {
        // A function carries its bash source as a <#bash:...#> comment, which differs; the code must not.
        static string Code(string bash) => System.Text.RegularExpressions.Regex.Replace(PsEmitter.Transpile(bash)!, "<#bash:[^#]*#>", "");
        Assert.Equal(Code(spelled), Code(braced));
    }

    [Fact]
    public void Transpile_DeclarationBraceWordWithAnExpansion_IsNotExpandedStatically()
        // `{$a,b}` holds an expansion: the item is text to expand at run time, not a name.
        => Assert.NotEqual(PsEmitter.Transpile("export -p '$a' b"), PsEmitter.Transpile("export -p {$a,b}"));

    [Fact]
    public void Transpile_LocalListingOfANonLocal_IsNotFound()
    {
        // bash: `local -p x y` in f prints f's local x; y (not a local of f) is "local: y: not found", status 1.
        var result = PsEmitter.Transpile("f() { local x=1; local -p x y; }")!;
        Assert.Contains("Invoke-BashDeclare '-p' x;", result);
        Assert.Contains(PsBuild.ShellDiagnosticLine("'local: y: not found'"), result);
        Assert.Contains(PsBuild.SetStatus(1), result);
    }

    [Fact]
    public void Transpile_LocalListingWithRedirect_RedirectsTheNotFoundLinesToo()
    {
        // `local -p x y 2>/dev/null`: the redirect covered only the declare call, and "y: not found" still printed.
        var result = PsEmitter.Transpile("f() { local x=1; local -p x y 2>/dev/null; }")!;
        Assert.Matches(@"& \{ Invoke-BashDeclare '-p' x; [^}]*not found[^}]*\} 2>\$null", result);
    }

    [Fact]
    public void Transpile_DeclarePrintWithSelectors_StaysAPrintForm()
    {
        // `declare -pr` selects read-only variables; it must not be read as `declare -r` of nothing.
        var result = PsEmitter.Transpile("declare -pa");
        Assert.Contains("Invoke-BashDeclare", result);
    }

    [Fact]
    public void Transpile_NonArithmeticSubscript_IsGuardedUnlessKnownAssoc()
    {
        // `a['2']=3` / `b[0+]=y`: only an associative array takes that subscript (as a key); the guard decides at run time,
        // and the assignments after it on the statement sit inside it (bash makes none of them on the error).
        var quoted = PsEmitter.Transpile("a['2']=3")!;
        Assert.Contains(PsBuild.BadArithSubscriptMessage, quoted);
        var chain = PsEmitter.Transpile("x=x b[0+]=y c=z")!;
        int guard = chain.IndexOf("IsAssocValue", StringComparison.Ordinal);
        Assert.True(guard > chain.IndexOf("$env:x", StringComparison.Ordinal));
        Assert.True(chain.IndexOf("$env:c", StringComparison.Ordinal) > guard);
        Assert.DoesNotContain(PsBuild.BadArithSubscriptMessage, PsEmitter.Transpile("a[1+2]=3; a[\"1\"]=2; a[$k]=1"));
        Assert.DoesNotContain(PsBuild.BadArithSubscriptMessage, PsEmitter.Transpile("declare -A m; m['k']=v"));
        Assert.DoesNotContain(PsBuild.BadArithSubscriptMessage, PsEmitter.Transpile("f() { declare -gA g; }; f; g['q']=1"));
    }

    [Fact]
    public void Transpile_SubscriptOnNamerefToElement_IsEmpty()
    {
        // `typeset -n r='a[@]'; ${r[0]}` emitted `$a[@]`, no PowerShell; bash reads nothing (and ${#r[@]} is 0).
        var ps = PsEmitter.Transpile("a=(X Y); typeset -n r='a[@]'; echo \"${r[0]}\" ${#r[@]}")!;
        Assert.DoesNotContain("$a[@]", ps);
        Assert.Contains("'0'", ps);
    }
}
