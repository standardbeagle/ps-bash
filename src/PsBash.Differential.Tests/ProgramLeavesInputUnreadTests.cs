using PsBash.Differential.Tests.Oracle;
using Xunit;

namespace PsBash.Differential.Tests;

/// <summary>
/// A program that ends without reading what is piped to it: everything it printed arrives, the stages after it end, and
/// its status is its own. REGRESSION: <c>echo x | $P '&lt;%s&gt;' "$@"</c> printed nothing, with status 0, whenever the
/// program was gone before its input was written: the stand-in that starts it held its output in a steppable pipeline,
/// and the request to stop the stages before it dropped that. The inputs here are larger than a pipe holds (108 KB), so
/// the program always leaves some of it; the argument <c>*</c>, which would match <c>f1</c>, makes ps-bash start
/// the program itself (ProgramArguments). Every other program was started by PowerShell and lost
/// its output the same way (<c>yes | prog</c>); ps-bash feeds those itself too (stdio-messaging.md section 6).
/// </summary>
public class ProgramLeavesInputUnreadTests
{
    private static Task Eq(string script)
    {
        Skip.If(OperatingSystem.IsWindows(), "no /usr/bin/printf");
        return AssertOracle.EqualAsync("cd \"$(mktemp -d)\" || exit 1; : > f1; set -- '*'; P=/usr/bin/printf; " + script, timeout: TimeSpan.FromSeconds(60));
    }

    // The program closes its stdin and prints later, so its output always comes after the write that failed.
    [SkippableTheory]
    [InlineData("seq 1 20000 | /bin/sh -c \"$S\" x \"$@\"")]
    [InlineData("c=/bin/sh; seq 1 20000 | $c -c \"$S\" x \"$@\"")]
    [InlineData("seq 1 20000 | cat | /bin/sh -c \"$S\" x \"$@\"; echo $?")]
    [InlineData("seq 1 20000 | /bin/sh -c \"$S\" x \"$@\" | sort | cat")]
    [InlineData("x=$(seq 1 20000 | /bin/sh -c \"$S\" x \"$@\"); echo \"[$x]\"")]
    [InlineData("{ seq 1 20000 | /bin/sh -c \"$S\" x; echo $?; } & wait")]
    [InlineData("{ seq 1 20000 | /bin/sh -c \"$S\" x | sort; } & wait")]
    public Task OutputAfterStdinIsClosed_Arrives(string script) => Eq("S='exec 0<&-; sleep 0.3; echo out; exit 3'; " + script);

    [SkippableTheory]
    [InlineData("seq 1 20000 | $P '<%s>\\n' \"$@\"")]
    [InlineData("seq 1 20000 | \"$P\" '<%s>\\n' \"$@\"")]
    [InlineData("seq 1 20000 | /usr/bin/printf '<%s>\\n' \"$@\"")]
    [InlineData("seq 1 20000 | cat | $P '<%s>\\n' \"$@\"")]
    [InlineData("for i in $(seq 1 25); do echo x | $P '<%s>\\n' \"$@\"; done")]
    public Task ItsOutputArrives(string script) => Eq(script);

    [SkippableTheory]
    [InlineData("seq 1 20000 | $P '<%s>\\n' \"$@\" b a | sort | cat")]
    [InlineData("seq 1 20000 | /usr/bin/printf '<%s>\\n' \"$@\" | wc -l | tr -d ' '")]
    [InlineData("x=$(seq 1 20000 | $P '<%s>' \"$@\"); echo \"[$x]\"")]
    [InlineData("seq 1 20000 | $P '<%s>\\n' \"$@\" > out; cat out")]
    [InlineData("seq 1 20000 | $P '<%s>\\n' \"$@\" | cat; echo \"${PIPESTATUS[*]:1}\"")]
    [InlineData("{ seq 1 20000 | $P '<%s>\\n' \"$@\"; } & wait")]
    [InlineData("{ seq 1 20000 | /usr/bin/printf '<%s>\\n' b a | sort; } & wait")]
    public Task WhatFollowsItEnds(string script) => Eq(script);

    [SkippableTheory]
    [InlineData("seq 1 20000 | /bin/sh -c 'echo out; exit 3' x \"$@\"; echo $?")]
    [InlineData("seq 1 20000 | cat | /bin/sh -c 'echo out; exit 3' x \"$@\"; echo $?")]
    [InlineData("seq 1 20000 | /bin/sh -c 'echo out; exit 3' x \"$@\" && echo yes || echo no")]
    [InlineData("{ seq 1 20000 | /bin/sh -c 'echo out; exit 3' x; echo $?; } & wait")]
    [InlineData("seq 1 20000 | /bin/sh -c 'echo out; echo err >&2; exit 3' x \"$@\" 2>&1; echo $?")]
    public Task ItsStatusIsItsOwn(string script) => Eq(script);

