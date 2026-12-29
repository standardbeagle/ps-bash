using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// bash expands a simple command's words before it applies the command's redirects: an error of a <c>$( )</c> in a word
/// goes where the shell's stderr goes, whatever <c>2&gt;</c> the command has, and <c>&gt; f</c> truncates f only after
/// <c>$(cat f)</c> read it. REGRESSION: an unquoted <c>$( )</c> (and any in <c>cd</c>, <c>eval</c>, <c>set</c>) ran
/// inside the redirect, so <c>echo $(ls nofile) 2&gt;/dev/null</c> lost the error of ls without a word.
/// </summary>
public class CommandSubRedirectOrderDifferentialTests
{
    // Writes an error of its own, then the words.
    private const string S = "s() { echo \"err-$1\" >&2; shift; echo \"$@\"; }; ";

    private static Task Eq(string script) =>
        AssertOracle.EqualAsync(S + script, timeout: TimeSpan.FromSeconds(30));

    [SkippableFact]
    public Task FailingCommand_ErrorIsShown() => Eq("echo $(ls nofile) 2>/dev/null; echo `ls nofile2` &>/dev/null");

    [SkippableFact]
    public Task MappedCommand_Unquoted()
        => Eq("echo $(s 1 a b) 2>/dev/null; echo x$(s 2 c)y 2>/dev/null; echo ${u:-$(s 3 d)} 2>/dev/null; printf '%s\\n' $(s 4 e f) 2>/dev/null");

    [SkippableFact]
    public Task MappedCommand_Quoted() => Eq("echo \"$(s 1 a b)\" 2>/dev/null; echo \"$(s 2 c)\" $(echo d) 2>/dev/null; echo \"$(echo e)\" $(s 3 f) 2>/dev/null");

    [SkippableFact]
    public Task CommandsOwnErrors_StayRedirected()
        => Eq("cat $(s 1 missing) 2>/dev/null; echo \"rc=$?\"; cat $(s 2 missing) 2>/dev/null || echo failed");

    [SkippableFact]
    public Task Function_Unquoted()
        => Eq("g() { v=$1; echo \"g $1\"; echo own >&2; return 3; }; g $(s 1 a) 2>/dev/null; echo \"rc=$? v=$v\"");

