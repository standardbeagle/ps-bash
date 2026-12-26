using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A program gets the arguments bash made, not what PowerShell makes of them. On Linux and macOS its native-command binder
/// expands <c>*</c>, <c>?</c>, <c>[ ]</c> and a leading <c>~</c> in arguments that arrive by splatting, so
/// <c>prog "$@"</c> with an argument <c>*</c> named every file of the directory, and <c>~</c> the home directory. Each case
/// prints the arguments, on lines of their own (PowerShell ends a program's unterminated output with a newline), in a fresh temp directory that holds files a pattern would match; none hands them to a command that
/// deletes or overwrites.
/// </summary>
public class ProgramArgumentsTests
{
    private const string Setup = "cd \"$(mktemp -d)\" || exit 1; : > f1; : > f2; : > '*'; P=/usr/bin/printf; set -- '*' '~' '~/x' 'f?' '[f]1' 'a b' '' -x:y -- '\\*'; ";

    private static Task Eq(string script)
    {
        Skip.If(OperatingSystem.IsWindows(), "no /usr/bin/printf");
        return AssertOracle.EqualAsync(Setup + script + "; echo", timeout: TimeSpan.FromSeconds(30), allowNonWindowsNames: true);
    }

    [SkippableFact]
    public Task Positionals_ReachAProgramUnchanged() => Eq("/usr/bin/printf '<%s>' \"$@\"; /usr/bin/printf '<%s>' -x:y -- \"$@\" end");

    [SkippableFact]
    public Task ArraysAndSplitValues_ReachAProgramUnchanged()
        => Eq("a=(\"$@\"); /usr/bin/printf '<%s>' \"${a[@]}\" \"${a[@]:1:2}\" x\"${a[@]}\"; v='* ~ f?'; set -f; /usr/bin/printf '<%s>' $v; set +f; t='~ x'; /usr/bin/printf '<%s>' $t");

    // Bash expands the pattern once: the file called `*` is one argument, not every file again.
    [SkippableFact]
    public Task ExpandedNames_AreNotExpandedAgain() => Eq("/usr/bin/printf '<%s>' * [*] '*'*; for i in *; do /usr/bin/printf '[%s]\\n' $((1))\"$i\" \"$i\"; done");

    [SkippableFact]
    public Task WordsBesideAnEmptyValue_ReachAProgramAsText()
        => Eq("e=; s='*'; /usr/bin/printf '<%s>\\n' ~\"$e\" \"$e\"~ ~'' \"$e\"~/x \"$e\"\"$s\" $((0))~ \"${e:-*}\" \"${w:=*}\" \"$w\" $e; r=s; /usr/bin/printf '<%s>\\n' \"${!r}\" \"${!r-d}\" $e");

    [SkippableFact]
    public Task ProgramNamedAtRunTime_GetsThemUnchanged()
        => Eq("$P '<%s>' \"$@\"; \"$P\" '<%s>' \"$@\"; q=\"$P <%s>\"; $q \"$@\"; $q '*' '~'; set -- $P '<%s>' \"$@\"; \"$@\"; \"$@\" '*'; $(echo $P) '<%s>' '*' \"$2\" '~'");

    [SkippableFact]
    public Task CommandsThatRunAProgram_PassThemUnchanged()
        => Eq("env $P '<%s>\\n' '*' \"$@\"; command $P '<%s>\\n' '*' \"$@\"; timeout 20 $P '<%s>\\n' '*' '~'; (exec $P '<%s>\\n' '*' \"$@\"); printf '%s\\n' '*' '~' | xargs /usr/bin/printf '<%s>\\n'; "
            + "find . -name '[*]' -exec /usr/bin/printf '<%s>\\n' {} '~' \\;; find . -name '[*]' -exec /usr/bin/printf '<%s>\\n' '*' {} +; { time /usr/bin/printf '<%s>\\n' '*' \"$@\"; } 2>/dev/null");

    [SkippableFact]
    public Task InputOutputAndStatus_StayTheCommands()
        => Eq("printf 'l1\\nl2' | /usr/bin/xargs /usr/bin/printf '<%s>' \"$@\"; x=$(/usr/bin/printf '<%s>\\n' \"$@\"); echo \"$x\"; /usr/bin/printf '<%s>\\n' \"$@\" | wc -l | tr -d ' '; "
            + "/usr/bin/env false \"$@\"; echo $?; /usr/bin/printf '<%s>' \"$@\" > out && cat out; /usr/bin/printf '<%s>' \"$@\" 2>&1; /usr/bin/printf '<%s>' \"$@\" & wait; "
            + "/usr/bin/printf '\\377%s\\n' '*' \"$1\" | od -An -tx1 | tr -d ' \\n'; e=(); /usr/bin/printf 'none%s' \"${e[@]}\"");

    [SkippableFact]
    public Task AFunction_GetsThemUnchanged() => Eq("f() { echo $#; /usr/bin/printf '<%s>' \"$@\"; }; f \"$@\"; g=f; $g \"$@\"; printf 'in' | f \"$1\"");

    [SkippableFact]
    public Task OperandsAfterACommandInAnArray_ReachItUnchanged()
        => Eq("v='~ *'; e=; set -f; set -- /usr/bin/printf '<%s>'; \"$@\" $v \"$v\" -x:y -- a{b,c} $((1+2)) $e \"$e\" ~\"$e\" $(echo '~'); c=(printf '<%s>' -a); \"${c[@]}\" $v -b 'c d'; /usr/bin/printf '<%s>' \"${c[@]}\" --% \"$v\"; /usr/bin/printf '<%s>' --% 'a  b'; \"$@\" --% 'a  b'; set --; \"$@\" /usr/bin/printf '<%s>' '~' ok");

    // A fallback that is defined only when the program is missing: the program runs.
    [SkippableFact]
    public Task FunctionThatIsNeverDefined_DoesNotHideTheProgram()
        => Eq("printf 'b a\\n' > '*'; set -- '*'; if false; then tsort() { echo f; }; fi; tsort \"$@\"; tsort() { echo $# \"$@\"; }; tsort \"$@\"; unset -f tsort; tsort \"$@\"");

    [SkippableFact]
    public Task PatternThatMatchesNothingUnderFailglob_StopsACommandInAnArray()
        => Eq("shopt -s failglob; set -- /usr/bin/printf 'ran %s\\n'\n{ \"$@\" nosuchfile*; } 2>/dev/null\n\"$@\" f*");

    [SkippableFact]
    public Task PreviousDirectoryThatHoldsAPattern_IsText()
        => Eq("OLDPWD=\"$PWD/f?\"; /usr/bin/printf '%s\\n' ~- | sed 's,.*/,,'");

    [SkippableFact]
    public Task TextBesideAProcessSubstitution_StaysText()
        => Eq("n() { case $1 in *'*') echo star;; *) echo none;; esac; }; n \"$(/usr/bin/printf '%s' <(echo x)'*')\"; /usr/bin/printf '%s\\n' \"$(cat <(echo y))\"");
}