    // No argument that makes ps-bash start the program for another reason.
    [SkippableTheory]
    [InlineData("seq 1 20000 | ./early; echo $?")]
    [InlineData("seq 1 20000 | ./early > f; echo $?; cat f")]
    [InlineData("seq 1 20000 > big; ./early < big; echo $?")]
    [InlineData("seq 1 20000 > big; ./early < big > f; echo $?; cat f")]
    [InlineData("yes | ./early; echo $?")]
    [InlineData("yes | ./early | cat; echo ${PIPESTATUS[1]}")]
    [InlineData("e=./early; yes | $e; echo $?")]
    [InlineData("x=$(yes | ./early); echo \"$x $?\"")]
    [InlineData("for i in $(seq 1 25); do seq 1 20000 | ./early; done")]
    [InlineData("yes | /bin/sh -c 'read a; echo \"$a\"; exec 0<&-; sleep 0.3; echo last'; echo $?")]
    [InlineData("seq 1 20000 | ./early 2> e; cat e; { yes | ./early; echo $?; } 2>&1")]
    public Task AnyProgram_KeepsWhatItPrinted(string script) => Eq("printf '#!/bin/sh\\necho out-of-prog\\nexit 3\\n' > early; chmod +x early; set --; " + script);

    // It reads one line and leaves the rest: what it printed before and after that line arrives.
    [SkippableFact]
    public Task APartOfTheInputRead_AllItsOutputArrives()
        => Eq("seq 1 20000 | /bin/sh -c 'echo first; read l; echo \"$l\"; exec 0<&-; echo last' x \"$@\"; echo $?");

    // Windows: ps-bash starts a batch file itself. It never reads, and prints when the pipe has been full for a second.
    // ps-bash alone (no recorded answer): bash prints `out` and the file's status, as for any program.
    [SkippableTheory]
    [Trait("Platform", "Windows")]
    [InlineData("seq 1 20000 | ./t.cmd; echo \"end $?\"")]
    [InlineData("seq 1 20000 | ./t.cmd | cat; echo \"end ${PIPESTATUS[1]}\"")]
    [InlineData("{ seq 1 20000 | ./t.cmd; echo \"end $?\"; } & wait")]
    public async Task ABatchFile_KeepsItsOutputAndStatus(string script)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "a batch file is a Windows program");
        var r = await AssertOracle.RunPsBashOnlyAsync("cd \"$(mktemp -d)\" || exit 1; printf '@ping -n 2 127.0.0.1 > nul\\n@echo out\\n@exit /b 3\\n' > t.cmd; " + script, TimeSpan.FromSeconds(60));
        Assert.Equal("out\nend 3\n", r.Stdout.ReplaceLineEndings("\n"));
    }

    /// <summary>A program named at run time reads what bash writes to it, not lines of text with new ends.</summary>
    [SkippableTheory]
    [InlineData("cat f | $PY r.py")]
    [InlineData("$PY r.py < f")]
    [InlineData("$PY r.py < <(cat f)")]
    [InlineData("{ $PY r.py; } < <(cat f)")]
    [InlineData("cat f | { $PY r.py; }")]
    [InlineData("c=\"$PY r.py\"; cat f | $c")]
    [InlineData("c=\"$PY r.py\"; { $c; } < f")]
    [InlineData("printf a | $PY r.py")]
    [InlineData("printf 'a\\n' | \"$PY\" r.py")]
    [InlineData("set -- $PY r.py; printf a | \"$@\"")]
    [InlineData("set -- cat; printf 'b\\na\\n' | \"$@\"; set -- sort -r; printf 'a\\nb\\n' | \"$@\" | cat; set -- echo hi; echo x | \"$@\"")]
    [InlineData("g() { cat; }; set -- g; echo x | \"$@\"; set -- read v; echo x | \"$@\"; echo \"[$v]\"")]
    public Task AProgramNamedAtRunTime_ReadsExactBytes(string script)
        => AssertOracle.EqualAsync("cd \"$(mktemp -d)\" || exit 1; PY=$(command -v python3 || command -v python); printf 'import sys; print(sys.stdin.buffer.read())' > r.py; printf '\\357\\273\\277b x\\r\\na\\377' > f; " + script, timeout: TimeSpan.FromSeconds(60));
}
