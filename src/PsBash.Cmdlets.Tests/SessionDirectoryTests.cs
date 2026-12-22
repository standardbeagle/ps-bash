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

    /// <summary>What makes a new file or folder by a relative name.</summary>
    public static TheoryData<string> Writes => new()
    {
        "echo x > zo",
        "cat zmissing 2> zo",
        "{ echo x; cat zmissing; } &> zo",
        ": > zo",
        "n=zo; echo x > $n",
        "for i in 1 2; do echo $i; done > zo",
        "( echo x ) > zo",
        "exec 7> zo; echo x >&7; exec 7>&-",
        "echo x | tee zo > /dev/null",
        "printf '2\\n1\\n' | sort -o zo",
        "seq 3 | sed -n 'w zo'",
        "seq 3 | awk '{ print > \"zo\" }'",
        "uniq zf zo",
        "shuf -o zo zf",
        "mkdir -p zo/p",
        "touch zo",
        "ln zf zo",
        "tar cf zo zf",
        "split -l 1 zf zp",
        "mktemp zo.XXXXXX > /dev/null",
        "find . -name zf -fprint zo",
        "flock zo true",
        "bash -c 'echo x > zo'",
        "env -C zbuild tee zo < zf > /dev/null",
    };

    /// <summary>
    /// What removes, renames, copies over or rewrites by a relative name: in the wrong folder it destroys, so the tests that
    /// run these carry <see cref="ChangesFiles"/> and run on a machine nobody works on.
    /// </summary>
    public static TheoryData<string> Changes => new()
    {
        "echo x > zf",
        "echo x >> zf",
        "echo x >| zf",
        "echo x | tee -a zf > /dev/null",
        "sed -i s/from/to/ zf",
        "cp zf zo",
        "cp -r zbuild zo",
        "mv zf zo",
        "rm zf",
        "rm -r zbuild",
        "rmdir zempty",
        "gzip zf",
        "find . -name zf -delete",
    };

    private const string ChangesFiles = "ChangesFiles";

    [Theory]
    [Trait("Category", ChangesFiles)]
    [MemberData(nameof(Changes))]
    public void AChangeWithARelativeName_LandsInThisSessionsFolder(string bash) => AWriteWithARelativeName_LandsInThisSessionsFolder(bash);

    /// <summary>Each command changes something in this session's folder and nothing in the other's.</summary>
    [Theory]
    [MemberData(nameof(Writes))]
    public void AWriteWithARelativeName_LandsInThisSessionsFolder(string bash)
    {
        string mine = Contents(_a), other = Contents(_b);
        A(bash);
        Assert.Equal(other, Contents(_b));
        Assert.NotEqual(mine, Contents(_a));
    }

    /// <summary>What reads by a relative name, and what it prints; <c>WHO</c> is the folder's own mark.</summary>
    public static TheoryData<string, string> Reads => new()
    {
        { "cat zf", "from-WHO\n" },
        { "cat < zf", "from-WHO\n" },
        { "read x < zf; echo $x", "from-WHO\n" },
        { "while read x; do echo $x; done < zf", "from-WHO\n" },
        { "mapfile -t m < zf; echo ${m[0]}", "from-WHO\n" },
        { "echo $(< zf)", "from-WHO\n" },
        { "exec 7< zf; read -u 7 x; exec 7<&-; echo $x", "from-WHO\n" },
        { "cat zf | grep from | sort", "from-WHO\n" },
        { "grep -h from zf", "from-WHO\n" },
        { "head -n 1 zf", "from-WHO\n" },
        { "tail -n 1 zf", "from-WHO\n" },
        { "awk '{ print }' zf", "from-WHO\n" },
        { "sort zf", "from-WHO\n" },
        { ". ./zs.sh", "script-WHO\n" },
        { "bash zs.sh", "script-WHO\n" },
        { "echo zonl*", "zonly\n" },
        { "ls zonly", "zonly\n" },
        { "[ -e zonly ] && echo yes", "yes\n" },
        { "[[ -f zonly ]] && echo yes", "yes\n" },
        { "test -f zonly && echo yes", "yes\n" },
        { "find . -name zonly", "./zonly\n" },
        { "cat zbuild/zf", "build-WHO\n" },
    };

    [Theory]
    [MemberData(nameof(Reads))]
    public void AReadWithARelativeName_ReadsThisSessionsFile(string bash, string expected)
        => Assert.Equal(expected.Replace("WHO", "a"), A(bash));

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

    // ---- one session, standing where PowerShell's location cannot follow ----

    /// <summary>
    /// <c>a/x\y</c>, entered from an empty folder: PowerShell's location stays there, so work that goes by it finds nothing
    /// and what it makes is seen. <paramref name="fromA"/>: entered from <c>a</c>, which holds the same names. <c>a/x/y</c> is
    /// what PowerShell's provider makes of the name and holds them too.
    /// </summary>
    private (string Odd, string Folded) EnterOdd(bool fromA = false)
    {
        Skip.If(OperatingSystem.IsWindows(), "a backslash separates on Windows");
        string odd = Path.Combine(_a, "x\\y"), folded = Path.Combine(_a, "x", "y");
        foreach (var (dir, who) in new[] { (odd, "odd"), (folded, "folded"), (_a, "a") })
        {
            Directory.CreateDirectory(Path.Combine(dir, "zbuild", "zdeep"));
            Directory.CreateDirectory(Path.Combine(dir, "zempty"));
            File.WriteAllText(Path.Combine(dir, "zf"), $"from-{who}\n");
            File.WriteAllText(Path.Combine(dir, "zs.sh"), $"echo script-{who}\n");
            File.WriteAllText(Path.Combine(dir, "zbuild", "zf"), $"build-{who}\n");
            var prog = Path.Combine(dir, "zprog");
            File.WriteAllText(prog, $"#!/bin/sh\necho prog-{who}\n");
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(prog, (UnixFileMode)0b111_101_101);
        }
        File.WriteAllText(Path.Combine(odd, "zonly"), "1\n");
        File.WriteAllText(Path.Combine(folded, "zonlyfolded"), "1\n");
        File.Move(Path.Combine(_a, "zonly"), Path.Combine(_a, "zonlya"));
        Directory.CreateDirectory(Path.Combine(_root, "left"));
        if (!fromA) Move(_one, Path.Combine(_root, "left"));
        A(fromA ? "cd 'x\\y'" : "cd '../a/x\\y'");
        return (odd, folded);
    }

    /// <summary>What the folders before hold, without the two folders the case is about.</summary>
    private string StaleContents()
        => Contents(Path.Combine(_root, "left")) + "|" + string.Join("\n", Contents(_a).Split('\n').Where(l => !l.StartsWith("x/", StringComparison.Ordinal) && !l.StartsWith("x\\y", StringComparison.Ordinal)));

    [SkippableTheory]
    [MemberData(nameof(Writes))]
    [InlineData("( echo x > zo )")]
    [InlineData("( cd zbuild; echo x > zo )")]
    [InlineData("{ echo x > zo; } & wait")]
    [InlineData("{ /bin/sh -c 'echo x > zo'; } & wait")]
    [InlineData("bash -c '( echo x > zo )'")]
    [InlineData("bash -c '/bin/sh -c \"echo x > zo\"'")]
    [InlineData("bash -c '{ echo x > zo; } & wait'")]
    [InlineData("/bin/sh -c 'echo x > zo'")]
    [InlineData("/bin/sh -c 'echo x > zo' 2>&1")]
    [InlineData("echo x | /bin/sh -c 'cat > zo'")]
    [InlineData("command /bin/sh -c 'echo x > zo'")]
    [InlineData("env Q=1 /bin/sh -c 'echo x > zo'")]
    [InlineData("time /bin/sh -c 'echo x > zo'")]
    [InlineData("timeout 20 /bin/sh -c 'echo x > zo'")]
    [InlineData("nohup /bin/sh -c 'echo x > zo' > /dev/null 2>&1")]
    [InlineData("echo zo | xargs /bin/touch")]
    [InlineData("echo zo | xargs touch")]
    [InlineData("seq 3 | awk '{ system(\"echo x > zo\") }'")]
    [InlineData("cd zbuild; cd ..; /bin/touch zo")]
    [InlineData("f() { echo x > zo; }; f")]
    [InlineData("n=$(echo x | tee zo)")]
    [InlineData("cat <(echo x | tee zo) > /dev/null")]
    public void InAFolderNamedWithABackslash_AWriteLandsThere(string bash) => LandsInOdd(bash, fromA: false);

    /// <summary>The folder before holds the same names, so a command that went by it would have found them.</summary>
    [SkippableTheory]
    [Trait("Category", ChangesFiles)]
    [MemberData(nameof(Changes))]
    [InlineData("{ cp zf zo; } & wait")]
    [InlineData("find . -maxdepth 1 -name zf -exec /bin/cp {} zo ';'")]
    [InlineData("find . -maxdepth 1 -name zf -execdir /bin/cp {} zo ';'")]
    [InlineData("install zf zo")]
    [InlineData("dd if=zf of=zo 2>/dev/null")]
    [InlineData("mkdir zo; tar cf zo/t zf; tar xf zo/t -C zo")]
    public void InAFolderNamedWithABackslash_AChangeLandsThere(string bash) => LandsInOdd(bash, fromA: true);

    private void LandsInOdd(string bash, bool fromA)
    {
        var (odd, folded) = EnterOdd(fromA);
        string mine = Contents(odd), stale = StaleContents(), other = Contents(folded);
        A(bash);
        Assert.Equal(stale, StaleContents());
        Assert.Equal(other, Contents(folded));
        Assert.NotEqual(mine, Contents(odd));
    }

    private const string Listing = "zbuild\nzempty\nzf\nzonly\nzprog\nzs.sh\n";

    [SkippableTheory]
    [MemberData(nameof(Reads))]
    [InlineData("ls", Listing)]
    [InlineData("( ls )", Listing)]
    [InlineData("{ ls; } & wait", Listing)]
    [InlineData("bash -c ls", Listing)]
    [InlineData("/bin/ls", Listing)]
    [InlineData("printf '%s\\n' *", Listing)]
    [InlineData("for f in zonl*; do echo $f; done", "zonly\n")]
    [InlineData("m=(zonl*); echo ${m[0]}", "zonly\n")]
    [InlineData("printf '%s\\n' zbuild/z*", "zbuild/zdeep\nzbuild/zf\n")]
    [InlineData("compgen -f zonl", "zonly\n")]
    [InlineData("compgen -G 'zonl*'", "zonly\n")]
    [InlineData("( cat zf )", "from-WHO\n")]
    [InlineData("( cd zbuild; cat zf ); cat zf", "build-WHO\nfrom-WHO\n")]
    [InlineData("{ cat zf; } & wait", "from-WHO\n")]
    [InlineData("{ echo zonl*; } & wait", "zonly\n")]
    [InlineData("{ /bin/cat zf; } & wait", "from-WHO\n")]
    [InlineData("bash -c 'cat zf'", "from-WHO\n")]
    [InlineData("bash -c 'echo zonl*'", "zonly\n")]
    [InlineData("bash -c '/bin/cat zf'", "from-WHO\n")]
    [InlineData("bash -c 'cd zbuild; cat zf'", "build-WHO\n")]
    [InlineData("cat <(cat zf)", "from-WHO\n")]
    [InlineData("cat <(/bin/cat zf)", "from-WHO\n")]
    [InlineData("/bin/cat zf", "from-WHO\n")]
    [InlineData("/bin/cat zf 2>&1", "from-WHO\n")]
    [InlineData("/bin/cat < zf", "from-WHO\n")]
    [InlineData("/bin/cat zf | cat", "from-WHO\n")]
    [InlineData("echo $(/bin/cat zf)", "from-WHO\n")]
    [InlineData("command /bin/cat zf", "from-WHO\n")]
    [InlineData("env Q=1 /bin/cat zf", "from-WHO\n")]
    [InlineData("env -C zbuild /bin/cat zf", "build-WHO\n")]
    [InlineData("env -C zbuild cat zf; cat zf; /bin/cat zf", "build-WHO\nfrom-WHO\nfrom-WHO\n")]
    [InlineData("echo zf | xargs cat", "from-WHO\n")]
    [InlineData("echo zf | xargs /bin/cat", "from-WHO\n")]
    [InlineData("find . -maxdepth 1 -name zf -exec cat {} ';'", "from-WHO\n")]
    [InlineData("./zprog", "prog-WHO\n")]
    [InlineData("( ./zprog )", "prog-WHO\n")]
    [InlineData("bash -c ./zprog", "prog-WHO\n")]
    [InlineData("{ ./zprog; } & wait", "prog-WHO\n")]
    [InlineData("command ./zprog", "prog-WHO\n")]
    [InlineData("env ./zprog", "prog-WHO\n")]
    [InlineData("{ cat zf; } | while read x; do echo $x; done", "from-WHO\n")]
    [InlineData("[ -s zonly ] && echo yes", "yes\n")]
    [InlineData("[ -x zprog ] && echo yes", "yes\n")]
    [InlineData("[ -d zempty ] && echo yes", "yes\n")]
    [InlineData("[ zf -ef zbuild/../zf ] && echo yes", "yes\n")]
    [InlineData("stat -c %n zonly", "zonly\n")]
    [InlineData("wc -l zonly", "1 zonly\n")]
    [InlineData("basename \"$(realpath zonly)\"", "zonly\n")]
    [InlineData("diff zf zf && echo same", "same\n")]
    [InlineData("gzip -c zf | gzip -dc", "from-WHO\n")]
    public void InAFolderNamedWithABackslash_AReadIsFromThere(string bash, string expected)
    {
        EnterOdd();
        Assert.Equal(expected.Replace("WHO", "odd"), A(bash));
    }

    /// <summary>The folder before holds the same names and one of its own: its content is not read, its own name not found.</summary>
    [SkippableTheory]
    [InlineData("cat zf; /bin/cat zf; bash -c 'cat zf'; ./zprog", "from-odd\nfrom-odd\nfrom-odd\nprog-odd\n")]
    [InlineData("{ cat zf; /bin/cat zf; } & wait; ( cat zf ); cat <(cat zf)", "from-odd\nfrom-odd\nfrom-odd\nfrom-odd\n")]
    [InlineData("[ -e zonlya ] || echo no", "no\n")]
    [InlineData("ls zonlya 2>/dev/null; cat zonlya 2>/dev/null; echo $?; echo zonl*", "1\nzonly\n")]
    public void InAFolderNamedWithABackslash_TheFolderBeforeIsNotRead(string bash, string expected)
    {
        EnterOdd(fromA: true);
        Assert.Equal(expected, A(bash));
    }

    /// <summary><c>pwd</c>, in every shell the session starts, is the folder <c>cd</c> entered.</summary>
    [SkippableTheory]
    [InlineData("pwd")]
    [InlineData("pwd -P")]
    [InlineData("( pwd )")]
    [InlineData("{ pwd; } & wait")]
    [InlineData("{ pwd -P; } & wait")]
    [InlineData("bash -c pwd")]
    [InlineData("bash -c 'pwd -P'")]
    [InlineData("bash -c 'echo $PWD'")]
    [InlineData("/bin/pwd")]
    [InlineData("realpath .")]
    [InlineData("readlink -f .")]
    [InlineData("dirs -l")]
    [InlineData("cat <(pwd)")]
    [InlineData("cd ..; cd - ")]
    [InlineData("cd ..; pushd 'x\\y' > /dev/null; pwd")]
    [InlineData("cd ..; Invoke-BashCd 'x\\y'; pwd")]
    [InlineData("Invoke-BashCd ..; Invoke-BashCd -; pwd")]
    public void InAFolderNamedWithABackslash_PwdNamesIt(string bash)
    {
        var (odd, _) = EnterOdd();
        Assert.Equal(PsBash.Core.PhysicalPath.Of(odd) + "\n", A(bash).Replace(odd, PsBash.Core.PhysicalPath.Of(odd)));
    }

    /// <summary>
    /// The directory stack is PowerShell's: it can hold the folder before, not this one. Going in is right and <c>popd</c>
    /// returns; to leave it on the stack is refused, since <c>popd</c> would return to the folder before.
    /// </summary>
    [SkippableFact]
    public void InAFolderNamedWithABackslash_PushdGoesIn_AndRefusesToKeepIt()
    {
        var (odd, _) = EnterOdd();
        A("cd ..");
        Assert.Equal("from-odd\nfrom-odd\n" + Shell(_a) + "from-a\nfrom-a\n",
            A("pushd 'x\\y' > /dev/null; cat zf; /bin/cat zf; popd > /dev/null; pwd; cat zf; /bin/cat zf"));
        Assert.Equal("1\n" + Shell(odd) + "from-odd\nfrom-odd\n",
            A("cd 'x\\y'; pushd zbuild 2>/dev/null; echo $?; pwd; cat zf; /bin/cat zf"));
        Assert.Equal("cannot be kept on the directory stack\n",
            A("pushd zbuild 2>&1 | grep -o 'cannot be kept on the directory stack'"));
    }

    /// <summary>Jobs and nested shells reuse a few runspaces: each stands where ITS launcher stood, not where the last one did.</summary>
    [SkippableFact]
    public void InAFolderNamedWithABackslash_WhatAPooledRunspaceRanBeforeDecidesNothing()
    {
        EnterOdd();
        string there = "", here = "";
        for (int i = 0; i < 4; i++)
        {
            there += A("{ pwd; cat zf; /bin/cat zf; } & wait; bash -c 'cat zf; /bin/cat zf'").Replace(Shell(Path.Combine(_a, "x\\y")), "pwd\n");
            A("cd ..");
            here += A("{ pwd; cat zf; /bin/cat zf; } & wait; bash -c 'cat zf; /bin/cat zf'").Replace(Shell(_a), "pwd\n");
            A("cd 'x\\y'");
        }
        Assert.Equal(string.Concat(Enumerable.Repeat("pwd\nfrom-odd\nfrom-odd\nfrom-odd\nfrom-odd\n", 4)), there);
        Assert.Equal(string.Concat(Enumerable.Repeat("pwd\nfrom-a\nfrom-a\nfrom-a\nfrom-a\n", 4)), here);
    }

    /// <summary>Leaving it: the location follows again, and everything goes by it as before.</summary>
    [SkippableFact]
    public void OutOfAFolderNamedWithABackslash_TheLocationDecidesAgain()
    {
        var (odd, _) = EnterOdd();
        Assert.Equal("from-a\nfrom-a\nfrom-a\n", A("cd ..; cat zf; /bin/cat zf; bash -c 'cat zf'"));
        A("( cd 'x\\y'; echo x > zo ); echo x > zp; /bin/touch zq");
        Assert.True(File.Exists(Path.Combine(odd, "zo")));
        Assert.True(File.Exists(Path.Combine(_a, "zp")));
        Assert.True(File.Exists(Path.Combine(_a, "zq")));
    }
}
