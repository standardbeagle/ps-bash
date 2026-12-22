using System.Management.Automation;
using PsBash.Core.Transpiler;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>Two shells in one process, as a program that hosts several sessions has them.</summary>
public sealed class TwoSessionsFixture : IDisposable
{
    public PowerShell A { get; } = PwshTestFixture.Create();
    public PowerShell B { get; } = PwshTestFixture.Create();
    public void Dispose() { Close(A); Close(B); }
    private static void Close(PowerShell ps) { ps.Runspace.Dispose(); ps.Dispose(); }
}

/// <summary>
/// A shell's folder is its session's own (<c>SessionDirectory</c>); the process has one current folder for all of them, and
/// it decides nothing. Oracle note (qa-rubric Directive 1): two bash shells are
/// two processes, so what each case must print or leave is what bash does in session A's folder alone.
/// <para>Every case runs in session A, standing in <c>a</c>, after session B moved the process to <c>b</c>, which holds the
/// same names. Both folders are the test's own temp folder; the names in them exist nowhere else.</para>
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public sealed class SessionDirectoryTests : IClassFixture<TwoSessionsFixture>, IDisposable
{
    private readonly PowerShell _one, _two;
    private readonly string _root, _a, _b;
    private readonly IDisposable _env = PsBash.Testing.ProcessEnv.PreserveAll();

    public SessionDirectoryTests(TwoSessionsFixture sessions)
    {
        (_one, _two) = (sessions.A, sessions.B);
        // The fixture runs the psm1 as a script body, so it cannot name itself for the job runspaces to import.
        BashJobRunspaces.WarmAhead(Path.Combine(AppContext.BaseDirectory, "PsBash.psm1"));
        _root = Path.Combine(Path.GetTempPath(), "psbash-two-" + Guid.NewGuid().ToString("N")[..8]);
        (_a, _b) = (Path.Combine(_root, "a"), Path.Combine(_root, "b"));
        foreach (var (dir, who) in new[] { (_a, "a"), (_b, "b") })
        {
            Directory.CreateDirectory(Path.Combine(dir, "zbuild", "zdeep"));
            Directory.CreateDirectory(Path.Combine(dir, "zempty"));
            File.WriteAllText(Path.Combine(dir, "zf"), $"from-{who}\n");
            File.WriteAllText(Path.Combine(dir, "zs.sh"), $"echo script-{who}\n");
            File.WriteAllText(Path.Combine(dir, "zbuild", "zf"), $"build-{who}\n");
        }
        File.WriteAllText(Path.Combine(_a, "zonly"), "1\n");
        Move(_one, _a);
        Move(_two, _b);
        Assert.Equal(_b, SameDirectory(Environment.CurrentDirectory, _b));   // the setup: the process is in the other session's
    }

    public void Dispose()
    {
        SharedPwshFixture.RestoreProcessWorkingDirectory(Path.GetTempPath());
        foreach (var ps in new[] { _one, _two })
        {
            ps.Commands.Clear();
            ps.AddScript("Clear-BashFd; Set-Location -LiteralPath $args[0]; $global:__PsBashCwd = $null").AddArgument(Path.GetTempPath()).Invoke();
        }
        _env.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static string SameDirectory(string actual, string expected)
        => PsBash.Core.PhysicalPath.Of(actual) == PsBash.Core.PhysicalPath.Of(expected) ? expected : actual;

    private static void Move(PowerShell ps, string dir) => Bash(ps, "cd '" + PsBash.Core.BashPath.ToShell(dir) + "'");

    private static string Bash(PowerShell ps, string bash)
    {
        ps.Commands.Clear();
        ps.Streams.ClearStreams();
        var output = BoundedPipeline.Invoke(ps, BashTranspiler.Transpile(bash)!, bash);
        return string.Concat(output.Select(o => (o?.Properties["BashText"]?.Value?.ToString() ?? o?.ToString() ?? "").TrimEnd('\n') + "\n"));
    }

    private string A(string bash) => Bash(_one, bash);
    private string Shell(string path) => PsBash.Core.BashPath.ToShell(path) + "\n";

    private static string Contents(string dir) => string.Join("\n", Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(p => Path.GetRelativePath(dir, p) + "=" + (File.Exists(p) ? Convert.ToHexString(File.ReadAllBytes(p)) : "dir")));

    [Fact]
    public void Cd_Relative_StartsFromThisSessionsFolder()
        => Assert.Equal(Shell(Path.Combine(_a, "zbuild")) + "build-a\n", A("cd zbuild; pwd; cat zf"));

    [Fact]
    public void Cd_Parent_StartsFromThisSessionsFolder() => Assert.Equal(Shell(_root), A("cd ..; pwd"));

    [Fact]
    public void Cd_Dash_ReturnsToThisSessionsFolder()
        => Assert.Equal(Shell(_a), A("cd zbuild; cd - > /dev/null; pwd"));

    [Fact]
    public void Cd_AFolderOnlyTheOtherSessionHas_Fails()
    {
        Directory.CreateDirectory(Path.Combine(_b, "zother"));
        Assert.Equal("1\n" + Shell(_a), A("cd zother 2>/dev/null; echo $?; pwd"));
    }

    [Fact]
    public void Cd_ThroughARelativeCdpath_StartsFromThisSessionsFolder()
        => Assert.Equal(Shell(Path.Combine(_a, "zbuild", "zdeep")), A("CDPATH=zbuild; cd zdeep >/dev/null; unset CDPATH; pwd"));

    [Fact]
    public void Pushd_And_Popd_StayInThisSessionsFolder()
        => Assert.Equal("build-a\n" + Shell(_a) + "from-a\n", A("pushd zbuild >/dev/null; cat zf; popd >/dev/null; pwd; cat zf"));

    [Fact]
    public void Pushd_AFolderOnlyThisSessionHas_Works()
    {
        Directory.CreateDirectory(Path.Combine(_a, "zmine"));
        Assert.Equal("0\n" + Shell(Path.Combine(_a, "zmine")), A("pushd zmine >/dev/null 2>&1; echo $?; pwd; popd >/dev/null"));
    }

    [Fact]
    public void Subshell_EndsInThisSessionsFolder_AndLeavesTheOthersAlone()
    {
        Assert.Equal(Shell(_a) + "x\n", A("( cd zbuild ); pwd; echo x > zo; cat zo"));
        Assert.True(File.Exists(Path.Combine(_a, "zo")));
        Assert.Equal(Shell(Path.Combine(_b, "zbuild")), Bash(_two, "cd zbuild; pwd"));
    }

    /// <summary>The hosting program moved the session (<c>Set-Location</c>); the process and the last <c>cd</c> are elsewhere.</summary>
    [Fact]
    public void AfterTheHostMovedTheSession_RelativeNamesStartThere()
    {
        _one.Commands.Clear();
        _one.AddScript("Set-Location -LiteralPath $args[0]").AddArgument(Path.Combine(_a, "zbuild")).Invoke();
        Assert.Equal(Shell(Path.Combine(_a, "zbuild", "zdeep")), A("echo x > zo; cd zdeep; pwd"));
        Assert.True(File.Exists(Path.Combine(_a, "zbuild", "zo")));
    }

    /// <summary>Each command changes something in this session's folder and nothing in the other's.</summary>
    [Theory]
    [InlineData("echo x > zo")]
    [InlineData("echo x > zf")]
    [InlineData("echo x >> zf")]
    [InlineData("echo x >| zf")]
    [InlineData("cat zmissing 2> zo")]
    [InlineData("{ echo x; cat zmissing; } &> zo")]
    [InlineData(": > zo")]
    [InlineData("n=zo; echo x > $n")]
    [InlineData("for i in 1 2; do echo $i; done > zo")]
    [InlineData("( echo x ) > zo")]
    [InlineData("exec 7> zo; echo x >&7; exec 7>&-")]
    [InlineData("echo x | tee zo > /dev/null")]
    [InlineData("echo x | tee -a zf > /dev/null")]
    [InlineData("printf '2\\n1\\n' | sort -o zo")]
    [InlineData("seq 3 | sed -n 'w zo'")]
    [InlineData("sed -i s/from/to/ zf")]
    [InlineData("seq 3 | awk '{ print > \"zo\" }'")]
    [InlineData("uniq zf zo")]
    [InlineData("shuf -o zo zf")]
    [InlineData("cp zf zo")]
    [InlineData("cp -r zbuild zo")]
    [InlineData("mv zf zo")]
    [InlineData("rm zf")]
    [InlineData("rm -r zbuild")]
    [InlineData("rmdir zempty")]
    [InlineData("mkdir -p zo/p")]
    [InlineData("touch zo")]
    [InlineData("ln zf zo")]
    [InlineData("gzip zf")]
    [InlineData("tar cf zo zf")]
    [InlineData("split -l 1 zf zp")]
    [InlineData("mktemp zo.XXXXXX > /dev/null")]
    [InlineData("find . -name zf -delete")]
    [InlineData("find . -name zf -fprint zo")]
    [InlineData("flock zo true")]
    [InlineData("bash -c 'echo x > zo'")]
    [InlineData("env -C zbuild tee zo < zf > /dev/null")]
    public void AWriteWithARelativeName_LandsInThisSessionsFolder(string bash)
    {
        string mine = Contents(_a), other = Contents(_b);
        A(bash);
        Assert.Equal(other, Contents(_b));
        Assert.NotEqual(mine, Contents(_a));
    }

    [Theory]
    [InlineData("cat zf", "from-a\n")]
    [InlineData("cat < zf", "from-a\n")]
    [InlineData("read x < zf; echo $x", "from-a\n")]
    [InlineData("while read x; do echo $x; done < zf", "from-a\n")]
    [InlineData("mapfile -t m < zf; echo ${m[0]}", "from-a\n")]
    [InlineData("echo $(< zf)", "from-a\n")]
    [InlineData("exec 7< zf; read -u 7 x; exec 7<&-; echo $x", "from-a\n")]
    [InlineData("cat zf | grep from | sort", "from-a\n")]
    [InlineData("grep -h from zf", "from-a\n")]
    [InlineData("head -n 1 zf", "from-a\n")]
    [InlineData("tail -n 1 zf", "from-a\n")]
    [InlineData("awk '{ print }' zf", "from-a\n")]
    [InlineData("sort zf", "from-a\n")]
    [InlineData(". ./zs.sh", "script-a\n")]
    [InlineData("bash zs.sh", "script-a\n")]
    [InlineData("echo zonl*", "zonly\n")]
    [InlineData("ls zonly", "zonly\n")]
    [InlineData("[ -e zonly ] && echo yes", "yes\n")]
    [InlineData("[[ -f zonly ]] && echo yes", "yes\n")]
    [InlineData("test -f zonly && echo yes", "yes\n")]
    [InlineData("find . -name zonly", "./zonly\n")]
    [InlineData("cat zbuild/zf", "build-a\n")]
    public void AReadWithARelativeName_ReadsThisSessionsFile(string bash, string expected) => Assert.Equal(expected, A(bash));

    /// <summary>The sessions take turns, statement by statement: neither ever sees the other's moves.</summary>
    [Fact]
    public void TwoSessionsTakingTurns_EachStaysInItsOwn()
    {
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(Shell(Path.Combine(_a, "zbuild")), A("cd zbuild; pwd"));
            Assert.Equal(Shell(Path.Combine(_b, "zbuild")), Bash(_two, "cd zbuild; pwd"));
            A($"echo a{i} >> zlog");
            Bash(_two, $"echo b{i} >> zlog");
            Assert.Equal(Shell(_a), A("cd ..; pwd"));
            Assert.Equal(Shell(_b), Bash(_two, "cd ..; pwd"));
        }
        Assert.Equal("a0\na1\na2\n", File.ReadAllText(Path.Combine(_a, "zbuild", "zlog")).ReplaceLineEndings("\n"));
        Assert.Equal("b0\nb1\nb2\n", File.ReadAllText(Path.Combine(_b, "zbuild", "zlog")).ReplaceLineEndings("\n"));
    }

    /// <summary>Both at once: each moves in and out of its folders while the other does, and writes by relative names.</summary>
    [Fact]
    public async Task TwoSessionsAtOnce_EachStaysInItsOwn()
    {
        const string Loop = "for i in 1 2 3 4 5 6 7 8 9 10; do cd zbuild; echo WHO >> zlog; ( cd zdeep; echo WHO >> zlog ); cd ..; pushd zempty >/dev/null; echo WHO >> zlog; popd >/dev/null; done; pwd";
        var a = Task.Run(() => A(Loop.Replace("WHO", "a")));
        var b = Task.Run(() => Bash(_two, Loop.Replace("WHO", "b")));
        Assert.Equal(Shell(_a), await a);
        Assert.Equal(Shell(_b), await b);
        foreach (var (dir, who) in new[] { (_a, "a"), (_b, "b") })
            foreach (var log in new[] { "zbuild/zlog", "zbuild/zdeep/zlog", "zempty/zlog" })
                Assert.Equal(Enumerable.Repeat(who, 10), File.ReadAllLines(Path.Combine(dir, log)));
    }

    // ---- descriptors: a table per session, shared with what the session starts ----

    /// <summary>The same number is a different file in each session, and closing it in one leaves the other's open.</summary>
    [Fact]
    public void Descriptors_EachSessionHasItsOwn()
    {
        A("exec 3> zo; echo one >&3");
        Bash(_two, "exec 3> zo; echo other >&3");
        A("echo two >&3");
        Bash(_two, "exec 3>&-");
        A("echo three >&3; exec 3>&-");
        Assert.Equal("one\ntwo\nthree\n", File.ReadAllText(Path.Combine(_a, "zo")).ReplaceLineEndings("\n"));
        Assert.Equal("other\n", File.ReadAllText(Path.Combine(_b, "zo")).ReplaceLineEndings("\n"));
        Assert.Equal("1\n", A("echo x 2>/dev/null >&3; echo $?"));
    }

    [Fact]
    public void Descriptors_AVariableTakesTheLowestFreeOfItsOwnSession()
    {
        Bash(_two, "exec {fd}> zo");
        Assert.Equal("10\n", A("exec {fd}> zo; echo $fd; exec {fd}>&-"));
    }

    [Theory]
    [InlineData("exec 3> zo; { echo in >&3; } & wait; echo out >&3; exec 3>&-")]
    [InlineData("exec 3> zo; bash -c 'echo in >&3'; echo out >&3; exec 3>&-")]
    [InlineData("exec 3> zo; ( echo in >&3 ); echo out >&3; exec 3>&-")]
    [InlineData("exec 3> zo; echo in | while read x; do echo $x >&3; done; echo out >&3; exec 3>&-")]
    public void Descriptors_WhatTheSessionStartsUsesTheSessionsOwn(string bash)
    {
        Bash(_two, "exec 3> zo");
        A(bash);
        Assert.Equal("in\nout\n", File.ReadAllText(Path.Combine(_a, "zo")).ReplaceLineEndings("\n"));
        Bash(_two, "exec 3>&-");   // Windows: a file open for writing cannot be read here
        Assert.Equal("", File.ReadAllText(Path.Combine(_b, "zo")));
    }

    [Fact]
    public void Descriptors_AreClosedWhenTheSessionEnds()
    {
        var file = Path.Combine(_a, "zo");
        using (var ps = PwshTestFixture.Create())
        {
            Move(ps, _a);
            Bash(ps, "exec 3> zo; echo x >&3");
            ps.Runspace.Dispose();
        }
        using var alone = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);   // refused while a writer holds it
        Assert.Equal(2, alone.Length);
    }

    /// <summary>
    /// One session, off Windows: PowerShell's location cannot enter a folder whose name holds a <c>\</c>, so <c>cd</c> moves
    /// without it. A redirect and a further <c>cd</c> go by the folder <c>cd</c> entered, also after a subshell, not by the stale location.
    /// </summary>
    [SkippableFact]
    public void Cd_IntoAFolderNamedWithABackslash_RedirectAndCdStartThere()
    {
        Skip.If(OperatingSystem.IsWindows(), "a backslash separates on Windows");
        var odd = Path.Combine(_a, "x\\y");
        Directory.CreateDirectory(Path.Combine(odd, "zin"));
        Assert.Equal(Path.Combine(odd, "zin") + "\n", A("cd 'x\\y'; echo x > zo; ( cd zin ); echo y > zp; cd zin; pwd"));
        Assert.True(File.Exists(Path.Combine(odd, "zo")));
        Assert.True(File.Exists(Path.Combine(odd, "zp")));
        Move(_one, _a);
        A("echo z > zq");
        Assert.True(File.Exists(Path.Combine(_a, "zq")));
    }
}
