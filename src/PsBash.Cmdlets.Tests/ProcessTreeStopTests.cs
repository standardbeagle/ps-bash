using System.Diagnostics;
using PsBash.Testing;
using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// Stopping a child (Ctrl+C / pipeline stop / <c>timeout</c> / a budget) ends its WHOLE process tree, and the wait
/// never depends on an orphan closing a pipe (<c>docs/specs/stdio-messaging.md</c> §4.6). Each test runs a parent
/// that starts a grandchild holding the parent's stdout/stderr pipes, stops the parent, and asserts on the
/// grandchild's PID: gone after a stop, alive after a normal exit. No assertion measures elapsed time.
/// <para>
/// Hand-written asserts: process containment is ps-bash's own mechanism (Job Object / process group). What bash does
/// in each shape was read off the oracle (Ubuntu 24.04, coreutils timeout): <c>timeout</c> kills the foreground
/// process group including <c>&amp;</c> children and orphans, a <c>setsid</c> child survives, and a background child
/// survives its parent's normal exit.
/// </para>
/// <para>
/// Every held child lives <see cref="HoldSeconds"/>, far longer than the project's hang guard
/// (<see cref="HangGuard.Limit"/>), so a wait that ENDS inside the guard was ended by the stop: the child could not
/// have ended it by itself. That replaces elapsed-time bounds, which failed correct code at load average 58 (fleet
/// g45: <c>timeout 12</c> returned after 26.4 s against a 22 s bound). A <c>timeout</c> budget that ran out before the
/// grandchild even started tests nothing; it is run again with a doubled budget (<see cref="WithGrowingBudget"/>),
/// never failed. Guard: <see cref="Holds_OutlastTheHangGuard"/>.
/// </para>
/// </summary>
public class ProcessTreeStopTests : IClassFixture<SharedPwshFixture>
{
    /// <summary>How long every held child (the grandchild, the waiting parent, a survivor) lives unless stopped.</summary>
    private const int HoldSeconds = 3600;

    /// <summary>The first <c>timeout</c> budget tried: about two powershell.exe starts on an idle Windows machine.</summary>
    private static int FirstBudgetSeconds => OperatingSystem.IsWindows() ? 5 : 2;

    /// <summary>
    /// Runs <paramref name="attempt"/> with a <c>timeout</c> budget, doubling it while the budget ran out before the
    /// grandchild started (the attempt returns null then: inconclusive, not a failure), until the hang guard.
    /// </summary>
    private static T WithGrowingBudget<T>(Func<int, T?> attempt) where T : class
    {
        var guard = Stopwatch.StartNew();
        for (int budget = FirstBudgetSeconds; ; budget *= 2)
        {
            if (attempt(budget) is { } done) return done;
            Assert.True(guard.Elapsed < HangGuard.Limit, "the grandchild never started inside any budget; nothing was tested");
        }
    }

    /// <summary>Runs <paramref name="call"/> on a thread and returns its result; a hang fails at the hang guard.</summary>
    private static T Returns<T>(Func<T> call, string what)
    {
        var task = Task.Run(call);
        Assert.True(task.Wait(HangGuard.Limit), $"{what}: the call never returned");
        return task.Result;
    }

    /// <summary>The grandchild's pid, if it recorded one (only ever before the call returned: the tree is gone then).</summary>
    private static int? Recorded(Scenario s)
        => PublishedFile.TryRead(s.PidFile) is { } text && int.TryParse(text.Trim(), out var pid) ? pid : null;

    private readonly SharedPwshFixture _fixture;

    static ProcessTreeStopTests()
    {
        // A test run from a developer's terminal is that terminal's foreground job, where children deliberately
        // stay in the host's process group. These tests are about the contained case.
        ChildStdio.TerminalForegroundOverride = static () => false;
    }

    public ProcessTreeStopTests(SharedPwshFixture fixture) => _fixture = fixture;

    /// <summary>How the grandchild hangs off the parent we stop.</summary>
    public enum Shape
    {
        /// <summary>parent -> grandchild; the parent waits. Parent-pid links are intact.</summary>
        LiveParent,

        /// <summary>parent -> middle (exits at once) -> grandchild. The grandchild's parent is gone: a parent-pid walk cannot find it.</summary>
        Orphan,
    }

    private sealed class Scenario : IDisposable
    {
        public string Dir { get; }
        public string PidFile { get; }
        public ProcessStartInfo StartInfo { get; }

