using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A reader that has enough (<c>head -1</c>, <c>grep -q</c>, <c>sed 1q</c>) stops the commands before it by an exception
/// out of their WriteObject. xargs and less caught it as an error of their own: they printed "The pipeline has been
/// stopped", and the REST OF THE SCRIPT was dropped with status 0. xargs' own stderr differs (GNU names SIGPIPE when the
/// child died of it, a race in bash), so it is silenced; what must match is that the script goes on.
/// </summary>
public class SwallowedPipelineStopTests
{
    private static Task Eq(string script) => AssertOracle.EqualAsync(script, timeout: TimeSpan.FromSeconds(30));

    [SkippableFact]
    public Task XargsStoppedByItsReader_ScriptGoesOn()
        => Eq("printf '1\\n2\\n3\\n' | xargs -n1 echo 2>/dev/null | head -1; echo \"a $?\"\n"
            + "printf '1\\n2\\n3\\n' | xargs -I{} echo 'n {}' 2>/dev/null | sed 1q; echo \"b $?\"\n"
            + "printf '1\\n2\\n3\\n' | xargs -n1 echo 2>/dev/null | grep -q 1 && echo found; echo c\n"
            + "x=$(printf '1\\n2\\n3\\n' | xargs -n1 echo 2>/dev/null | head -1); echo \"[$x]\"");

    [SkippableFact]
    public Task XargsOneRunOfManyLines_ScriptGoesOn()
        => Eq("cd \"$(mktemp -d)\" || exit 1; printf 'a\\nb\\nc\\n' > f; printf 'f\\nf\\n' | xargs cat | head -1; echo after");

    [SkippableFact]
    public Task LessStoppedByItsReader_ScriptGoesOn()
        => Eq("cd \"$(mktemp -d)\" || exit 1; printf 'a\\nb\\nc\\n' > f; less f | head -1; echo after");
}