    [SkippableFact]
    public Task Program_Unquoted()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows: no /bin/echo, /bin/cat");
        return Eq("/bin/echo $(s 1 a b) 2>/dev/null; /bin/cat $(s 2 missing) 2>/dev/null; echo \"rc=$?\"");
    }

    [SkippableFact]
    public Task RunTimeName_Unquoted() => Eq("c=echo; $c $(s 1 a) 2>/dev/null; $(s 2 echo) b 2>/dev/null");

    [SkippableFact]
    public Task PipeStage_KeepsItsInput() => Eq("echo in | cat $(s 1 -) 2>/dev/null");

    [SkippableFact]
    public Task ProgramStage_KeepsItsInput()
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows: no /bin/cat");
        return Eq("echo in | /bin/cat $(s 1 -) 2>/dev/null");
    }

    [SkippableFact]
    public Task FirstStage_MergeTakesOnlyTheCommandsErrors() => Eq("echo $(s 1 a) 2>&1 | sed 's/^/P:/'; cat $(s 2 missing) 2>&1 | sed 's/^/P:/'");

    [SkippableFact]
    public Task StdoutToStderr() => Eq("echo $(s 1 a) >&2 2>/dev/null; echo $(s 2 b) 2>/dev/null >&2");

    [SkippableFact]
    public Task FileTargets()
        => Eq("echo $(s 1 a) 2>f; echo \"f=$(cat f)\"; echo $(s 2 b) >g 2>&1; cat g; echo $(cat g) c >g; cat g; echo $(cat g) d >g 2>&1; cat g");

    [SkippableFact]
    public Task RefusedTarget_WordsStillRan() => Eq("echo $(s 1 a) 2>/dev/null >nodir/x || echo refused");

    [SkippableFact]
    public Task Cd() => Eq("mkdir -p d; cd $(s 1 d) 2>/dev/null && echo in; cd \"$(s 2 nodir)\" 2>/dev/null; echo \"rc=$?\"");

    [SkippableFact]
    public Task Source()
        => Eq("echo 'echo src; echo own >&2; v=1; return 3' >s; . $(s 1 ./s) 2>/dev/null; echo \"rc=$? v=$v\"; source \"$(s 2 ./s)\" >f 2>&1; cat f");

    [SkippableFact]
    public Task Test() => Eq("test $(s 1 a) = a 2>/dev/null; echo \"rc=$?\"; test \"$(s 2 a)\" -gt 1 2>/dev/null; echo \"rc=$?\"");

    [SkippableFact]
    public Task Read_OwnErrorsStayRedirected() => Eq("read $(s 1 a-b) 2>/dev/null <<< word; echo \"rc=$?\"");

    [SkippableFact]
    public Task InputRedirectAndEnvPrefix() => Eq("echo in >i; cat $(s 1 -) <i 2>/dev/null; V=1 echo $(s 2 a) 2>/dev/null; echo $(s 3 b) 3>&1 1>&2 2>&3");

    [SkippableFact]
    public Task Eval()
        => Eq("eval \"$(s 1 'echo a; echo own >&2; v=1')\" 2>/dev/null; eval $(s 2 echo b) >f; cat f; echo \"v=$v\"; h() { eval \"$(s 3 'return 4')\" 2>/dev/null; echo no; }; h; echo \"rc=$?\"");

    [SkippableFact]
    public Task SetPositionals() => Eq("set -- $(s 1 a b) 2>/dev/null; echo \"$? $# $2\"");

    [SkippableFact]
    public Task StaticEval_RedirectCoversItsText()
        => Eq("eval 'echo $(s 1 a)' 2>/dev/null; echo old >f; eval 'echo $(cat f) x' >f; cat f");

    [SkippableFact]
    public Task StaticEval_RedirectCoversItsText_Quoted()
        => Eq("eval 'echo \"$(s 1 a)\"' 2>/dev/null; echo old >f; eval 'echo \"$(cat f)\" x' >f; cat f; echo in | eval 'cat' 2>/dev/null; eval 'cat' <f 2>/dev/null");

    [SkippableFact]
    public Task Source_WordsWithQuotesAndExpansions()
        => Eq("echo 'echo \"$# $1 $2 $3\"' >my-s.sh; f=my-s; . ./'my-s.sh' $(s 1 a b) 2>/dev/null; . ./\"$f\".sh \"$(s 2 c d)\" 2>/dev/null; . ./my\\-s.sh a\"b\"c 5 \"$(s 3 e)\" 2>/dev/null; for g in my-s.sh; do . ./$g \"$f $f\" $(s 4 h) 2>/dev/null; done; set -- p 'q r'; . ./my-s.sh \"$@\" \"$(s 5)\" 2>/dev/null");

    [SkippableFact]
    public Task Source_OwnErrorsStayRedirected()
        => Eq(". $(s 1 ./nofile) 2>/dev/null; echo \"rc=$?\"; . \"$(s 2 ./nofile)\" 2>/dev/null; echo \"rc=$?\"");

    [SkippableFact]
    public Task RefusedTarget_PositionalsStay()
        => Eq("echo 'echo no' >s; set -- p q; . $(s 1 ./s) c d 2>/dev/null >nodir/x; echo \"$? $1 $2\"; set -- $(s 2 e f) 2>/dev/null >nodir/x; echo \"$? $1 $2\"");

    [SkippableFact]
    public Task SetOptionsBeforePositionals() => Eq("set -u -- $(s 1 a b) 2>/dev/null; echo \"$? $# $2\"");

    [SkippableFact]
    public Task RefusedTarget_EvalDoesNotEndTheFunction()
        => Eq("w() { { false && return 0; } 2>/dev/null; echo 'echo hi'; }; h() { eval \"$(w)\" 2>/dev/null >nodir/x; echo on; }; h");

    [SkippableFact]
    public Task EnclosingRedirect_StillCovers() => Eq("{ echo $(s 1 a); } 2>/dev/null; ( echo $(s 2 b) ) 2>/dev/null; echo $(s 3 c 2>/dev/null) 2>/dev/null");
}
