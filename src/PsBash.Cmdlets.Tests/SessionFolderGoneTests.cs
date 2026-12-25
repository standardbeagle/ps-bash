using System.Management.Automation;
using PsBash.Core.Transpiler;
using Xunit;
using static PsBash.Cmdlets.Tests.SessionDirectoryTests;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// The folder a session stands in disappears. The session stays there: a relative name fails, and neither the end of a
/// subshell or of a child that ran elsewhere nor what the session starts may put it in another folder without a word.
/// Oracle note (qa-rubric Directive 1): bash fails each of these with ENOENT; a real bash follows a RENAMED folder, a
/// session does not (docs/specs/intentional-differences.md), so what both ways must have in common is what is tested.
/// <para>Session A stands in the empty folder <c>x</c>. Session B has moved the process to <c>b</c>, which holds
/// <c>zf</c>. That second session is needed on Windows: a folder that is some process's current folder can be neither
/// renamed nor removed there, so with one session the cases where the shell itself stands in <c>x</c> could not happen.
/// In a program that hosts several sessions they do.</para>
/// </summary>
[Collection(ProcessWorkingDirectoryCollection.Name)]
public sealed class SessionFolderGoneTests : IClassFixture<TwoSessionsFixture>, IDisposable
{
    private readonly PowerShell _one, _two;
    private readonly string _root, _x, _b;
    private readonly string _new = "zo" + Guid.NewGuid().ToString("N")[..8];   // one landing in the temp folder is this test's
    private readonly PsBash.Testing.ProcessEnv _env = PsBash.Testing.ProcessEnv.PreserveAll();

    public SessionFolderGoneTests(TwoSessionsFixture sessions)
    {
        (_one, _two) = (sessions.A, sessions.B);
        BashJobRunspaces.WarmAhead(Path.Combine(AppContext.BaseDirectory, "PsBash.psm1"));
        _root = Path.Combine(Path.GetTempPath(), "psbash-gone-" + Guid.NewGuid().ToString("N")[..8]);
        (_x, _b) = (Path.Combine(_root, "x"), Path.Combine(_root, "b"));
        Directory.CreateDirectory(_x);
        Directory.CreateDirectory(_b);
        File.WriteAllText(Path.Combine(_b, "zf"), "from-b\n");
        File.WriteAllText(Path.Combine(_root, "zf"), "from-root\n");
        Move(_one, _x);
        Move(_two, _root);
        Move(_two, _b);
    }

    public void Dispose()
    {
        SharedPwshFixture.RestoreProcessWorkingDirectory(Path.GetTempPath());
        foreach (var ps in new[] { _one, _two })
            PowerShellRuns(ps, "Clear-BashFd; Invoke-BashDirs -C; Set-Location -LiteralPath $args[0]; $global:__PsBashCwd = $null; "
                + "Remove-Item alias:GoneNow, function:GoneNow, function:MakeItGone -ErrorAction Ignore", Path.GetTempPath());
        _env.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    public enum How { Rename, Delete }

    /// <summary>
    /// <c>GoneNow</c> in the session: <c>x</c> disappears, by its full path. A delete is not recursive, so it can only
    /// remove the empty folders this class made (<c>x</c>, <c>x/y</c>). An alias too: <c>env</c> and
    /// <c>find -execdir</c> run no functions. The path is written into the function.
    /// </summary>
    private void Arm(How how)
    {
        string x = "'" + _x.Replace("'", "''") + "'";
        string body = how == How.Rename ? $"[IO.Directory]::Move({x}, {x} + '-gone')"
            : $"if ([IO.Directory]::Exists({x} + '/y')) {{ [IO.Directory]::Delete({x} + '/y', $false) }}; [IO.Directory]::Delete({x}, $false)";
        PowerShellRuns(_one, $"function global:MakeItGone {{ {body} }}; function global:GoneNow {{ {body} }}; "
            + "Set-Alias -Name GoneNow -Value MakeItGone -Scope Global");
    }

    /// <summary>What <paramref name="bash"/> wrote to stdout and stderr, whether or not it ends in an error PowerShell throws.</summary>
    private string Run(string bash)
    {
        bash = bash.Replace("zo", _new).Replace("'B'", $"'{PsBash.Core.BashPath.ToShell(_b)}'");
        string thrown = "";
        string output = "";
        try { output = Bash(_one, bash); }
        catch (RuntimeException ex) { thrown = ex.Message; }
        return output + string.Concat(_one.Streams.Error.Select(e => (e.Exception?.Message ?? e.ToString()) + "\n")) + thrown;
    }

    // Everything in the test's root but x and x/y themselves, renamed or not. A file in them counts.
    private string Others() => string.Join("\n", Contents(_root).Split('\n').Where(l => !(l.StartsWith('x') && l.EndsWith("=dir"))));

    /// <summary>The state every case ends in: nothing landed anywhere, and PowerShell's own error text did not get out.</summary>
    private string RunNothingLands(string bash, How how)
    {
        Arm(how);
        string before = Others();
        string said = Run(bash);
        Assert.False(Directory.Exists(_x), said);                  // the setup: it did disappear
        Assert.Equal(before, Others());
        Assert.False(Path.Exists(Path.Combine(Path.GetTempPath(), _new)), "written to the temp folder: " + said);
        return said;
    }

    private static TheoryData<string, How> BothWays(params string[] cases)
    {
        var data = new TheoryData<string, How>();
        foreach (var c in cases)
        {
            data.Add(c, How.Rename);
            data.Add(c, How.Delete);
        }
        return data;
    }

    /// <summary>A new file by a relative name, after each way the session came to stand in a folder that is gone.</summary>
    public static TheoryData<string, How> Writes => BothWays(
        // The end of a subshell whose body removed the parent's folder.
        "( cd 'B'; GoneNow ); echo x > zo",
        "( cd 'B'; GoneNow ); touch zo",
        "( cd 'B'; GoneNow ); /bin/sh -c 'echo x > zo'",
        "( cd 'B'; GoneNow ); bash -c 'echo x > zo'",
        "( cd 'B'; GoneNow ); ( echo x > zo )",
        "( cd 'B'; GoneNow ); ( /bin/sh -c 'echo x > zo' )",
        "( cd 'B'; GoneNow ); command /bin/sh -c 'echo x > zo'",
        "( cd 'B'; GoneNow ); echo x | tee zo",
        "( cd 'B'; ( cd ..; GoneNow ) ); echo x > zo",
        "( pushd 'B' > /dev/null; GoneNow ); echo x > zo",
        "( Set-Location 'B'; GoneNow ); echo x > zo",
        "v=$(cd 'B'; GoneNow); echo x > zo",
        "{ cd 'B'; GoneNow; } | cat; echo x > zo",
        // The end of a child that ran elsewhere.
        "env -C 'B' GoneNow; echo x > zo",
        "env -C 'B' GoneNow; /bin/sh -c 'echo x > zo'",
        "env -C 'B' GoneNow; bash -c 'echo x > zo'",
        "find 'B' -name zf -execdir GoneNow \\; ; echo x > zo",
        // The session stands in it when it goes.
        "GoneNow; echo x > zo",
        "GoneNow; touch zo",
        "GoneNow; /bin/sh -c 'echo x > zo'",
        "GoneNow; bash -c 'echo x > zo'",
        "GoneNow; ( echo x > zo )",
        "GoneNow; ( cd 'B'; true ); echo x > zo",
        "GoneNow; env -C 'B' true; echo x > zo",
        "GoneNow; dirs -c; echo x > zo",
        "GoneNow; echo x | { read l; echo $l > zo; }");

    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [MemberData(nameof(Writes))]
    public void ANewFileByARelativeName_FailsAndLandsNowhere(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows() && bash.Contains("/bin/"), "no /bin/sh on Windows");
        var said = RunNothingLands(bash + "; echo \"rc=$?\"", how);
        Assert.DoesNotContain("rc=0", said);
        Assert.DoesNotMatch(@"^rc=\d+\n$", said);                  // it says why
        Assert.DoesNotContain("Exception calling", said);
    }

