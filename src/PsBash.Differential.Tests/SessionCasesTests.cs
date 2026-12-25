using PsBash.Differential.Tests.Oracle;
using PsBash.Testing;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>The shared table (<see cref="SessionCase"/>) in bash, which its answers were recorded with, and in ps-bash as a
/// program: each session is a shell process of its own.</summary>
public class SessionCasesTests
{
    public static IEnumerable<object[]> Names() => SessionCase.Names();

    private static async Task Check(string name, Func<string, Task<OracleResult>> shell)
    {
        var row = SessionCase.Named(name);
        foreach (var session in row.Steps.Select(s => s.In).Distinct())
        {
            var expected = string.Concat(row.Steps.Where(s => s.In == session).Select(s => s.Prints + SessionCase.Mark + "\n"));
            var result = await shell(row.ProgramFor(session));
            Assert.Equal(expected, result.Stdout.ReplaceLineEndings("\n"));
        }
    }

    [SkippableTheory]
    [MemberData(nameof(Names))]
    public async Task Bash_PrintsTheRecordedAnswer(string name)
    {
        Skip.If(OracleCassette.CurrentMode == OracleRunMode.Replay, "oracle: live-only case (replay mode starts no bash)");
        var host = BashLocator.Find();
        Skip.IfNot(host.IsAvailable, "bash is not installed");
        var limit = BashOracleFixture.DefaultTimeout;
        var version = await BashOracleFixture.RunOnePsiAsync(BashLocator.BuildPsi(host, "echo ${BASH_VERSINFO[0]}")!, limit);
        Skip.If(int.TryParse(version.Stdout.Trim(), out int major) && major < 5, "macOS/POSIX: the table was recorded with bash 5");
        await Check(name, script => BashOracleFixture.RunOnePsiAsync(BashLocator.BuildPsi(host, script)!, limit));
    }

    [SkippableTheory]
    [MemberData(nameof(Names))]
    public Task PsBashAlone_PrintsBashsAnswer(string name) => Check(name, script => AssertOracle.RunPsBashOnlyAsync(script));
}
