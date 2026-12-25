using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A link is removed as a link. When that fails (its folder takes no changes), the failure is the end of it: REGRESSION:
/// <c>rm -r link</c> then went on with the forced removal meant for a folder and emptied the folder the link points to.
/// Everything here lies in the test's own temp folder.
/// </summary>
public class LinkRemovalTests
{
    private const string Setup = "cd \"$(mktemp -d)\" || exit 1; mkdir -p out/sub p; echo keep > out/m; echo in > out/sub/n; ln -s ../out p/link; chmod a-w p; ";
    private const string Left = "; echo $?; cat out/m out/sub/n; ls p; chmod u+w p; rm -rf p/link; echo $?; ls -A p; cat out/m out/sub/n";

    [SkippableTheory]
    [InlineData("rm -rf p/link")]
    [InlineData("rm -r p/link")]
    [InlineData("rm -rfv p/link")]
    [InlineData("rm -rf p")]
    [InlineData("find p/link -delete")]
    [InlineData("rm -rf p/link p/link")]
    public Task ALinkThatCannotBeRemoved_LeavesItsTargetAlone(string command)
    {
        Skip.If(OperatingSystem.IsWindows(), "Windows: the folder's mode does not stop a removal there");
        return AssertOracle.EqualAsync(Setup + command + " 2>/dev/null" + Left, timeout: TimeSpan.FromSeconds(30));
    }
}
