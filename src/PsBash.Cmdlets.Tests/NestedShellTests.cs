using PsBash.Core.Transpiler;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// A nested shell (<c>bash -c</c>, <c>bash FILE</c>) runs inside the host (<see cref="NestedShell"/>) and is still a
/// separate program, as bash's child is. Each case is the bash-visible result (oracle: bash 5.2 prints the same) plus
/// <see cref="NestedShell.Runs"/>, a COUNT that says the shell ran in the host rather than in a launcher process. The
/// bash-only parity of the same programs through the real launcher is pinned by the differential suite.
/// These write the process environment (the foreground shell's store), so they run alone.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public class NestedShellTests : IClassFixture<SharedPwshFixture>
{
    private readonly SharedPwshFixture _fixture;

    public NestedShellTests(SharedPwshFixture fixture)
    {
        _fixture = fixture;
        // The fixture runs the psm1 as a script body, so it cannot name itself for the job runspaces to import.
        BashJobRunspaces.WarmAhead(Path.Combine(AppContext.BaseDirectory, "PsBash.psm1"));
    }

    /// <summary>Run <paramref name="bash"/> in a fresh shell; its stdout lines and how many nested shells ran in the host.</summary>
    private (string[] Lines, int InHost) Run(string bash, string what)
    {
        using var env = PsBash.Testing.ProcessEnv.PreserveAll();
        var pwsh = _fixture.AcquireFresh();
        int before = NestedShell.Runs;
        // A `cd` in the script moves the process directory: the script goes back at its end (in the script, not from here:
        // a C# write of the cwd belongs to ProcessWorkingDirectoryCollection), or Windows cannot delete a temp dir left current.
        var back = "\ncd '" + PsBash.Core.BashPath.ToShell(Environment.CurrentDirectory) + "'";
        var output = BoundedPipeline.Invoke(pwsh, BashTranspiler.Transpile(bash + back)!, what);
        // A record's text is its BashText (a record made in the nested shell's runspace formats with that runspace's types).
        return (output.Select(o => o?.Properties["BashText"]?.Value?.ToString() ?? o?.ToString() ?? "").ToArray(), NestedShell.Runs - before);
    }

    [Fact]
    public void DashC_RunsInTheHost()
    {
        var (lines, inHost) = Run("bash -c 'echo hi'", "bash -c echo");
        Assert.Equal(["hi"], lines);
        Assert.Equal(1, inHost);
    }

    /// <summary>
    /// bash: a child gets the exported variables, and nothing it sets comes back. (That an UNEXPORTED one stays out needs the
    /// host's export tracking, which only a host turns on, so ShellExports counts every set variable as exported in this
    /// fixture: <see cref="ForShell_TakesExportedVariablesOnly"/> pins it with tracking on.)
    /// </summary>
    [Fact]
    public void Variables_ExportedIn_NothingOut()
    {
        var (lines, inHost) = Run(
            "export psbt_ns_y=exported; bash -c 'echo \"[$psbt_ns_y]\"; psbt_ns_z=1; export psbt_ns_w=2; psbt_ns_y=changed'; echo \"[$psbt_ns_z][$psbt_ns_w][$psbt_ns_y]\"",
            "variables into and out of a nested shell");
        Assert.Equal(["[exported]", "[][][exported]"], lines);
        Assert.Equal(1, inHost);
    }

    /// <summary>The store a nested shell starts with holds what a child would get: the exported variables, not the rest.</summary>
    [Fact]
    public void ForShell_TakesExportedVariablesOnly()
    {
        using var rs = System.Management.Automation.Runspaces.RunspaceFactory.CreateRunspace();
        rs.Open();
        // The calling code's store (a job's): psbt_ns_exp exported, psbt_ns_plain set but not exported.
        var job = PsBash.Core.ScalarOverlay.ForCommand(true, [], [new("psbt_ns_exp", "e")]);
        job.Set("psbt_ns_plain", "p");
        using (job.AttachScoped(rs))
        {
            var previous = System.Management.Automation.Runspaces.Runspace.DefaultRunspace;
            System.Management.Automation.Runspaces.Runspace.DefaultRunspace = rs;
            try
            {
                var store = PsBash.Core.ScalarOverlay.ForShell([("psbt_ns_new", "n", false)]);
                Assert.Equal("e", store.Get("psbt_ns_exp"));
                Assert.Null(store.Get("psbt_ns_plain"));
                Assert.Equal("n", store.Get("psbt_ns_new"));
            }
            finally { System.Management.Automation.Runspaces.Runspace.DefaultRunspace = previous; }
        }
    }

    /// <summary>A function or an unexported array of the caller is not the child's (bash: `f: command not found`, 127).</summary>
    [Fact]
    public void Functions_AreNotInherited()
    {
        var (lines, inHost) = Run("psbt_ns_f() { echo F; }; bash -c 'psbt_ns_f' 2>/dev/null; echo \"rc=$?\"", "a caller's function");
        Assert.Equal(["rc=127"], lines);
        Assert.Equal(1, inHost);
    }

    /// <summary>A missing command in a background job is bash's 127 too (job runspaces had no handler: 0, and no message).</summary>
    [Fact]
    public void CommandNotFound_InAJob_Is127_WithBashsMessage()
    {
        var (lines, _) = Run("{ psbt_ns_nosuch 2>&1; echo \"rc=$?\"; } & wait", "a missing command in a job");
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("psbt_ns_nosuch: command not found", lines[0]);
        Assert.Equal("rc=127", lines[1]);
    }

    [Theory]
    [InlineData("bash -c 'exit 7'; echo \"rc=$?\"", "rc=7")]
    [InlineData("bash -c 'false'; echo \"rc=$?\"", "rc=1")]
    [InlineData("bash -c 'f() { return 3; }; f'; echo \"rc=$?\"", "rc=3")]
    [InlineData("bash -c 'n=4; exit $n'; echo \"rc=$?\"", "rc=4")]
    [InlineData("bash -c 'g() { exit 5; }; g; echo unreached'; echo \"rc=$?\"", "rc=5")]
    [InlineData("bash -ec 'false; echo unreached'; echo \"rc=$?\"", "rc=1")]
    [InlineData("bash -c 'exit 300'; echo \"rc=$?\"", "rc=44")]
    // An error that ends the shell: `${x?}` is 127 under -c (1 in a script file: ScriptFile_AnErrorThatEndsIt_Is1).
    [InlineData("bash -c 'x=${psbt_unset_q?gone}; echo unreached' 2>/dev/null; echo \"rc=$?\"", "rc=127")]
    [InlineData("bash -c 'set -u; echo $psbt_unset_u; echo unreached' 2>/dev/null; echo \"rc=$?\"", "rc=127")]
    public void ExitStatus_IsTheCallersStatus(string bash, string expected)
    {
        var (lines, inHost) = Run(bash, bash);
        Assert.Equal([expected], lines);
        Assert.Equal(1, inHost);
    }

    /// <summary>`bash -c STRING NAME ARGS`: $0 is NAME, $1.. the rest.</summary>
    [Fact]
    public void DashC_NameAndArguments()
    {
        var (lines, _) = Run("bash -c 'echo \"$0|$1|$2|$#\"' nm 'a b' c", "$0 and positional parameters");
        Assert.Equal(["nm|a b|c|2"], lines);
    }

    /// <summary>
    /// A program (not a cmdlet) reads the nested shell's stdin. REGRESSION: in its runspace a program was given the host
    /// process's stdin, so `bash -c 'prog' &lt;&lt;&lt; hi` read nothing.
    /// </summary>
    [Fact]
    public void Stdin_ReachesAProgram()
    {
        var (lines, inHost) = Run("bash -c 'pwsh -NoProfile -NonInteractive -c \"[Console]::In.ReadToEnd().Length\"' <<< hi", "a program reading the shell's stdin");
        Assert.Equal(["3"], lines);
        Assert.Equal(1, inHost);
    }

    [Fact]
    public void Stdin_IsThePipe()
    {
        var (lines, inHost) = Run("printf 'b\\na\\n' | bash -c sort", "a pipe into a nested shell");
        Assert.Equal(["a", "b"], lines);
        Assert.Equal(1, inHost);
    }

    [Fact]
    public void Stdin_WithoutAPipe_IsEmpty()
    {
        var (lines, _) = Run("bash -c 'read -r l; echo \"rc=$? [$l]\"'", "read with no input");
        Assert.Equal(["rc=1 []"], lines);
    }

    /// <summary>A reader that stops early stops the producer (bash: SIGPIPE); the pipeline must end.</summary>
    [Fact]
    public void YesIntoNestedHead_Ends()
    {
        var (lines, _) = Run("yes | bash -c 'head -2'", "yes | bash -c head (head must stop yes)");
        Assert.Equal(["y", "y"], lines);
    }

    /// <summary>The child's $$ is its own, and its $PPID is the caller's $$.</summary>
    [Fact]
    public void Pids_TheChildsOwn_ParentIsTheCaller()
    {
        var (lines, _) = Run("echo $$; bash -c 'echo $$; echo $PPID'", "$$ and $PPID");
        Assert.Equal(3, lines.Length);
        Assert.NotEqual(lines[0], lines[1]);
        Assert.Equal(lines[0], lines[2]);
    }

    [Fact]
    public void Shlvl_IsOneHigher_AtEachLevel()
    {
        // Set here: a Windows runner starts with no SHLVL.
        var (lines, inHost) = Run("export SHLVL=4; echo $SHLVL; bash -c 'echo $SHLVL; bash -c \"echo \\$SHLVL\"'", "SHLVL at three levels");
        Assert.Equal(["4", "5", "6"], lines);
        Assert.Equal(2, inHost);
    }

    /// <summary>readonly is per shell: neither direction crosses (bash: a child starts with none of its parent's).</summary>
    [Fact]
    public void Readonly_DoesNotCrossEitherWay()
    {
        var (lines, _) = Run(
            "readonly psbt_ns_r=1; bash -c 'unset psbt_ns_r; echo \"child rc=$?\"; readonly psbt_ns_q=2'; unset psbt_ns_q; echo \"parent rc=$?\"",
            "readonly in parent and child");
        Assert.Equal(["child rc=0", "parent rc=0"], lines);
    }

    /// <summary>A `cd` in the child leaves the caller where it was.</summary>
    [Fact]
    public void Cd_InTheChild_LeavesTheCaller()
    {
        var dir = Directory.CreateTempSubdirectory("psbt-ns-").FullName;
        try
        {
            var shell = PsBash.Core.BashPath.ToShell(dir);
            var (lines, _) = Run($"cd '{shell}'; bash -c 'cd /; pwd'; pwd", "cd in a nested shell");
            Assert.Equal(2, lines.Length);
            Assert.Equal(shell, lines[1]);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void ScriptFile_RunsInTheHost_WithItsArguments()
    {
        var dir = Directory.CreateTempSubdirectory("psbt-ns-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "s.sh"), "#!/bin/bash\necho \"$0 $1 ${BASH_SOURCE[0]##*/}\"\n");
            var (lines, inHost) = Run($"cd '{PsBash.Core.BashPath.ToShell(dir)}'; bash s.sh one", "bash FILE ARG");
            Assert.Equal(["s.sh one s.sh"], lines);
            Assert.Equal(1, inHost);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>
    /// An error that ends only its line (failglob's no match, a bad substitution) lets the script go on with the next one,
    /// as bash does; an error that ends the shell is status 1 in a file. REGRESSION: the script ran inside a `try`, where
    /// PowerShell turns a statement-terminating error into one that ends the whole block, so the script stopped there.
    /// </summary>
    [Fact]
    public void ScriptFile_ALineError_EndsTheLine_AndTheScriptGoesOn()
    {
        var dir = Directory.CreateTempSubdirectory("psbt-ns-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "s.sh"), "shopt -s failglob\necho *.ZZQ; echo same\necho next=$?\na=(1)\necho ${a[]}; echo same\necho ok\n");
            File.WriteAllText(Path.Combine(dir, "e.sh"), "echo one\nx=${psbt_unset_q?gone}\necho unreached\n");
            var (lines, inHost) = Run($"cd '{PsBash.Core.BashPath.ToShell(dir)}'; bash s.sh 2>/dev/null; echo \"rc=$?\"; bash e.sh 2>/dev/null; echo \"rc=$?\"", "line errors in a file");
            Assert.Equal(["next=1", "ok", "rc=0", "one", "rc=1"], lines);
            Assert.Equal(2, inHost);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    /// <summary>Several at once, from background jobs: each gets its own output and none waits for a launcher.</summary>
    [Fact]
    public void Parallel_NestedShells_AllRunInTheHost()
    {
        var (lines, inHost) = Run(
            "for i in 1 2 3 4; do bash -c 'echo \"n$1 $$\"' _ $i & done; wait",
            "four nested shells from four jobs");
        Assert.Equal(4, lines.Length);
        Assert.Equal(["n1", "n2", "n3", "n4"], lines.Select(l => l.Split(' ')[0]).Order());
        // Each its own $$: two scripts naming /tmp/x.$$ must not share the file.
        Assert.Equal(4, lines.Select(l => l.Split(' ')[1]).Distinct().Count());
        Assert.Equal(4, inHost);
    }

    /// <summary>
    /// The runspace goes back to the pool clean, also after a script that defined a function and a variable (its cleanup,
    /// <c>NestedShell.End</c>, runs and drops them): later nested shells open none cold. REGRESSION (found in review): the
    /// cleanup was called on an internal type PowerShell cannot see, so every runspace was discarded.
    /// </summary>
    [Fact]
    public void Runspace_IsReused_AfterAScriptThatDefinesThings()
    {
        Run("bash -c 'psbt_ns_g() { :; }; psbt_ns_v=1; psbt_ns_g'", "warm-up nested shell");
        int cold = BashJobRunspaces.ColdOpens;
        for (int i = 0; i < 3; i++)
        {
            var (lines, _) = Run("bash -c 'declare -F psbt_ns_g; echo \"[$psbt_ns_v]\"; psbt_ns_g() { :; }; psbt_ns_v=1'", "nested shell " + i);
            // Nothing of the previous shell is left in the runspace it reuses.
            Assert.Equal(["[]"], lines);
        }
        Assert.Equal(cold, BashJobRunspaces.ColdOpens);
    }

    /// <summary>What still runs in a launcher: no plan, so no in-host run (the launcher's own behavior is unchanged).</summary>
    [Theory]
    [InlineData("-i", "-c", "echo x")]               // interactive
    [InlineData("-l", "-c", "echo x")]               // login: reads profiles
    [InlineData("-s")]                               // program on stdin
    [InlineData("-c", "trap 'echo t' EXIT")]          // traps are per process
    [InlineData("-c", "kill -USR1 $$")]               // signals
    [InlineData("-c", "exec ls")]                     // replaces the process
    [InlineData("-c", "exec 3>g; exec ls")]           // one of two replaces it
    [InlineData("-c", "eval 'exec ls'")]              // not seen as a command: assumed to replace it
    [InlineData("-c", "exec 3>g; x=$(exec ls)")]
    [InlineData("-c", "find . -exec ls {} +")]
    [InlineData("-c", "umask 077")]                   // process-wide mask
    [InlineData("-c", "if then")]                     // a parse error: the launcher's message and recovery
    [InlineData("-O", "extglob", "-c", "echo x")]     // an option not modelled here
    public void TryPlan_LeavesToTheLauncher(params string[] argv)
        => Assert.Null(NestedShell.TryPlan(argv, Path.GetTempPath(), expectingInput: false));

    [Theory]
    [InlineData("-c", "echo x")]
    [InlineData("-ec", "echo x")]
    [InlineData("-e", "-u", "-c", "echo x")]
    [InlineData("-o", "pipefail", "-c", "echo x")]
    [InlineData("--norc", "-c", "echo x", "name", "arg")]
    [InlineData("-c", "exec 3>g")]                    // only redirects: the shell goes on
    [InlineData("-c", "exec 3>g 4<&0; f() { exec >&3; }; f; exec 3>&-")]
    [InlineData("-c", "exec {fd}>g; if true; then exec 2>&1; fi")]
    public void TryPlan_TakesWhatItModels(params string[] argv)
        => Assert.NotNull(NestedShell.TryPlan(argv, Path.GetTempPath(), expectingInput: false));

    [Fact]
    public void TryPlan_ProcessMode_LeavesEverythingToTheLauncher()
    {
        using var env = PsBash.Testing.ProcessEnv.Set(NestedShell.ModeVariable, "process");
        Assert.Null(NestedShell.TryPlan(["-c", "echo x"], Path.GetTempPath(), expectingInput: false));
    }

    [Fact]
    public void ExportedShellOpts_RunsInHost_AndAppliesOptions()
    {
        var (lines, inHost) = Run(
            "export SHELLOPTS; set -o pipefail; bash -c 'echo \"$SHELLOPTS\"' | tr : '\\n' | grep -c -x pipefail; set +o pipefail",
            "exported SHELLOPTS in nested host shell");
        Assert.Equal(["1"], lines);
        Assert.Equal(1, inHost);
    }

    [Fact]
    public void TryPlan_ExportedShellOpts_TakesSupported_LeavesUnsupportedToLauncher()
    {
        using (PsBash.Testing.ProcessEnv.Set("SHELLOPTS", "braceexpand:noglob:pipefail"))
            Assert.NotNull(NestedShell.TryPlan(["-c", "echo x"], Path.GetTempPath(), expectingInput: false));
        using (PsBash.Testing.ProcessEnv.Set("SHELLOPTS", "braceexpand:allexport"))
            Assert.Null(NestedShell.TryPlan(["-c", "echo x"], Path.GetTempPath(), expectingInput: false));
    }
}