        /// <summary>A parent that starts a <see cref="HoldSeconds"/> grandchild sharing its stdout/stderr, writes the grandchild's pid to <see cref="PidFile"/>, and waits as long.</summary>
        /// <param name="survivorKeepsPipes">With <paramref name="parentExitsAtOnce"/>: the grandchild keeps the parent's stdout/stderr after the parent exits.</param>
        public Scenario(Shape shape, bool parentExitsAtOnce = false, bool grandchildDetaches = false, bool survivorKeepsPipes = false)
        {
            Dir = Path.Combine(Path.GetTempPath(), "ps-bash", "tree-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Dir);
            PidFile = Path.Combine(Dir, "grandchild.pid");
            StartInfo = new ProcessStartInfo { CreateNoWindow = true };
            if (OperatingSystem.IsWindows())
            {
                // powershell.exe (always present) can report the pid of what it starts; -NoNewWindow shares the std handles.
                string start = parentExitsAtOnce && !survivorKeepsPipes
                    ? $"$p = Start-Process ping -ArgumentList '-n','{HoldSeconds}','127.0.0.1' -WindowStyle Hidden -PassThru"
                    : $"$p = Start-Process ping -ArgumentList '-n','{HoldSeconds}','127.0.0.1' -NoNewWindow -PassThru";
                string record = "[IO.File]::WriteAllText('" + PidFile + ".tmp', [string]$p.Id); Move-Item -LiteralPath '" + PidFile + ".tmp' -Destination '" + PidFile + "'";
                string inner = Path.Combine(Dir, "inner.ps1");
                File.WriteAllText(inner, start + "\n" + record + "\n");
                string outer = Path.Combine(Dir, "outer.ps1");
                string wait = parentExitsAtOnce ? "" : $"Start-Sleep -Seconds {HoldSeconds}\n";
                File.WriteAllText(outer, shape == Shape.Orphan
                    ? "& powershell.exe -NoProfile -ExecutionPolicy Bypass -File '" + inner + "'\n" + wait
                    : start + "\n" + record + "\n" + wait);
                StartInfo.FileName = "powershell.exe";
                foreach (var a in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", outer }) StartInfo.ArgumentList.Add(a);
            }
            else
            {
                // `echo` is redirected; the sleep keeps the parent's stdout and stderr (the pipes we read).
                string record = "echo $! > \"$PIDFILE.tmp\"; mv \"$PIDFILE.tmp\" \"$PIDFILE\"";
                string hold = "sleep " + HoldSeconds;
                string sleeper = grandchildDetaches
                    ? "setsid sh -c 'echo $$ > \"$PIDFILE.tmp\"; mv \"$PIDFILE.tmp\" \"$PIDFILE\"; exec " + hold + "' >/dev/null 2>&1 &"
                    : parentExitsAtOnce && !survivorKeepsPipes ? hold + " >/dev/null 2>&1 & " + record : hold + " & " + record;
                string script = parentExitsAtOnce ? sleeper
                    : grandchildDetaches ? sleeper + " " + hold
                    : shape == Shape.Orphan ? "(" + sleeper + "); " + hold
                    : sleeper + "; wait";
                StartInfo.FileName = "/bin/sh";
                StartInfo.ArgumentList.Add("-c");
                StartInfo.ArgumentList.Add(script);
                StartInfo.Environment["PIDFILE"] = PidFile;
            }
        }

        /// <summary>Block until the grandchild's pid is on disk (it is running and holds the pipes), and return it.</summary>
        public int WaitForGrandchild()
        {
            string? text = PsBash.Testing.PublishedFile.ReadWhenReady(PidFile, HangGuard.Limit);
            Assert.True(text is not null, "the test parent never recorded its grandchild");
            return int.Parse(text!.Trim());
        }

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>The process must end (the kill is asynchronous on every OS); left alone it would run its whole hold.</summary>
    private static void AssertGone(int pid, string what)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            Assert.True(p.WaitForExit(HangGuard.Limit), $"{what} (pid {pid}) is still running after the stop");
        }
        catch (ArgumentException) { /* not running */ }
        catch (InvalidOperationException) { /* exited between the lookup and the wait */ }
    }

