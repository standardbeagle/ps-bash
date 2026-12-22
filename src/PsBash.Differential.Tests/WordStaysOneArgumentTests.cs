using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// One bash word is one argument, whatever its parts are. A word cut in two names files the script never wrote:
/// <c>{}</c> ended its word, so <c>xargs -I{} rm -rf {}/build</c> removed the item and <c>/build</c>; a no-break space did
/// the same in PowerShell; <c>"$d"é/x</c> read a variable called <c>dé</c> and became <c>/x</c>. Every file here lives in a
/// fresh temp directory and is named relative to it, and no case hands a joined word to a command that deletes or overwrites:
/// on a build with the fault that command would act on the wrong name. printf shows the arguments instead.
/// </summary>
public class WordStaysOneArgumentTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(30));

    [SkippableFact]
    public Task GluedText_IsOneArgument()
        => Eq("x=v; printf '<%s>' {}.bak {}/x {}{} {},a {}\"q r\" {}$x x{}y {} {}{a,b}; echo; for i in {}.a; do echo \"$i\"; done; "
            + "case {}.x in {}.x) echo m;; esac; y={}.z; echo \"$y\"");

    [SkippableFact]
    public Task XargsReplace_SuffixStaysWithTheItem()
        => Eq("cd \"$(mktemp -d)\" || exit 1; echo a | xargs -I{} printf '<%s>' cp {} {}.bak; "
            + "echo a | xargs -I{} printf '<%s>' rm -rf {}/build x/{} {}{}; echo; ls");

    [SkippableFact]
    public Task FindExec_SuffixStaysWithTheFile()
        => Eq("cd \"$(mktemp -d)\" || exit 1; mkdir d; touch d/a; find d -type f -exec printf '<%s>' cp {} {}.bak \\;; "
            + "find d -maxdepth 0 -exec printf '<%s>' rm -rf {}/build \\;; echo; ls d");

    [SkippableFact]
    public Task BracesBesideExpansions_StayOneArgument()
        => Eq("d=v; e=; printf '<%s>' {}\"$d\"/x \\{\\}\"$d\" }\"$d\"{ a{}$((1+1)) \"$d\"{} {}\"$e\" {}$(echo c)/y !{ !} !{}x !#x; echo");

    [SkippableFact]
    public Task BlankOnlyPowerShellKnows_IsText()
        => Eq("a=$'v\u00a0w'; printf '<%s>' a\u00a0b c\u3000d \u00a0x y\u2003 a\u00a0\"$a\" {}\u00a0{} {p\u00a0q,r} $'x\\vy'z; echo; f() { echo $#; }; f a\u00a0b c\n"
            + "cd \"$(mktemp -d)\" || exit 1; : > m; : > n; : > m\u00a0n; ls -d m\u00a0n; ls");

    [SkippableFact]
    public Task VariableBesideNonAsciiText_KeepsItsValue()
        => Eq("d=v; printf '<%s>' \"$d\"é/x \"$dé\" ${d}é \"${d}é\" $dé \"$d\"λ x\"$d\"ü.c; echo");

    [SkippableFact]
    public Task TildeThatNamesNobody_IsText()
        => Eq("unset OLDPWD; printf '<%s>' ~{}/x ~,x ~-/x ~}; echo; cd \"$(mktemp -d)\" || exit 1; : > '~f'; ls ~*");

    [SkippableFact]
    public Task ProcessSubstitution_StaysInItsWord()
        => Eq("n() { echo $#; }; n {<(: a,b)} {$(echo a,b)} {<(: a,b),c}; printf '<%s>' {$(echo {a,b} | wc -w),c}; echo; n --rcfile=<(:) a<(:)b <(:)x {}<(:) {<(:) *<(:) ~/<(:)");

    [SkippableFact]
    public Task HereDocDelimiterThatIsNoPlainName_EndsItsBody()
        => Eq("cat <<{}.end\necho m1 $((1+1))\n{}.end\ncat <<!\necho m2\n!\ncat <<{\necho m3\n{\ncat <<{a,b}\necho m4\n{a,b}\n"
            + "cat <<{}$LINENO\necho m5\n{}$LINENO\ncat << <(true)x\necho m6\n<(true)x\nprintf '[%s]' \"$(cat <<{}<(:)\necho m7\n{}<(:)\n)\" end; echo");

    // Only a `!` of its own negates; `!echo` names a command (not found, 127).
    [SkippableFact]
    public Task NameGluedToABang_IsTheCommandsName()
        => Eq("!echo no 2>/dev/null; echo $?; !\\\necho no 2>/dev/null; echo $?; !x={}/b echo no 2>/dev/null; echo $?; ! echo yes; echo $?; !\\\n echo yes; echo $?; !(echo yes); echo $?; "
            + "case a in a) !echo no 2>/dev/null;; esac; echo $?; [[ a != b ]] && echo ne; "
            + "set -- printf; \"$@\" '<%s>' a,b -x[abc; echo");

    [SkippableFact]
    public Task RedirectTargetThatStartsOddly_IsOneFile()
        => Eq("cd \"$(mktemp -d)\" || exit 1; echo a > !x; echo b >> {; echo c > {}.z; echo d &> }y; cat < !x; cat <<< !a{}; ls -A");

    [SkippableFact]
    public Task QuotedPartsInARow_KeepTheirText()
        => Eq("p='p q'; printf '<%s>' a\"q r\"\"$p\" a's''s' /\"$p\"\"$p\" -é$((1+2)) a$ $é/x -x[abc !x={}/b a\"$p\"\"\"é \"$p\"''é; echo; set -- [<(:)]; echo $#");

    // `\~` and `\*` name files called ~ and *; PowerShell expanded them for a program, so `sudo rm -r \~` named the home
    // directory.
    [SkippableFact]
    public Task EscapedTildeAndStar_ReachAProgramAsText()
        => EqUnix("cd \"$(mktemp -d)\" || exit 1; : > f1; : > f2; /usr/bin/printf '<%s>' \\~ \\~/x \\* \\f\\* \\?1 \\[f]1; echo");

    private static Task EqUnix(string script)
    {
        Skip.If(OperatingSystem.IsWindows(), "no /usr/bin/printf");
        return Eq(script);
    }
}