    /// <summary>The same in a background job, whose failure only <c>wait</c> with its number reports.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("( cd 'B'; GoneNow ); { echo x > zo; } & wait $!", How.Rename)]
    [InlineData("( cd 'B'; GoneNow ); { echo x > zo; } & wait $!", How.Delete)]
    [InlineData("env -C 'B' GoneNow; { echo x > zo; } & wait $!", How.Rename)]
    [InlineData("env -C 'B' GoneNow; { echo x > zo; } & wait $!", How.Delete)]
    [InlineData("GoneNow; { echo x > zo; } & wait $!", How.Rename)]
    [InlineData("GoneNow; { echo x > zo; } & wait $!", How.Delete)]
    public void InAJob_ANewFileByARelativeName_FailsAndLandsNowhere(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        var said = RunNothingLands(bash + "; echo \"rc=$?\"", how);
        Assert.DoesNotContain("rc=0", said);
        Assert.Contains(_new + ": No such file or directory", said);   // it says why
        Assert.DoesNotContain("Cannot find path", said);
    }

    /// <summary>
    /// The job is what makes the folder disappear. By full names, not with <c>GoneNow</c>: without the ps-bash host, as here,
    /// a job runs in this process and has none of the session's functions.
    /// </summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData(How.Rename)]
    [InlineData(How.Delete)]
    public void AfterAJobMadeItGone_ANewFileByARelativeName_FailsAndLandsNowhere(How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        string x = PsBash.Core.BashPath.ToShell(_x);
        string gone = how == How.Rename ? $"mv '{x}' '{x}-gone'" : $"rmdir '{x}/y' '{x}'";
        var said = RunNothingLands($"( cd 'B'; {gone} ) & wait; echo x > zo; echo \"rc=$?\"", how);
        Assert.DoesNotContain("rc=0", said);
        Assert.Contains(_new + ": No such file or directory", said);
        Assert.DoesNotContain("Cannot find path", said);
    }

    /// <summary>A plain <c>wait</c> succeeds, so the job's own message is all there is.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("GoneNow", How.Rename)]
    [InlineData("GoneNow", How.Delete)]
    [InlineData("( cd 'B'; GoneNow )", How.Rename)]
    [InlineData("( cd 'B'; GoneNow )", How.Delete)]
    [InlineData("env -C 'B' GoneNow", How.Rename)]
    [InlineData("env -C 'B' GoneNow", How.Delete)]
    public void InAJob_AFailedWriteSaysWhy(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        var said = RunNothingLands(bash + "; { echo x > zo; } & wait", how);
        Assert.Contains(_new + ": No such file or directory", said);
        Assert.DoesNotContain("Cannot find path", said);
    }

    /// <summary>The same where nothing disappears, everywhere: a folder that never was.</summary>
    [Fact]
    public void InAJob_AFailedWriteSaysWhy_WhereNothingDisappears()
        => Assert.Contains("nodir/" + _new + ": No such file or directory", Run("{ echo x > nodir/zo; } & wait"));