    /// <summary>End a grandchild a test left running ON PURPOSE (we started it; nothing else is ever touched).</summary>
    private static void EndOurGrandchild(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            p.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    /// <summary>Cancel <paramref name="stop"/> from a dedicated thread once the grandchild exists; returns when that happened.</summary>
    private static (Thread Thread, int[] Pid) StopWhenGrandchildRuns(Scenario s, CancellationTokenSource stop)
    {
        var pid = new int[1];
        var t = new Thread(() =>
        {
            try { pid[0] = s.WaitForGrandchild(); }
            finally { stop.Cancel(); }
        }) { IsBackground = true, Name = "tree-test stop" };
        t.Start();
        return (t, pid);
    }

    [Theory]
    [InlineData(Shape.LiveParent, false)]
    [InlineData(Shape.Orphan, false)]
    [InlineData(Shape.LiveParent, true)]
    [InlineData(Shape.Orphan, true)]
    public void RunChildProcess_Stop_EndsTheWholeTreeAndReturns(Shape shape, bool merged)
    {
        using var s = new Scenario(shape);
        using var stop = new CancellationTokenSource();
        var (thread, pid) = StopWhenGrandchildRuns(s, stop);

        // The parent waits a whole hold: the call returning at all means the stop ended the wait.
        var result = Returns(() => BashRuntime.RunChildProcess(s.StartInfo, BashRuntime.NoTimeLimit, null, stop.Token,
            merged ? ChildStdioMode.Merged : ChildStdioMode.Separate), "the stop did not end the wait");
        thread.Join();

        Assert.NotEqual(0, pid[0]);
        Assert.Equal(130, result.ExitCode);
        Assert.True(result.TimedOut);
        AssertGone(pid[0], "the grandchild");
    }

    [Fact]
    public void RunChildProcess_Budget_EndsAnOrphanedGrandchildToo()
    {
        var (result, pid) = WithGrowingBudget(budget =>
        {
            using var s = new Scenario(Shape.Orphan);
            var r = Returns(() => BashRuntime.RunChildProcess(s.StartInfo, TimeSpan.FromSeconds(budget)), "the budget did not end the wait");
            return Recorded(s) is int gc ? Tuple.Create(r, gc) : null;
        });

        Assert.Equal(124, result.ExitCode);
        AssertGone(pid, "the orphaned grandchild");
    }

    [Theory]
    [InlineData(Shape.LiveParent, false)]
    [InlineData(Shape.Orphan, false)]
    [InlineData(Shape.Orphan, true)]
    public void StreamingChild_Kill_EndsTheWholeTree(Shape shape, bool merged)
    {
        using var s = new Scenario(shape);
        var child = BashRuntime.StartChildProcessStreaming(s.StartInfo, keepStdinOpen: false,
            new ChildStdioMode(MergeStderr: merged));
        int pid;
        try
        {
            pid = s.WaitForGrandchild();
            Returns(() => { child.Kill(); child.Dispose(); return true; }, // what StopProcessing does
                "kill + dispose waited for a pipe the grandchild holds for its whole hold");
        }
        finally { child.Dispose(); }
        AssertGone(pid, "the grandchild");
    }

    [Fact]
    public void SpawnedChild_KillTree_LeavesNoMemberOfTheTreeRunning()
    {
        using var s = new Scenario(Shape.Orphan);
        using var child = ChildStdio.Start(s.StartInfo, ChildStdioMode.Separate);
        int grandchild = s.WaitForGrandchild();
        var before = child.TreePids();
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            Assert.Contains(grandchild, before); // the orphan is a member of the tree, by construction

        child.KillTree();

        Assert.True(child.WaitForExit(HangGuard.LimitMs), "the leader did not exit after KillTree");
        AssertGone(grandchild, "the orphaned grandchild");
        foreach (var pid in before) AssertGone(pid, "a tree member");
    }

    [Fact]
    public void SpawnedChild_DisposedWhileRunning_EndsTheTree()
    {
        using var s = new Scenario(Shape.LiveParent);
        var child = ChildStdio.Start(s.StartInfo, ChildStdioMode.Merged);
        int grandchild = s.WaitForGrandchild();

        child.Dispose();

        AssertGone(grandchild, "the grandchild of an abandoned child");
    }

    // bash: `sh -c 'server &'` leaves the server running after sh exits. A normal exit is not a stop.
    [Fact]
    public void RunChildProcess_NormalExit_LeavesABackgroundedGrandchildRunning()
    {
        using var s = new Scenario(Shape.LiveParent, parentExitsAtOnce: true);

        var result = BashRuntime.RunChildProcess(s.StartInfo, BashRuntime.NoTimeLimit, null, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        int grandchild = s.WaitForGrandchild();
        try { Assert.True(IsRunning(grandchild), "a background child must survive its parent's normal exit (bash parity)"); }
        finally { EndOurGrandchild(grandchild); }
    }

    // The child exits; what it left behind still holds the pipes. The call returns after a bounded grace, not when
    // the survivor ends (a whole hold), and disposing the child does not block on the survivor's pipe either.
    [Fact]
    public void RunChildProcess_ExitedParent_SurvivorHoldingThePipes_DoesNotHoldTheCall()
    {
        using var s = new Scenario(Shape.LiveParent, parentExitsAtOnce: true, survivorKeepsPipes: true);

        var result = Returns(() => BashRuntime.RunChildProcess(s.StartInfo, BashRuntime.NoTimeLimit, null, CancellationToken.None),
            "the survivor's pipe held the call");

        int survivor = s.WaitForGrandchild();
        try
        {
            Assert.Equal(0, result.ExitCode);
            Assert.True(IsRunning(survivor), "the survivor ended, so it no longer held the pipes; nothing was tested");
        }
        finally { EndOurGrandchild(survivor); }
    }

    // bash: a setsid child left the process group, so neither Ctrl+C nor `timeout` reaches it.
    [SkippableFact]
    public void RunChildProcess_Stop_SparesAChildThatDetachedWithSetsid()
    {
        Skip.If(OperatingSystem.IsWindows(), "setsid is POSIX; on Windows the counterpart is CREATE_BREAKAWAY_FROM_JOB (nohup's DetachedProcess)");
        Skip.IfNot(File.Exists("/usr/bin/setsid") || File.Exists("/bin/setsid"), "no setsid(1) on this host");
        using var s = new Scenario(Shape.LiveParent, grandchildDetaches: true);
        using var stop = new CancellationTokenSource();
        var (thread, pid) = StopWhenGrandchildRuns(s, stop);

        var result = BashRuntime.RunChildProcess(s.StartInfo, BashRuntime.NoTimeLimit, null, stop.Token);
        thread.Join();

        Assert.Equal(130, result.ExitCode);
        try { Assert.True(IsRunning(pid[0]), "a setsid child left the group and must survive the stop (bash parity)"); }
        finally { EndOurGrandchild(pid[0]); }
    }

    /// <summary>
    /// <c>timeout</c> hands the grandchild its pid file through the process environment (<c>PIDFILE</c>), so this
    /// case runs alone; the rest of the class stays parallel.
    /// </summary>
    [Collection(ProcessEnvironmentCollection.Name)]
    public class TimeoutEnvironmentTests : IClassFixture<SharedPwshFixture>
    {
        private readonly SharedPwshFixture _fixture;

        public TimeoutEnvironmentTests(SharedPwshFixture fixture) => _fixture = fixture;

        // `timeout 2>&1`: the program runs through Invoke-BashNative, i.e. the primitive; the budget ends the tree.
        [Fact]
        public void Timeout_BudgetEnds_TheOrphanedGrandchildIsGone()
        {
            string Quote(string a) => "'" + a.Replace("'", "''") + "'";
            var (result, pid) = WithGrowingBudget(budget =>
            {
                using var s = new Scenario(Shape.Orphan);
                var words = new List<string> { Quote(s.StartInfo.FileName) };
                foreach (var a in s.StartInfo.ArgumentList) words.Add(Quote(a));
                var pwsh = _fixture.AcquireFresh();
                CmdResult r;
                using (PsBash.Testing.ProcessEnv.Set("PIDFILE", s.PidFile))
                    r = Returns(() => CmdResult.Run(pwsh, $"Invoke-BashTimeout {budget} {string.Join(" ", words)} 2>&1"),
                        "timeout did not return at its budget");
                return Recorded(s) is int gc ? Tuple.Create(r, gc) : null;
            });

            result.AssertFailed(124, "");
            AssertGone(pid, "the orphaned grandchild of a timed-out command");
        }
    }

    // "The wait ended inside the hang guard" proves the stop ended it only if no held child could end it first: every
    // hold outlasts twice the guard (a growing budget's attempts included).
    [Fact]
    public void Holds_OutlastTheHangGuard()
    {
        Assert.True(TimeSpan.FromSeconds(HoldSeconds) >= 2 * HangGuard.Limit,
            $"a held child ({HoldSeconds}s) must outlast twice the hang guard ({HangGuard.Limit}), or its own end reads as the stop");
    }
}
