using System.Diagnostics;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Shell.Tests;

/// <summary>
/// No input may crash the shared host. A ps-bash daemon serves every command of a session; when bash
/// input killed it, every concurrent command on it died too and the launcher could only say
/// "connection reset". These run against a PRIVATE daemon endpoint, so a regression fails an
/// assertion here instead of taking down anything else.
/// </summary>
[Trait("Category", "Spawn")]
public class HostRobustnessTests
{
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(60);

    private static string Rep(string s, int n) => string.Concat(Enumerable.Repeat(s, n));

    /// <summary>`((1+1…+1)+1…+1)…`: <paramref name="groups"/> nested parens, each a left-deep run of <paramref name="terms"/>.</summary>
    private static string LeftDeepInParens(int groups, int terms)
    {
        string run = Rep("+1", terms), s = "1" + run;
        for (int g = 1; g < groups; g++) s = "(" + s + ")" + run;
        return s;
    }

    private static string DeepPayload(string shape) => shape switch
    {
        "cmdsub" => "echo " + Rep("$(echo ", 5000) + "x" + Rep(")", 5000),
        "arith" => "echo $((" + Rep("(", 5000) + "1" + Rep(")", 5000) + "))",
        "param" => "echo " + Rep("${x:-", 5000) + "d" + Rep("}", 5000),
        "if" => Rep("if true; then ", 5000) + "echo deep; " + Rep("fi; ", 5000),
        "subshell" => Rep("( ", 5000) + "echo s" + Rep(" )", 5000),
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    // Before NestingGuard each of these overflowed the stack INSIDE the host (eval/source run the
    // transpiler there): the daemon died (no exit line in its log), and the launcher crashed with
    // "Unhandled exception … host process exited".
    [SkippableTheory]
    [InlineData("cmdsub", "eval")]
    [InlineData("arith", "eval")]
    [InlineData("param", "eval")]
    [InlineData("if", "source")]
    [InlineData("subshell", "source")]
    public async Task DeepNestingTranspiledInHost_FailsOnlyThatCommand_HostAndOtherSessionSurvive(string shape, string via)
    {
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        var dir = Path.Combine(Path.GetTempPath(), "ps-bash", "robust-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var endpoint = PsBashTestProcess.CreateEndpoint();
        try
        {
            var payload = Path.Combine(dir, "deep.sh");
            await File.WriteAllTextAsync(payload, DeepPayload(shape));
            var p = payload.Replace('\\', '/');

            var (warmExit, _, _) = await RunAsync(endpoint, "-c", "echo warm");
            Assert.Equal(0, warmExit);
            int hostPid = ReadHostPid(endpoint);

            var otherBegun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var other = RunAsync(endpoint, new[] { "-c", "echo begun; sleep 8; echo other-ok" }, "begun", otherBegun);
            await otherBegun.Task.WaitAsync(Step); // the other session is running on the host now

            string cmd = via == "eval"
                ? $"eval \"$(cat '{p}')\"; echo \"rc=$?\""
                : $"source '{p}'; echo \"rc=$?\"";
            var (exit, stdout, stderr) = await RunAsync(endpoint, "-c", cmd);

            Assert.Contains("nesting too deep", stderr);
            Assert.DoesNotContain("Unhandled exception", stderr);
            Assert.Contains("rc=", stdout);         // the failure ended that statement, not the script
            Assert.NotEqual(125, exit);

            var (otherExit, otherOut, _) = await other;
            Assert.Equal(0, otherExit);
            Assert.Contains("other-ok", otherOut);  // the concurrent session on the same host finished

            Assert.True(IsAlive(hostPid), $"host pid {hostPid} died");
            var (afterExit, afterOut, _) = await RunAsync(endpoint, "-c", "echo alive");
            Assert.Equal(0, afterExit);
            Assert.Contains("alive", afterOut);
            Assert.Equal(hostPid, ReadHostPid(endpoint)); // served by the SAME host, not a respawn
        }
        finally
        {
            KillHost(endpoint);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // Evaluated at RUN time inside the host, not by the transpiler:
    //  - `kill -9 $$`: $$ is the shared host's pid, and Process.Kill on it ended every session.
    //    bash's outcome — the script dies of the signal (137) — now applies to that command only.
    //  - `[ \( \( … x \) \) ]` / a long -o chain: the test evaluator recursed per level/operator on
    //    the host's pipeline thread and overflowed.
    //  - `$(( $e ))` with a deep expression in $e: the runtime arithmetic parser, same.
    [SkippableTheory]
    [InlineData("kill-self", "kill -9 $$; echo after", "137", null)]
    //  - `sh -c "kill -USR1 $$"`: the nested shell runs in ANOTHER host, so $$ was not its own pid and
    //    `kill` hard-killed the enclosing shared host. A ps-bash host is never hard-killed by `kill`: the
    //    signal is a message to the command that host runs (background-jobs.md §13), so the enclosing
    //    script dies of it as in bash (USR1 138, KILL 137) and the host lives on.
    [InlineData("kill-enclosing-usr1", "sh -c \"kill -USR1 $$\"; echo after=$?", "138", null)]
    [InlineData("kill-enclosing-9", "sh -c \"kill -9 $$\"; echo after=$?", "137", null)]
    // rc is 1, not bash's 2: every ps-bash `test` syntax error returns 1 today (a separate parity gap).
    [InlineData("test-paren", "@TESTPAREN", "rc=", "too deeply nested")]
    // 50,000 operands: emitted as a PowerShell -or chain, PowerShell's own compiler overflowed its
    // pipeline thread (VariableAnalysis.VisitBinaryExpression) and the host died; now a parse error.
    [InlineData("test-or-chain", "@TESTOR", null, "test expression too long")]
    // Survival only: bash has no nesting limit here (20000 levels crash it, exit 139). ps-bash reports a recursion error,
    // which like bash's own (`a=a; $((a))`) drops the rest of the line, so the status is echoed on the next line.
    [InlineData("arith-runtime", "@ARITH", "rc=1", null)]
    // A deep TREE from a shallow parse: a left-deep 1+1+… run inside nested parens (~32000 nodes deep) and a 1000-deep
    // 1**1**… chain. The evaluator recursed over it with no stack probe after the parse's large-stack retry (bash: 32001
    // and 1). Survival: the value, or the clean out-of-stack error, and the next line runs.
    [InlineData("arith-deep-tree", "@ARITHTREE", "rc=", null)]
    public async Task RuntimeHostileInput_FailsOnlyThatCommand_HostSurvives(string name, string script, string? expectOut, string? expectErr)
    {
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        var dir = Path.Combine(Path.GetTempPath(), "ps-bash", "robust-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var endpoint = PsBashTestProcess.CreateEndpoint();
        try
        {
            string body = script switch
            {
                // 3000: under the 8192-word breadth cap (so it reaches the RUNTIME evaluator) yet far deeper
                // than the evaluator's nesting bound.
                "@TESTPAREN" => "[ " + Rep("\\( ", 3000) + "x" + Rep(" \\)", 3000) + " ]; echo rc=$?",
                "@TESTOR" => "[ " + Rep("a -o ", 50000) + "a ]; echo rc=$?",
                "@ARITH" => "e='" + Rep("(", 20000) + "1" + Rep(")", 20000) + "'; echo $(( $e ))\necho rc=$?",
                "@ARITHTREE" => "e='" + LeftDeepInParens(8, 4000) + "'; echo $(( $e ))\np='" + Rep("1**", 1000) + "1'; echo $((p))\necho rc=$?",
                _ => script,
            };
            var file = Path.Combine(dir, name + ".sh");
            await File.WriteAllTextAsync(file, body + "\n");

            var (warmExit, _, _) = await RunAsync(endpoint, "-c", "echo warm");
            Assert.Equal(0, warmExit);
            int hostPid = ReadHostPid(endpoint);

            var (exit, stdout, stderr) = await RunAsync(endpoint, file);
            Assert.DoesNotContain("Unhandled exception", stderr);
            if (name.StartsWith("kill-", StringComparison.Ordinal))
            {
                Assert.Equal(int.Parse(expectOut!), exit);   // bash: the script dies of the signal, 128+N
                Assert.DoesNotContain("after", stdout);
            }
            else if (expectOut is not null)
            {
                Assert.Contains(expectOut, stdout);   // the failure ended that statement only
            }
            if (expectErr is not null) Assert.Contains(expectErr, stderr);

            Assert.True(IsAlive(hostPid), $"host pid {hostPid} died");
            var (afterExit, afterOut, _) = await RunAsync(endpoint, "-c", "echo alive");
            Assert.Equal(0, afterExit);
            Assert.Contains("alive", afterOut);
            Assert.Equal(hostPid, ReadHostPid(endpoint));
        }
        finally
        {
            KillHost(endpoint);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // PowerShell creates folders under HOME when a runspace opens, and only gets over "access denied". REGRESSION (since
    // 0.15.8): with a HOME that fails in another way (macOS: /nonexistent on the read-only root) no command ran at all.
    // Under a plain file every system fails like that. bash runs the command, and HOME is what the caller set.
    [SkippableFact]
    public async Task HomeThatCannotBeCreated_TheCommandRuns_AndSeesHomeAsGiven()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX-only: on Windows PowerShell does not use HOME for its folders");
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        var file = Path.Combine(Path.GetTempPath(), "psb-home-" + Guid.NewGuid().ToString("N")[..8]);
        await File.WriteAllTextAsync(file, "a file, not a folder");
        var endpoint = PsBashTestProcess.CreateEndpoint();
        var temp = Directory.CreateTempSubdirectory("psb-h-").FullName;
        // A runtime directory of the test's own, so that what the host leaves there can be looked at.
        var env = new Dictionary<string, string?>
        {
            ["HOME"] = file + "/home", ["XDG_CACHE_HOME"] = null, ["XDG_DATA_HOME"] = null,
            ["TMPDIR"] = temp, ["XDG_RUNTIME_DIR"] = null, ["PSBASH_HOST_IDLE_SECS"] = "5",
        };
        string[] PrivateHomes() => Directory.GetDirectories(temp, "home-*", SearchOption.AllDirectories);
        try
        {
            var (exit, stdout, stderr) = await RunAsync(endpoint, new[] { "-c", "printf '%s\\n' \"$HOME\"; sh -c 'printf \"%s\\n\" \"$HOME\"'" }, null, null, env);
            Assert.True(exit == 0, stderr);
            Assert.Equal(new[] { file + "/home", file + "/home" }, stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            Assert.Equal("a file, not a folder", await File.ReadAllTextAsync(file));

            // While a host runs, its folder is the user's alone; when the host ends, the folder goes.
            int host = ReadHostPid(endpoint);
#pragma warning disable CA1416 // skipped on Windows above
            var homes = PrivateHomes(); // the nested shell may have started a host of its own, with a folder of its own
            Assert.Contains("home-" + host, homes.Select(Path.GetFileName));
            foreach (var home in homes)
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(home));
#pragma warning restore CA1416
            Assert.True(PsBash.Testing.HangGuard.SpinUntil(() => !IsAlive(host)), "the idle host did not end");
            Assert.True(PsBash.Testing.HangGuard.SpinUntil(() => PrivateHomes().Length == 0), "left behind: " + string.Join(", ", PrivateHomes()));
        }
        finally
        {
            KillHost(endpoint);
            File.Delete(file);
            try { Directory.Delete(temp, recursive: true); } catch { /* best effort */ }
        }
    }

    // REGRESSION (0.15.7 to 0.15.12): the spare runspaces for the next commands opened with the HOME of the caller before. After a
    // few commands with a HOME that cannot be created, every other caller's command failed with "worker failure". One bad
    // command is not enough to see it: the spares opened before it are used up first.
    [SkippableFact]
    public async Task ACallersUnusableHome_DoesNotFailTheNextCallers()
    {
        Skip.If(OperatingSystem.IsWindows(), "POSIX-only: on Windows PowerShell does not use HOME for its folders");
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        var file = Path.Combine(Path.GetTempPath(), "psb-home-" + Guid.NewGuid().ToString("N")[..8]);
        await File.WriteAllTextAsync(file, "a file, not a folder");
        var endpoint = PsBashTestProcess.CreateEndpoint();
        var bad = new Dictionary<string, string?>
        {
            ["HOME"] = file + "/home", ["XDG_CACHE_HOME"] = null, ["XDG_DATA_HOME"] = null,
        };
        try
        {
            var (warmExit, _, _) = await RunAsync(endpoint, "-c", "echo warm"); // the host starts with good folders
            Assert.Equal(0, warmExit);
            int hostPid = ReadHostPid(endpoint);
            for (var i = 0; i < 4; i++)
            {
                var (exit, stdout, stderr) = await RunAsync(endpoint, new[] { "-c", "printf '%s\\n' \"$HOME\"" }, null, null, bad);
                Assert.True(exit == 0, $"bad caller, call {i + 1}: {stderr}");
                Assert.Equal(file + "/home", stdout.Trim());
            }
            for (var i = 0; i < 6; i++)
            {
                var (exit, stdout, stderr) = await RunAsync(endpoint, "-c", "echo ok");
                Assert.True(exit == 0, $"good caller, call {i + 1}: {stderr}");
                Assert.Equal("ok", stdout.Trim());
                Assert.Equal("", stderr);
            }
            Assert.Equal(hostPid, ReadHostPid(endpoint)); // all of it on the one shared host
        }
        finally
        {
            KillHost(endpoint);
            File.Delete(file);
        }
    }

    // The same with the temporary folder: PowerShell's Temp: drive is made when a runspace opens, so a later command had the
    // folder of the caller before it, and "The specified drive root ... does not exist" on its output when that was gone.
    [SkippableFact]
    public async Task ACallersTempFolder_IsNotTheNextCallersTempDrive()
    {
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        var theirs = Directory.CreateTempSubdirectory("psb-theirs-").FullName;
        var endpoint = PsBashTestProcess.CreateEndpoint();
        var name = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";
        try
        {
            var (warmExit, _, _) = await RunAsync(endpoint, "-c", "echo warm");
            Assert.Equal(0, warmExit);
            int hostPid = ReadHostPid(endpoint);
            for (var i = 0; i < 4; i++)
            {
                var (exit, _, stderr) = await RunAsync(endpoint, new[] { "-c", "echo theirs" }, null, null, new Dictionary<string, string?> { [name] = theirs });
                Assert.True(exit == 0, stderr);
            }
            for (var i = 0; i < 4; i++)
            {
                var (exit, stdout, stderr) = await RunAsync(endpoint, "-c", "(Get-PSDrive Temp).Root");
                Assert.True(exit == 0, stderr);
                Assert.NotEqual("", stdout.Trim());
                Assert.DoesNotContain(Path.GetFileName(theirs), stdout);
                Assert.Equal("", stderr);
            }
            Assert.Equal(hostPid, ReadHostPid(endpoint));
        }
        finally
        {
            KillHost(endpoint);
            try { Directory.Delete(theirs, recursive: true); } catch { /* best effort */ }
        }
    }

    // `yes | sort` buffers without bound inside the shared host (~1 GB/min): left alone it ends in an
    // OutOfMemory crash of every session. Past the host's limit the COMMAND is stopped instead.
    [SkippableFact]
    public async Task UnboundedMemoryCommand_IsStoppedAtTheLimit_HostSurvives()
    {
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        var endpoint = PsBashTestProcess.CreateEndpoint();
        // An idle host is ~70 MB private; 500 MB leaves margin yet trips within seconds.
        var env = new Dictionary<string, string?> { ["PSBASH_HOST_MAX_MB"] = "500" };
        try
        {
            var (warmExit, _, _) = await RunAsync(endpoint, new[] { "-c", "echo warm" }, null, null, env);
            Assert.Equal(0, warmExit);
            int hostPid = ReadHostPid(endpoint);

            // Growth rate depends on machine load (≈15 MB/s idle): allow for a slow box.
            var (exit, _, stderr) = await RunAsync(endpoint, new[] { "-c", "yes | sort | head -n1" }, null, null, env,
                timeout: TimeSpan.FromSeconds(180));
            Assert.Equal(137, exit);
            Assert.Contains("exceeded its memory limit", stderr);

            Assert.True(IsAlive(hostPid), $"host pid {hostPid} died");
            var (afterExit, afterOut, _) = await RunAsync(endpoint, new[] { "-c", "echo alive" }, null, null, env);
            Assert.Equal(0, afterExit);
            Assert.Contains("alive", afterOut);
            Assert.Equal(hostPid, ReadHostPid(endpoint));
        }
        finally { KillHost(endpoint); }
    }

    // A host that dies mid-command (here: killed externally) must surface as ONE diagnostic line
    // naming the host pid, exit 125 — for script files too. The .sh path ran the command without the
    // launcher's failure mapping, so it crashed with "Unhandled exception. System.IO.IOException".
    [SkippableTheory]
    [InlineData("script")]
    [InlineData("-c")]
    public async Task HostKilledMidCommand_OneLineDiagnosticNamingHostExit_Exit125(string mode)
    {
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");
        var dir = Path.Combine(Path.GetTempPath(), "ps-bash", "robust-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var endpoint = PsBashTestProcess.CreateEndpoint();
        try
        {
            var (warmExit, _, _) = await RunAsync(endpoint, "-c", "echo warm");
            Assert.Equal(0, warmExit);
            int hostPid = ReadHostPid(endpoint);

            var script = Path.Combine(dir, "long.sh");
            const string body = "echo \"on host $$\"; echo started; sleep 30; echo never"; // $$ is the pid of the host that runs it
            await File.WriteAllTextAsync(script, body + "\n");
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // The command has to run on the host whose pid was read. A launcher that finds that host still busy (the
            // warm-up's launcher can be gone before the host has let go of its command) moves to a second host after
            // PSBASH_EXEC_SPILL_MS, 250 ms by default; the kill below then hits a host that runs nothing, and the command
            // ends with exit 0. This launcher waits for the first host instead.
            var env = new Dictionary<string, string?> { ["PSBASH_EXEC_SPILL_MS"] = ((int)Step.TotalMilliseconds).ToString() };
            var clock = Stopwatch.StartNew();
            var run = RunAsync(endpoint, mode == "script" ? new[] { script } : new[] { "-c", body }, "started", started, env);
            await started.Task.WaitAsync(Step + TimeSpan.FromSeconds(10)); // the command is executing on the host
            var startedAfter = clock.ElapsedMilliseconds;
            using (var host = Process.GetProcessById(hostPid)) host.Kill();

            var (exit, stdout, stderr) = await run;
            Assert.True(exit == 125, $"exit {exit}, not 125. Killed host: pid {hostPid}; the command names its own host below. " +
                $"Started after {startedAfter} ms, ended after {clock.ElapsedMilliseconds} ms.\nstdout:\n{stdout}\nstderr:\n{stderr}");
            Assert.DoesNotContain("Unhandled exception", stderr);
            Assert.DoesNotContain("   at ", stderr);  // no stack trace
            Assert.Contains($"host process (pid {hostPid}) exited", stderr);
            Assert.DoesNotContain("never", stdout);
        }
        finally
        {
            KillHost(endpoint);
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static Task<(int Exit, string Stdout, string Stderr)> RunAsync(string endpoint, params string[] args)
        => RunAsync(endpoint, args, marker: null, onMarker: null);

    /// <summary>Run the launcher to exit. When <paramref name="marker"/> is given,
    /// <paramref name="onMarker"/> completes as soon as a stdout line equals it — a condition wait,
    /// never a fixed delay.</summary>
    private static async Task<(int Exit, string Stdout, string Stderr)> RunAsync(
        string endpoint, string[] args, string? marker, TaskCompletionSource? onMarker,
        IReadOnlyDictionary<string, string?>? env = null, TimeSpan? timeout = null)
    {
        var limit = timeout ?? Step;
        var psi = PsBashTestProcess.Create(args, env: env, ipcEndpoint: endpoint);
        psi.RedirectStandardOutput = true; psi.StandardOutputEncoding ??= System.Text.Encoding.UTF8;
        psi.RedirectStandardError = true; psi.StandardErrorEncoding ??= System.Text.Encoding.UTF8;
        psi.RedirectStandardInput = true;
        psi.UseShellExecute = false;
        using var proc = new Process { StartInfo = psi };
        var stdout = new System.Text.StringBuilder();
        var stderr = new System.Text.StringBuilder();
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (stdout) stdout.AppendLine(e.Data);
            if (marker is not null && e.Data.Trim() == marker) onMarker?.TrySetResult();
        };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
        proc.Start();
        proc.StandardInput.Close();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        using var cts = new CancellationTokenSource(limit);
        try { await proc.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            string output;
            lock (stdout) lock (stderr) output = $"\nstdout:\n{stdout}\nstderr:\n{stderr}";
            var late = new TimeoutException($"ps-bash {string.Join(' ', args)} did not exit within {limit.TotalSeconds}s{output}");
            onMarker?.TrySetException(late); // whoever waits for the marker sees why it never came
            throw late;
        }
        proc.WaitForExit(); // drain the async readers
        onMarker?.TrySetException(new InvalidOperationException($"'{marker}' never appeared on stdout"));
        lock (stdout) lock (stderr) return (proc.ExitCode, stdout.ToString(), stderr.ToString());
    }

    private static int ReadHostPid(string endpoint)
    {
        var colon = endpoint.IndexOf(':');
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var pid = HostMetadata.TryRead(endpoint[..colon], endpoint[(colon + 1)..])?.Pid;
            if (pid is > 0) return pid.Value;
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("host sidecar never appeared");
            Thread.Sleep(50);
        }
    }

    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static void KillHost(string endpoint)
    {
        var colon = endpoint.IndexOf(':');
        var pid = HostMetadata.TryRead(endpoint[..colon], endpoint[(colon + 1)..])?.Pid;
        if (pid is > 0)
        {
            try { using var p = Process.GetProcessById(pid.Value); p.Kill(entireProcessTree: true); } catch { }
        }
    }
}
