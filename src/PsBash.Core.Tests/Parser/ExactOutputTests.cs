using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>
/// Which programs ps-bash starts itself so that their output is written byte for byte (stdio-messaging.md section 5). What ends
/// in the file is Differential.Tests/FileBytesTests; here is which commands take the detour.
/// </summary>
public class ExactOutputTests
{
    [Theory]
    [InlineData("prog a > f", "Invoke-BashNative -ExactOutput -- prog a | Invoke-BashRedirect")]
    [InlineData("prog \"$@\" > f", "Invoke-BashNative -ExactOutput -- prog @__bashsplat0")]
    [InlineData("prog | tee f", "Invoke-BashNative -ExactOutput -- prog | Invoke-BashTee")]
    [InlineData("prog | prog2", "Invoke-BashNative -ExactOutput -- prog | ConvertTo-BashNativeStdin 'prog2' | Invoke-BashNative -PipedInput -- prog2")]
    [InlineData("cat f | prog > g", "| Invoke-BashNative -ExactOutput -- prog | Invoke-BashRedirect")]
    [InlineData("{ echo a; prog; } > f", "Invoke-BashNative -ExactOutput -- prog")]
    [InlineData("for i in 1 2; do prog $i; done 2>> f", "Invoke-BashNative -ExactOutput -- prog")]
    [InlineData("\"$dir/prog\" > f", "Invoke-BashNative -ExactOutput -- ")]
    [InlineData("/tmp/prog > f", "Invoke-BashNative -ExactOutput -- ")]
    [InlineData("$cmd a > f", "Invoke-BashNative -ExactOutput -- (Resolve-BashCommand -Words ")]
    [InlineData("cat f | $cmd a > g", "Invoke-BashCat f | Invoke-BashNative -ExactOutput -Records -- (Resolve-BashCommand -Piped -Words ")]
    [InlineData("$cmd a < f > g", "| Invoke-BashNative -ExactOutput -Records -- (Resolve-BashCommand -Piped -Words ")]
    [InlineData("$cmd a >&7", "Invoke-BashNative -ExactOutput -- (Resolve-BashCommand -Words ")]
    [InlineData("{ $cmd a > f; } < in", "& (Resolve-BashCommand -Fed ")]
    [InlineData("\"$@\" > f", "Invoke-BashNative -ExactOutput -- (Resolve-BashCommand")]
    public void OutputWrittenAsBytes_IsTakenFromTheProgramByPsBash(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    /// <summary>ps-bash feeds a program its piped input (stdio-messaging.md section 6).</summary>
    [Theory]
    [InlineData("yes | prog -x", "| Invoke-BashNative -PipedInput -- prog '-x'")]
    [InlineData("yes | $cmd -x", "| Invoke-BashNative -PipedInput -Records -- (Resolve-BashCommand -Piped -Words ")]
    [InlineData("yes | \"$@\"", "| Invoke-BashNative -PipedInput -Records -- (Resolve-BashCommand -Piped $__dyn[0]")]
    [InlineData("prog < f", "| Invoke-BashNative -PipedInput -- prog")]
    [InlineData("yes | \"$dir/prog\"", "| Invoke-BashNative -PipedInput -- ")]
    public void PipedInput_IsFedToTheProgramByPsBash(string bash, string expected)
        => Assert.Contains(expected, PsEmitter.Transpile(bash));

    [Theory]
    [InlineData("prog")]
    [InlineData("prog > /dev/null")]
    [InlineData("prog 2>&1")]
    [InlineData("prog >&2")]
    [InlineData("prog | grep x")]
    [InlineData("x=$(prog)")]
    [InlineData("echo a > f")]
    [InlineData("Get-Thing > f")]
    [InlineData("f() { :; }; f > g")]
    public void AnyOtherCommand_RunsAsBefore(string bash)
        => Assert.DoesNotContain("-ExactOutput", PsEmitter.Transpile(bash));

    /// <summary>A byte-order mark goes to a program through <c>&lt;( )</c>; a command that reads text does not get it.</summary>
    [Theory]
    [InlineData("grep x < <(cat f)", true)]
    [InlineData("while read -r l; do echo $l; done < <(cat f)", true)]
    [InlineData("while read -r l; do echo $l; done < <(cat f) > g", true)]
    [InlineData("prog < <(cat f)", false)]
    [InlineData("$cmd < <(cat f)", false)]
    [InlineData("cat < <(cat f)", false)]
    [InlineData("prog <(cat f)", false)]
    [InlineData("{ prog; } < <(cat f)", false)]
    public void AProcessSubstitution_IsReadAsTextOnlyByWhatReadsText(string bash, bool asText)
        => Assert.Equal(asText, PsEmitter.Transpile(bash)!.Contains("Invoke-ProcessSub -AsText", StringComparison.Ordinal));
}
