using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A directory that exists but that the OS refuses to enter: the shell stays where it was, in every sense. REGRESSION:
/// <c>cd locked 2&gt;/dev/null</c> was status 0 with <c>pwd</c> in the new directory and relative names in the old one, so
/// a script wrote and removed files in the wrong place. The trailing <c>|| echo stayed</c> cases check the same in a list.
/// </summary>
[Trait("Platform", "Unix")]
public class RefusedDirectoryDifferentialTests
{
    private const string Setup = "d=\"$(mktemp -d)\"; cd \"$d\"; mkdir locked open; echo outer > f; chmod 000 locked; ";
    private const string Where = "; [ \"$PWD\" = \"$d\" ] && [ \"$(pwd)\" = \"$d\" ] && echo stayed; echo new > g; ls; cat f; chmod 755 locked";

    [SkippableTheory]
    [InlineData("cd locked 2>/dev/null; echo rc=$?")]
    [InlineData("cd locked 2>&1 | sed 's/.*: cd:/cd:/'; cd locked 2>/dev/null || echo failed")]
    [InlineData("cd open; cd ..; cd locked 2>/dev/null; echo \"rc=$? ${OLDPWD##*/}\"")]
    [InlineData("pushd locked >/dev/null 2>&1; echo rc=$?; dirs | wc -w")]
    [InlineData("pushd locked 2>&1 | sed 's/.*: pushd:/pushd:/'")]
    [InlineData("chmod 755 locked; cd locked; pushd .. >/dev/null; chmod 000 locked; popd >/dev/null 2>&1; echo rc=$?; dirs | wc -w")]
    [InlineData("env -C locked pwd; echo rc=$?")]
    public Task TheShellStays(string command)
    {
        Skip.If(OperatingSystem.IsWindows(), "no permission bits: WorkingDirectoryTests covers the Windows path limit");
        Skip.If(Environment.UserName == "root", "root may enter any directory");
        return AssertOracle.EqualAsync(Setup + command + Where);
    }
}