    public static TheoryData<string, How> Reads => BothWays(
        "( cd 'B'; GoneNow ); cat zf",
        "( cd 'B'; GoneNow ); /bin/cat zf",
        "( cd 'B'; GoneNow ); echo z*",
        "( cd 'B'; GoneNow ); ls",
        "( cd 'B'; GoneNow ); bash -c 'cat zf'",
        "( cd 'B'; GoneNow ); { cat zf; } & wait",
        "env -C 'B' GoneNow; cat zf",
        "find 'B' -name zf -execdir GoneNow \\; ; cat zf",
        "GoneNow; cat zf",
        "GoneNow; bash -c 'cat zf'",
        "GoneNow; { cat zf; } & wait",
        "GoneNow; cat <(cat zf)",
        "GoneNow; /bin/cat zf",
        "GoneNow; /bin/cat zf | cat",
        "GoneNow; findstr.exe from- zf",
        "GoneNow; echo z*");

    /// <summary>No folder's names or contents, the one the child was in and the process's among them.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [MemberData(nameof(Reads))]
    public void AReadByARelativeName_FindsNoOtherFolder(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows() && bash.Contains("/bin/"), "no /bin/cat on Windows");
        Skip.If(!OperatingSystem.IsWindows() && bash.Contains("findstr"), "a program of Windows");
        var said = RunNothingLands(bash, how);
        Assert.DoesNotContain("from-", said);
        if (bash.EndsWith("echo z*", StringComparison.Ordinal)) Assert.Equal("z*\n", said);
        if (bash.EndsWith("ls", StringComparison.Ordinal)) Assert.DoesNotContain("zf", said);
    }

    /// <summary><c>pwd</c> still names the folder, and <c>cd ..</c> starts from it, as bash's logical folder does.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("( cd 'B'; GoneNow )", How.Rename)]
    [InlineData("( cd 'B'; GoneNow )", How.Delete)]
    [InlineData("env -C 'B' GoneNow", How.Rename)]
    [InlineData("env -C 'B' GoneNow", How.Delete)]
    [InlineData("GoneNow", How.Rename)]
    [InlineData("GoneNow", How.Delete)]
    [InlineData("GoneNow; ( cd 'B'; true )", How.Rename)]
    [InlineData("GoneNow; ( cd 'B'; true )", How.Delete)]
    [InlineData("GoneNow; dirs -c", How.Rename)]
    [InlineData("GoneNow; dirs -c", How.Delete)]
    [InlineData("cd ..; pushd x > /dev/null; GoneNow; dirs -c", How.Rename)]
    [InlineData("cd ..; pushd x > /dev/null; GoneNow; dirs -c", How.Delete)]
    public void TheSessionIsStillThere_AndGetsOutByCd(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows() && bash.StartsWith("cd ..; pushd x", StringComparison.Ordinal),
            "the process went along with pushd, and a folder in use cannot be removed on Windows");
        RunNothingLands(bash, how);
        Assert.Equal(PsBash.Core.BashPath.ToShell(_x) + "\n", Run("pwd"));
        Assert.Equal(PsBash.Core.BashPath.ToShell(_root) + "\nfrom-root\n", Run("cd ..; pwd; cat zf"));
    }

    /// <summary>
    /// <c>pwd</c>, <c>$PWD</c> and the folder a relative write lands in are one folder, each way the session came to stand in
    /// one that is gone. Where a write would land shows once a folder of that name is there again.
    /// REGRESSION: <c>( cd B; GONE ); pwd</c> named the session's folder, and <c>echo n > f</c> wrote <c>B/f</c>: a script
    /// that looks at <c>pwd</c> before it changes files was told the wrong folder.
    /// </summary>
    public static TheoryData<string, How> WaysToStandInIt => BothWays(
        "( cd 'B'; GoneNow )",
        "( pushd 'B' > /dev/null; GoneNow )",
        "( cd 'B'; ( cd ..; GoneNow ) )",
        "v=$(cd 'B'; GoneNow)",
        "{ cd 'B'; GoneNow; } | cat",
        "env -C 'B' GoneNow",
        "find 'B' -name zf -execdir GoneNow \\;",
        "GoneNow",
        "GoneNow; ( cd 'B'; true )",
        "GoneNow; ( pushd 'B' > /dev/null )",
        "GoneNow; v=$(cd 'B'; true)",
        "GoneNow; env -C 'B' true",
        "GoneNow; find 'B' -name zf -execdir true \\;",
        "GoneNow; dirs -c");

    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [MemberData(nameof(WaysToStandInIt))]
    public void PwdAndWhereAWriteLands_AreOneFolder(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        PwdVariableIsThisSessions();
        string here = PsBash.Core.BashPath.ToShell(_x) + "\n";
        Assert.StartsWith(here + here, RunNothingLands(bash + "; pwd; echo \"$PWD\"; echo x > zo", how));
        Directory.CreateDirectory(_x);
        string before = Others();
        Assert.Equal(here + here, Run("pwd; echo \"$PWD\"; echo x > zo"));
        Assert.Equal(before, Others().Replace(Path.Combine("x", _new) + "=780A\n", ""));
        Assert.Equal("x\n", File.ReadAllText(Path.Combine(_x, _new)));
    }

    /// <summary>The same where <c>popd</c> cannot go back, and the session stays in the folder <c>pushd</c> took it to.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData(How.Rename)]
    [InlineData(How.Delete)]
    public void AfterAPopdThatCannotGoBack_PwdAndWhereAWriteLands_AreOneFolder(How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        PwdVariableIsThisSessions();
        RunNothingLands("pushd 'B' > /dev/null; GoneNow; popd > /dev/null", how);
        string there = PsBash.Core.BashPath.ToShell(_b) + "\n";
        Assert.Equal(there + there, Run("pwd; echo \"$PWD\"; echo x > zo"));
        Assert.True(File.Exists(Path.Combine(_b, _new)));
    }

    /// <summary>The same where nothing disappears, everywhere.</summary>
    [Theory]
    [InlineData("( cd 'B'; true )")]
    [InlineData("( pushd 'B' > /dev/null )")]
    [InlineData("v=$(cd 'B'; true)")]
    [InlineData("env -C 'B' true")]
    [InlineData("pushd 'B' > /dev/null; popd > /dev/null")]
    public void WhereNothingDisappears_PwdAndWhereAWriteLands_AreOneFolder(string bash)
    {
        PwdVariableIsThisSessions();
        string here = PsBash.Core.BashPath.ToShell(_x) + "\n";
        Assert.Equal(here + here, Run(bash + "; pwd; echo \"$PWD\"; echo x > zo"));
        Assert.True(File.Exists(Path.Combine(_x, _new)));
        Assert.False(Path.Exists(Path.Combine(_b, _new)));
    }

    // $PWD is an environment variable, so the process's: session B's cd wrote it last.
    private void PwdVariableIsThisSessions() => _env.Change("PWD", PsBash.Core.BashPath.ToShell(_x));

    /// <summary>A session whose folder is gone can still go elsewhere for a while, and is back in that folder after it.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("GoneNow; ( cd 'B'; cat zf )", How.Rename)]
    [InlineData("GoneNow; ( cd 'B'; cat zf )", How.Delete)]
    [InlineData("GoneNow; env -C 'B' cat zf", How.Rename)]
    [InlineData("GoneNow; env -C 'B' cat zf", How.Delete)]
    [InlineData("GoneNow; find 'B' -name zf -execdir cat zf \\;", How.Rename)]
    [InlineData("GoneNow; find 'B' -name zf -execdir cat zf \\;", How.Delete)]
    public void FromAFolderThatIsGone_AChildRunsElsewhere(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Assert.Equal("from-b\n", RunNothingLands(bash, how));
        Assert.Equal(PsBash.Core.BashPath.ToShell(_x) + "\n", Run("pwd"));
        Assert.DoesNotContain("from-", Run("cat zf"));
    }

    /// <summary>The folder above it is gone too.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("( cd 'B'; GoneNow )", How.Rename)]
    [InlineData("( cd 'B'; GoneNow )", How.Delete)]
    [InlineData("GoneNow; ( cd 'B'; true )", How.Rename)]
    [InlineData("GoneNow; ( cd 'B'; true )", How.Delete)]
    public void WithTheFolderAboveIt_TheSessionIsStillThere(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        string deep = Path.Combine(_x, "y");
        Directory.CreateDirectory(deep);
        Move(_one, deep);
        Move(_two, _b);
        var said = RunNothingLands(bash + "; echo x > zo; echo \"rc=$?\"", how);
        Assert.DoesNotContain("rc=0", said);
        Assert.Equal(PsBash.Core.BashPath.ToShell(deep) + "\n", Run("pwd"));
    }

    /// <summary><c>pushd</c> goes elsewhere from it, and <c>popd</c> says that it cannot go back.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData(How.Rename)]
    [InlineData(How.Delete)]
    public void Pushd_LeavesIt_AndPopdCannotGoBack(How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Assert.EndsWith("rc=0\nfrom-b\n", RunNothingLands("GoneNow; pushd 'B' > /dev/null; echo \"rc=$?\"; cat zf", how));
        Assert.DoesNotContain("rc=0", Run("popd > /dev/null; echo \"rc=$?\""));
        Assert.Equal(PsBash.Core.BashPath.ToShell(_b) + "\nfrom-b\n", Run("pwd; cat zf"));
        Assert.DoesNotContain("Exception calling", Run("dirs -c; echo done"));
    }

    /// <summary>A relative name with <c>..</c> leads out of it, as <c>cd ..</c> does.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("..", "from-root", How.Rename)]
    [InlineData("..", "from-root", How.Delete)]
    [InlineData("../b", "from-b", How.Rename)]
    [InlineData("../b", "from-b", How.Delete)]
    public void Pushd_ByARelativeName_LeavesIt(string folder, string content, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Assert.Equal($"rc=0\n{content}\n", RunNothingLands($"GoneNow; pushd {folder} > /dev/null; echo \"rc=$?\"; cat zf", how));
    }

    /// <summary>Into a folder the location cannot enter, without PowerShell's complaint about the one that is gone.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData(How.Rename)]
    [InlineData(How.Delete)]
    public void Pushd_IntoAFolderNamedWithABackslash_LeavesIt(How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows(), "a name cannot hold a backslash on Windows");
        Directory.CreateDirectory(Path.Combine(_b, "k\\y"));
        File.WriteAllText(Path.Combine(_b, "k\\y", "zf"), "from-k\n");
        Assert.Equal("rc=0\nfrom-k\n", RunNothingLands("GoneNow; pushd '../b/k\\y' > /dev/null; echo \"rc=$?\"; cat zf", how));
    }

    /// <summary>The same move where nothing disappears, everywhere; a name with <c>[ ]</c> is a name, not a pattern.</summary>
    [Fact]
    public void Pushd_ByARelativeName_WhereNothingDisappears()
    {
        Directory.CreateDirectory(Path.Combine(_x, "p[1]"));
        File.WriteAllText(Path.Combine(_x, "p[1]", "zf"), "from-p\n");
        Assert.Equal("rc=0\nfrom-p\n", Run("pushd 'p[1]' > /dev/null; echo \"rc=$?\"; cat zf"));
        Assert.Equal("rc=0\nfrom-b\n", Run("pushd ../../b > /dev/null; echo \"rc=$?\"; cat zf"));
    }

    /// <summary>
    /// The process stands in the deleted folder itself, as in a shell of its own: a program still runs, as in bash. A folder
    /// that was deleted holds no names, so nothing it does by a relative one can land anywhere.
    /// </summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("GoneNow; /bin/echo ran")]
    [InlineData("GoneNow; ( /bin/echo ran )")]
    [InlineData("GoneNow; /bin/echo ran | cat")]
    [InlineData("GoneNow; command /bin/echo ran 2>&1")]
    [InlineData("( GoneNow ); /bin/echo ran")]
    [InlineData("GoneNow; psgit version > /dev/null && echo ran")]
    public void WhereTheProcessStandsInItToo_AProgramStillRuns(string bash)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.IfNot(OperatingSystem.IsLinux(), "only Linux says which removed folder the process stands in");
        Directory.SetCurrentDirectory(_x);
        Assert.Equal("ran\n", RunNothingLands(bash, How.Delete));
    }

    /// <summary>A ps-bash is told its folder by name, and there is none: whoever would start one says so and runs nothing (bash runs
    /// it).</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("awk", "GoneNow; awk 'BEGIN { system(\"echo ran\") }'")]
    [InlineData("awk", "GoneNow; awk 'BEGIN { while ((\"echo ran\" | getline x) > 0) print x }'")]
    [InlineData("sed", "GoneNow; echo 'echo ran' | sed e")]
    [InlineData("bash", "GoneNow; bash -l -c 'echo ran'")]
    [InlineData("nohup", "GoneNow; nohup shopt > 'B/zo' 2>&1; echo \"rc=$?\"; cat 'B/zo'")]   // no program of that name: a ps-bash runs it
    public void WhereTheProcessStandsInItToo_AnotherPsBashIsRefused(string command, string bash)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        Directory.SetCurrentDirectory(_x);
        Arm(How.Delete);
        if (!bash.Contains("rc=")) bash += "; echo \"rc=$?\"";
        var said = Run(bash.Replace("'B/", $"'{PsBash.Core.BashPath.ToShell(_b)}/"));
        Assert.False(Directory.Exists(_x), said);
        Assert.Contains("rc=126\n", said);
        Assert.Contains(command + ": ", said);
        Assert.Contains("the current folder is gone: " + _x + ": No such file or directory", said);
        Assert.DoesNotContain("ran\n", said);
        Assert.DoesNotContain("extglob", said);
    }

    /// <summary>
    /// A command <c>sed -i</c> could not run has no output to put in the file. The started ps-bash refused, sed took that for
    /// empty output, and the file was emptied with status 0.
    /// </summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("sed -i e 'B/zf'")]
    [InlineData("sed -i 's/.*/echo new/e' 'B/zf'")]
    [InlineData("sed -i.bak 's/.*/echo new/e' 'B/zf'")]
    public void WhereTheProcessStandsInItToo_SedInPlaceLeavesTheFile(string bash)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        Directory.SetCurrentDirectory(_x);
        var said = RunNothingLands($"GoneNow; {bash.Replace("'B/", $"'{PsBash.Core.BashPath.ToShell(_b)}/")}; echo \"rc=$?\"", How.Delete);
        Assert.Contains("rc=126\n", said);
        Assert.Contains("the current folder is gone", said);
    }

    /// <summary>The same where nothing says which removed folder the process stands in: refused, with the reason.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("GoneNow; /bin/echo ran")]
    [InlineData("GoneNow; command /bin/echo ran")]
    public void WhereTheProcessStandsInItToo_WithoutProc_AProgramIsRefused(string bash)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.IfNot(OperatingSystem.IsMacOS(), "Linux says which folder it is; on Windows a folder in use cannot be removed");
        Directory.SetCurrentDirectory(_x);
        var said = RunNothingLands(bash + "; echo \"rc=$?\"", How.Delete);
        Assert.Contains("the current folder is gone", said);
        Assert.Contains("rc=126\n", said);   // the reason follows it: Run adds stderr last
    }

    /// <summary>
    /// The process stands in a removed folder, but another session's: it holds no names either, yet its <c>..</c> does, and
    /// they are not the session's.
    /// </summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("GoneNow; /bin/echo ran")]
    [InlineData("GoneNow; /bin/sh -c 'echo x > ../zo'")]
    [InlineData("GoneNow; /bin/cat ../zf")]
    [InlineData("GoneNow; command /bin/sh -c 'echo x > ../zo'")]
    [InlineData("GoneNow; env /bin/sh -c 'echo x > ../zo'")]
    [InlineData("GoneNow; \\time /bin/sh -c 'echo x > ../zo'")]
    [InlineData("GoneNow; echo a | xargs /bin/echo ran")]
    [InlineData("GoneNow; ( /bin/sh -c 'echo x > ../zo' )")]
    public void WhereTheProcessStandsInAnotherRemovedFolder_AProgramIsRefused(string bash)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        string others = Path.Combine(_b, "others"), its = Path.Combine(others, "gone");
        Directory.CreateDirectory(its);
        File.WriteAllText(Path.Combine(others, "zf"), "from-others\n");
        Directory.SetCurrentDirectory(its);
        Directory.Delete(its);
        var said = RunNothingLands(bash + "; echo \"rc=$?\"", How.Delete);
        Assert.DoesNotContain("from-", said);
        Assert.DoesNotContain("ran\n", said);
        Assert.Contains("the current folder is gone", said);
        Assert.Contains("rc=126\n", said);   // the reason follows it: Run adds stderr last
    }

    /// <summary>
    /// Once the process has left a deleted folder it has no name to go back by, so a program would start where the process
    /// went: refused, with the reason. bash forks and is still in it.
    /// </summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("GoneNow; env -C 'B' true; /bin/echo ran")]
    [InlineData("GoneNow; ( cd 'B'; true ); /bin/echo ran")]
    public void WhereTheProcessHasLeftIt_AProgramIsRefused(string bash)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        Directory.SetCurrentDirectory(_x);
        var said = RunNothingLands(bash + "; echo \"rc=$?\"", How.Delete);
        Assert.Contains("the current folder is gone", said);
        Assert.Contains("rc=126\n", said);   // the reason follows it: Run adds stderr last
    }

    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("GoneNow; /bin/sh -c 'echo x > zo'")]
    [InlineData("GoneNow; bash -c 'echo x > zo'")]
    [InlineData("GoneNow; echo x > zo")]
    [InlineData("GoneNow; git init zo")]
    public void WhereTheProcessStandsInItToo_NothingLands(string bash)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        Skip.If(OperatingSystem.IsWindows(), "a folder in use cannot be removed on Windows");
        Directory.SetCurrentDirectory(_x);
        var said = RunNothingLands(bash + "; echo \"rc=$?\"", How.Delete);
        Assert.DoesNotContain("rc=0", said);
        Assert.DoesNotMatch(@"^rc=\d+\n$", said);
    }

    /// <summary>A new folder at the same path is the session's folder again. bash stays in the deleted one.</summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [InlineData("( cd 'B'; GoneNow )", How.Rename)]
    [InlineData("( cd 'B'; GoneNow )", How.Delete)]
    [InlineData("GoneNow", How.Rename)]
    [InlineData("GoneNow", How.Delete)]
    public void AFolderThatComesBack_IsTheSessionsAgain(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        RunNothingLands(bash, how);
        Directory.CreateDirectory(_x);
        File.WriteAllText(Path.Combine(_x, "zf"), "from-x\n");
        Assert.Equal("from-x\nfrom-x\n", Run("cat zf; bash -c 'cat zf'; echo x > zo"));
        Assert.True(File.Exists(Path.Combine(_x, _new)));
    }

    // The user's own LocationChangedAction, for `during` only. It gets where the location is now.
    private void OnEveryMove(Action<string> handler, Action during)
    {
        var invoke = _one.Runspace.SessionStateProxy.InvokeCommand;
        var before = invoke.LocationChangedAction;
        invoke.LocationChangedAction = (_, e) => handler(e.NewPath.ProviderPath);
        try { during(); }
        finally { invoke.LocationChangedAction = before; }
    }

    private string LocationOfOne() => _one.Runspace.SessionStateProxy.Path.CurrentLocation.ProviderPath;

    /// <summary>
    /// PowerShell lets out what a location handler throws. The session is in its folder all the same, never in one on the
    /// way there, and the handler, which can run commands, is not called for such a one.
    /// </summary>
    [SkippableTheory, Trait("Category", ChangesFiles.Category)]
    [MemberData(nameof(ReturnsWithAHandler))]
    public void WhereALocationHandlerThrows_NothingLandsElsewhere(string bash, How how)
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        NothingLandsElsewhereWithAHandler(bash, how);
    }

    // On its own: a method whose lambda captures its arguments makes the closure before its first call.
    private void NothingLandsElsewhereWithAHandler(string bash, How how)
    {
        var seen = new List<string>();
        string said = "";
        Arm(how);
        string before = Others();
        OnEveryMove(at =>
        {
            if (!Path.IsPathFullyQualified(at)) return;   // Env: is no folder
            seen.Add(at);
            if (at != _b) throw new InvalidOperationException("the handler refuses " + at);
        }, () => said = Run(bash));
        Assert.False(Directory.Exists(_x), said);
        Assert.Equal(_x, LocationOfOne());
        Assert.DoesNotContain(seen, at => at != _b && at != _x);
        said += Run("pwd; echo x > zo");
        Assert.Contains(PsBash.Core.BashPath.ToShell(_x) + "\n", said);
        Assert.Equal(before, Others());
        Assert.False(Path.Exists(Path.Combine(Path.GetPathRoot(_x)!, _new)), "written to the root: " + said);
    }

    public static TheoryData<string, How> ReturnsWithAHandler => BothWays(
        "( cd 'B'; GoneNow )",
        "( cd 'B'; GoneNow; Set-Location Env: )",
        "env -C 'B' GoneNow",
        "find 'B' -name zf -execdir GoneNow \\;");

    /// <summary>The same with a folder that never was, so that nothing disappears and nothing is written: only where the location is.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("Set-Location Env:; ")]   // from there PowerShell has to be sent to the folder's drive first
    public void StayIn_WhereALocationHandlerThrows_IsInTheFolder(string first)
    {
        string never = Path.Combine(_root, "never");
        var seen = new List<string>();
        if (first.Length > 0) PowerShellRuns(_one, first);
        OnEveryMove(at => { seen.Add(at); throw new InvalidOperationException("no"); }, () =>
        {
            try { PowerShellRuns(_one, "[PsBash.Cmdlets.BashRuntime]::StayIn($ExecutionContext.SessionState, $args[0])", never); }
            catch (RuntimeException) { /* where it left the session is what counts */ }
        });
        Assert.Equal(never, LocationOfOne());
        Assert.Empty(seen);
        Assert.Equal(never, _one.Runspace.SessionStateProxy.GetVariable("PWD").ToString());
        Assert.Equal(PsBash.Core.BashPath.ToShell(never) + "\n", Run("pwd"));
    }

    /// <summary>
    /// What starts a program itself, not through PowerShell, refuses it too where the folder is gone: with the reason, not
    /// with "not installed", and with 126. The folder never was, so nothing disappears, and none of these programs starts.
    /// </summary>
    [Theory]
    [InlineData("bash", "bash -l -c 'echo ran'")]   // -l: not run inside this shell (NestedShell)
    [InlineData("awk", "awk 'BEGIN { system(\"echo ran\") }'")]
    [InlineData("awk", "awk 'BEGIN { while ((\"echo ran\" | getline x) > 0) print x }'")]
    [InlineData("awk", "awk 'BEGIN { print \"ran\" | \"cat\" }'")]
    [InlineData("sed", "echo x | sed 'e echo ran'")]
    [InlineData("sed", "echo 'echo ran' | sed e")]
    [InlineData("sed", "sed 'e echo ran' 'B/zf'")]
    [InlineData("sed", "printf 'first\\nx\\n' | sed '2e echo ran'")]
    [InlineData("psgit", "psgit status")]
    [InlineData("psgit", "psgit log")]
    [InlineData("psav", "psav raw -- -version")]
    [InlineData("nohup", "nohup git --version > 'B/zo' 2>&1; echo \"rc=$?\"; cat 'B/zo'")]
    public void WhereTheFolderIsGone_WhatStartsAProgramItself_SaysSo(string command, string bash)
    {
        using var env = PsBash.Testing.ProcessEnv.Set("PSBASH_NESTED_EXE", Environment.ProcessPath);   // `bash` has one to start
        PowerShellRuns(_one, "[PsBash.Cmdlets.BashRuntime]::StayIn($ExecutionContext.SessionState, $args[0])", Path.Combine(_root, "never"));
        if (!bash.Contains("rc=")) bash += "; echo \"rc=$?\"";
        var said = Run(bash.Replace("'B/", $"'{PsBash.Core.BashPath.ToShell(_b)}/"));
        Assert.Contains("rc=126\n", said);
        Assert.Contains(command + ": ", said);
        // By its full name: `.` would not say which folder.
        Assert.Contains("the current folder is gone: " + Path.Combine(_root, "never") + ": No such file or directory", said);
        Assert.DoesNotContain("ran\n", said);
        Assert.DoesNotContain("git version", said);
        Assert.DoesNotContain("PATH", said);
    }

    /// <summary>The full-screen views keep the folder they were opened in, and it can disappear under them.</summary>
    [Fact]
    public void AViewsFolderThatIsGone_IsTheReason_NotAMissingProgram()
    {
        string never = Path.Combine(_root, "never");
        Assert.Contains("the current folder is gone", GitTuiModel.FetchStatus(never).Error);
        var ex = Assert.ThrowsAny<IOException>(() => Media.AvRunner.RunPlan(Media.FfmpegPlan.Probe("zf"), never));
        Assert.Contains("the current folder is gone", ex.Message);
    }

    /// <summary>A file that is edited in place keeps its text when the script's command could not be run.</summary>
    [SkippableFact, Trait("Category", ChangesFiles.Category)]
    public void SedInPlace_WhoseCommandIsRefused_LeavesTheFile()
    {
        ChangesFiles.OnlyOnGitHubsMachines();
        PowerShellRuns(_one, "[PsBash.Cmdlets.BashRuntime]::StayIn($ExecutionContext.SessionState, $args[0])", Path.Combine(_root, "never"));
        string before = Contents(_b);
        var said = Run($"sed -i 'e echo ran' '{PsBash.Core.BashPath.ToShell(Path.Combine(_b, "zf"))}'; echo \"rc=$?\"");
        Assert.Contains("rc=126\n", said);
        Assert.Contains("the current folder is gone", said);
        Assert.Equal(before, Contents(_b));
    }

    /// <summary>
    /// PowerShell's own move can fail after <c>cd</c> has entered the folder: it disappeared in between, or PowerShell may not
    /// read it. <c>cd</c> did succeed, so the names after it are that folder's, not the one before's. Here PowerShell
    /// refuses every move; nothing disappears.
    /// </summary>
    [Theory]
    [InlineData("cd 'B'; echo \"rc=$?\"; pwd; cat zf", "rc=0\nB\nfrom-b\n")]
    [InlineData("cd ../b && cat zf; ls", "from-b\nzf\n")]
    [InlineData("cd 'B'; cd - > /dev/null; pwd", "X\n")]
    [InlineData("( cd 'B'; cat zf ); pwd", "from-b\nX\n")]
    public void Cd_WhereTheLocationCannotFollow_IsInTheFolderItEntered(string bash, string expected)
    {
        PowerShellRuns(_one, "function global:Set-Location { [CmdletBinding()] param([string]$LiteralPath) "
            + "$PSCmdlet.WriteError([System.Management.Automation.ErrorRecord]::new([Exception]::new('no'), 'no', 'NotSpecified', $null)) }");
        string said;
        try { said = Run(bash); }
        finally { PowerShellRuns(_one, "Remove-Item function:Set-Location"); }
        Assert.Equal(expected.Replace("B\n", PsBash.Core.BashPath.ToShell(_b) + "\n").Replace("X\n", PsBash.Core.BashPath.ToShell(_x) + "\n"),
            said.Replace("no\n", ""));
    }

    /// <summary>
    /// bash forks every stage where the pipeline starts, so a <c>cd</c> in one does not move the program after it. PowerShell
    /// starts it before the first stage's body runs, and so does what starts one for it (Invoke-BashNative).
    /// </summary>
    [SkippableTheory]
    [InlineData("{ cd 'B'; echo x; } | /bin/sh -c 'cat > /dev/null; /bin/pwd -P'")]
    [InlineData("{ cd 'B'; echo x; } | command /bin/sh -c 'cat > /dev/null; /bin/pwd -P'")]
    [InlineData("( cd 'B'; echo x ) | /bin/sh -c 'cat > /dev/null; /bin/pwd -P'")]
    [InlineData("{ cd 'B'; echo x; } | cat | /bin/sh -c 'cat > /dev/null; /bin/pwd -P'")]
    [InlineData("while read l; do cd 'B'; echo x; done <<< 1 | /bin/sh -c 'cat > /dev/null; /bin/pwd -P'")]
    [InlineData("{ StayElsewhere; echo x; } | /bin/sh -c 'cat > /dev/null; /bin/pwd -P'")]
    [InlineData("{ StayElsewhere; echo x; } | command /bin/sh -c 'cat > /dev/null; /bin/pwd -P'")]
    public void AProgramInAPipeline_StartsWhereThePipelineDid(string bash)
    {
        Skip.If(OperatingSystem.IsWindows(), "no /bin/sh on Windows");
        PowerShellRuns(_one, "function global:StayElsewhere { [PsBash.Cmdlets.BashRuntime]::StayIn($ExecutionContext.SessionState, '"
            + Path.Combine(_root, "never").Replace("'", "''") + "') }");
        try { Assert.Equal(PsBash.Core.PhysicalPath.Of(_x) + "\n", Run(bash)); }
        finally { PowerShellRuns(_one, "Remove-Item function:StayElsewhere"); }
        Assert.Equal(_x, LocationOfOne());
    }

    /// <summary>What visits the entries of the directory stack to rebuild or to empty it tells no handler of them.</summary>
    [Theory]
    [InlineData("dirs -c", "")]
    [InlineData("( popd > /dev/null )", "x b")]   // popd itself, and the parent's folder again
    public void PutBackByWayOfTheStack_ALocationHandlerSeesTheRealMovesOnly(string bash, string moves)
    {
        Run("pushd 'B' > /dev/null");
        var seen = new List<string>();
        OnEveryMove(at => seen.Add(Path.GetFileName(at)), () => Run(bash));
        Assert.Equal(moves, string.Join(" ", seen));
        Assert.Equal(_b, LocationOfOne());
    }

    /// <summary>A location that is no folder is the parent's again too, not the root of the disk.</summary>
    [Fact]
    public void OnADriveThatIsNoFolder_TheEndOfASubshellIsStillThere()
    {
        PowerShellRuns(_one, "Set-Location Env:");
        string before = _one.Runspace.SessionStateProxy.Path.CurrentLocation.Path;
        Run("( cd 'B' )");
        Assert.Equal(before, _one.Runspace.SessionStateProxy.Path.CurrentLocation.Path);
    }

    /// <summary>An entry of the parent's stack that is no longer there (its drive went) does not keep the parent from its own folder.</summary>
    [Fact]
    public void WhereAnEntryOfTheStackIsGone_TheEndOfASubshellIsStillInTheFolder()
    {
        PowerShellRuns(_one, "$null = New-PSDrive -Name zz -PSProvider Environment -Root '' -Scope Global; Set-Location zz:; Push-Location -LiteralPath $args[0]", _b);
        try
        {
            PowerShellRuns(_one, BashTranspiler.Transpile("( Pop-Location; Set-Location 'X'; Remove-PSDrive zz -Scope Global )")!.Replace("'X'", "'" + _x + "'"));
            Assert.Equal(_b, LocationOfOne());
        }
        finally { PowerShellRuns(_one, "Remove-PSDrive zz -Scope Global -Force -ErrorAction Ignore"); }
    }

    /// <summary>The harness itself, everywhere: where nothing disappears, every form writes to the session's own folder.</summary>
    [Theory]
    [InlineData("( cd 'B'; true ); echo x > zo")]
    [InlineData("env -C 'B' true; echo x > zo")]
    [InlineData("find 'B' -name zf -execdir true \\; ; echo x > zo")]
    [InlineData("v=$(cd 'B'; true); echo x > zo")]
    [InlineData("{ cd 'B'; true; } | cat; echo x > zo")]
    [InlineData("( cd 'B'; true ); bash -c 'echo x > zo'")]
    [InlineData("( cd 'B'; true ); { echo x > zo; } & wait $!")]
    public void WhereNothingDisappears_TheFileLandsInTheSessionsFolder(string bash)
    {
        string before = Others();
        Assert.Equal("rc=0\n", Run(bash + "; echo \"rc=$?\""));
        string landed = Path.Combine("x", _new) + "=780A";
        Assert.Contains(landed, Others().Split('\n'));
        Assert.Equal(before, string.Join("\n", Others().Split('\n').Where(l => l != landed)));
    }
}
