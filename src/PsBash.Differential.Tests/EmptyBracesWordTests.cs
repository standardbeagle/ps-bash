using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// <c>{}</c> is ordinary word text. The lexer ended the word after it, so <c>{}.bak</c> and <c>{}/build</c> became two
/// arguments: <c>xargs -I{} rm -rf {}/build</c> removed the item and <c>/build</c>.
/// </summary>
public class EmptyBracesWordTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(30));

    [SkippableFact]
    public Task GluedText_IsOneArgument()
        => Eq("x=v; printf '<%s>' {}.bak {}/x {}{} {},a {}\"q r\" {}$x x{}y {} {}{a,b}; echo; for i in {}.a; do echo \"$i\"; done; "
            + "case {}.x in {}.x) echo m;; esac; y={}.z; echo \"$y\"");

    [SkippableFact]
    public Task XargsReplace_SuffixStaysWithTheItem()
        => Eq("cd \"$(mktemp -d)\" || exit 1; touch a; echo a | xargs -I{} cp {} {}.bak; "
            + "echo a | xargs -I{} echo rm -rf {}/build; ls");

    [SkippableFact]
    public Task FindExec_SuffixStaysWithTheFile()
        => Eq("cd \"$(mktemp -d)\" || exit 1; mkdir d; touch d/a; find d -type f -exec cp {} {}.bak \\;; "
            + "find d -maxdepth 0 -exec echo rm -rf {}/build \\;; ls d");
}
