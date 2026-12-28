using System.Collections.Generic;
using System.Diagnostics;
using PsBash.Shell;
using Xunit;

namespace PsBash.Shell.Tests;

[Trait("Category", "Integration")]
public class ProgramEndToEndTests
{
    [SkippableTheory]
    [InlineData("-e|false; echo status=$?|", 1)]
    [InlineData("-u|echo ${nope}x; echo after|", 127)]
    public async Task ShellOptionFlags_ApplyToTheCommandString(string spec, int expectedCode)
    {
        var parts = spec.Split('|');
        var (code, output, _) = await RunShellAsync(parts[0], "-c", parts[1]);
        Assert.Equal(expectedCode, code);
        Assert.DoesNotContain("status=", output);
        Assert.DoesNotContain("after", output);
    }

    // Oracle: `bash -n -c 'echo x'` prints nothing, status 0; `bash -n -c 'if then'` is a syntax error, status 2;
    // `bash -c -e 'false; echo ce'` stops at false (status 1).
    [SkippableTheory]
    [InlineData(new[] { "-n", "-c", "echo should-not-run" }, 0, "")]
    [InlineData(new[] { "-n", "-c", "if then" }, 2, "")]
    [InlineData(new[] { "-c", "-e", "false; echo ce" }, 1, "")]
    [InlineData(new[] { "-x", "-c", "echo traced" }, 0, "traced")]
    public async Task SetOptionFlags_NoExecAndAfterC(string[] argv, int expectedCode, string expectedOut)
    {
        var (code, output, error) = await RunShellAsync(argv);
        Assert.Equal(expectedCode, code);
        Assert.Equal(expectedOut, output.Trim());
        if (argv[0] == "-x") Assert.Contains("+ echo traced", error);
    }

    [SkippableFact]
    public async Task OptionName_O_NullglobApplies()
    {
        var (code, output, _) = await RunShellAsync("-O", "nullglob", "-c", "echo foo *.nonexistent bar");
        Assert.Equal(0, code);
        Assert.Equal("foo bar", output.Trim());
    }

    [SkippableFact]
    public async Task ShellOptionFlags_WithNothingToRun_AreRefused()
    {
        var (code, _, error) = await RunShellAsync("-e");
        Assert.Equal(2, code);
        Assert.Contains("only supported together with -c, -s or a script file", error);
    }

    // Oracle: `bash -e s.sh` (s.sh: false; echo after) stops at false, status 1; `bash -x s.sh` traces to stderr.
    [SkippableFact]
    public async Task ShellOptionFlags_ApplyToAScriptFile()
    {
        var dir = Directory.CreateTempSubdirectory("psbash-opt-");
        try
        {
            var script = Path.Combine(dir.FullName, "s.sh");
            await File.WriteAllTextAsync(script, "echo first\nfalse\necho after\n");
            var (code, output, _) = await RunShellAsync("-e", script);
            Assert.Equal(1, code);
            Assert.Equal("first", output.Trim());
            var (xcode, xout, xerr) = await RunShellAsync("-x", "-", script);
            Assert.Equal(0, xcode);
            Assert.Contains("+ echo first", xerr);
            Assert.Contains("after", xout);
        }
        finally { dir.Delete(recursive: true); }
    }

    [SkippableTheory]
    [InlineData("-C")]
    [InlineData("--unknown-option")]
    public async Task UnsupportedLauncherOption_RefusesBeforeRunningCommand(string option)
    {
        var (code, output, error) = await RunShellAsync(option, "-c", "echo unsafe");
        Assert.Equal(2, code);
        Assert.DoesNotContain("unsafe", output);
        Assert.Contains("unsupported option", error);
    }

    [SkippableFact]
    public async Task MissingCommandArgument_ReportsUsageError()
    {
        var (code, output, error) = await RunShellAsync("-c");
        Assert.Equal(2, code);
        Assert.Empty(output);
        Assert.Contains("requires an argument", error);
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnsupportedSafetyOption_DoesNotFallBackToPowerShell(bool stdin)
    {
        const string script = "set -b; Write-Output 'unsafe'"; // -u and -o posix are supported now; -b is not
        var (code, output, error) = stdin
            ? await RunShellWithStdinAsync(script, "-s")
            : await RunShellAsync("-c", script);
        Assert.Equal(2, code);
        Assert.DoesNotContain("unsafe", output);
        Assert.Contains("not supported", error);
    }

    private static readonly string IpcEndpoint = PsBashTestProcess.CreateEndpoint();

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TruncatedGzipInput_IsRejectedWithoutDeletingSourceOrReplacingOutput(bool force, bool concatenated)
    {
        // Exercise the owned host's startup policy in a fresh process, rather than
        // this xUnit process's already-initialized compression implementation.
        var root = Path.Combine(Path.GetTempPath(), "psb-gzip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var plain = Path.Combine(root, "payload.txt");
        var archive = plain + ".gz";
        try
        {
            using var compressed = new MemoryStream();
            using (var gzip = new System.IO.Compression.GZipStream(compressed,
                       System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
                gzip.Write("new payload"u8);
            if (concatenated)
            {
                using var second = new System.IO.Compression.GZipStream(compressed,
                    System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true);
                second.Write("second member"u8);
            }
            var truncated = compressed.ToArray()[..^4];
            File.WriteAllBytes(archive, truncated);
            if (force) File.WriteAllText(plain, "valuable original");
            var command = $"gzip -d {(force ? "-f " : "")}'{archive.Replace("\\", "/")}'";
            var psi = PsBashTestProcess.Create(["-c", command]);
            var (code, _, error) = await ProcessRunHelper.RunAsync(psi);

            Assert.Equal(1, code);
            Assert.NotEmpty(error);
            Assert.Equal(truncated, File.ReadAllBytes(archive));
            if (force) Assert.Equal("valuable original", File.ReadAllText(plain));
            else Assert.False(File.Exists(plain));
            Assert.DoesNotContain(Directory.GetFiles(root), path => Path.GetFileName(path).StartsWith(".psbash-gzip-"));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [SkippableFact]
    public async Task CompleteConcatenatedGzipMembers_StillDecodeWithStrictValidation()
    {
        var archive = Path.Combine(Path.GetTempPath(), "psb-gzip-" + Guid.NewGuid().ToString("N") + ".gz");
        try
        {
            using var compressed = new MemoryStream();
            foreach (var text in new[] { "first member", "second member" })
            {
                using var gzip = new System.IO.Compression.GZipStream(compressed,
                    System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true);
                gzip.Write(System.Text.Encoding.UTF8.GetBytes(text));
            }
            var bytes = compressed.ToArray();
            File.WriteAllBytes(archive, bytes);
            var psi = PsBashTestProcess.Create(["-c", $"gzip -dc '{archive.Replace("\\", "/")}'"]);
            var (code, output, error) = await ProcessRunHelper.RunAsync(psi);
            Assert.Equal(0, code);
            Assert.Empty(error);
            Assert.Equal("first membersecond member", output);
            Assert.Equal(bytes, File.ReadAllBytes(archive));
        }
        finally { File.Delete(archive); }
    }

    [SkippableTheory]
    [InlineData("set '-e'")]
    [InlineData("set -o 'errexit'")]
    [InlineData("set -'e'")]
    public async Task QuotedErrexitOption_StillStopsAfterFailingCmdlet(string enable)
    {
        var (code, output, _) = await RunShellAsync("-c", enable + "; cat /__psbash_missing_errexit_file 2>/dev/null; echo unsafe");
        Assert.Equal(1, code);
        Assert.DoesNotContain("unsafe", output);
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunShellAsync(
        params string[] arguments)
        => RunShellAsync(arguments, timeout: null);

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunShellAsync(
        string[] arguments,
        TimeSpan? timeout)
    {
        var psi = BuildPsi(arguments);
        return ProcessRunHelper.RunAsync(psi, stdinContent: null, timeout: timeout);
    }

    private static Task<(int ExitCode, string Stdout, string Stderr)> RunShellWithStdinAsync(
        string stdinContent, params string[] arguments)
    {
        var psi = BuildPsi(arguments);
        return ProcessRunHelper.RunAsync(psi, stdinContent: stdinContent);
    }

    private static ProcessStartInfo BuildPsi(string[] arguments)
        => PsBashTestProcess.Create(arguments, ipcEndpoint: IpcEndpoint);

    [SkippableFact]
    public async Task Command_WriteHostHello_OutputsHelloAndExitsZero()
    {

        var (exitCode, stdout, _) = await RunShellAsync("-c", "Write-Host hello");

        Assert.Equal(0, exitCode);
        Assert.Contains("hello", stdout);
    }

    // A script that does not PARSE (here raw PowerShell with a stray `)`; a stray `}` is an ordinary
    // argument word in bash, so it parses — the launcher's
    // PowerShell fallback hands it to the host as-is, the same shape an emitter bug produces)
    // runs nothing. It must never end quietly: stderr names the parse error and the exit status
    // is 2, like a bash syntax error. Covers -c and stdin, daemon (shared host) and
    // per-invocation hosts.
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task UnparseableScript_ReportsParseErrorOnStderr_ExitsTwo(bool perInvocation, bool viaStdin)
    {
        const string script = "Get-Date; Write-Output 'before' )";
        var env = perInvocation
            ? new Dictionary<string, string?> { ["PSBASH_PER_INVOCATION"] = "1" }
            : null;
        var psi = viaStdin
            ? PsBashTestProcess.Create(["-s"], workingDirectory: null, env, ipcEndpoint: perInvocation ? null : IpcEndpoint)
            : PsBashTestProcess.Create(["-c", script], workingDirectory: null, env, ipcEndpoint: perInvocation ? null : IpcEndpoint);

        var (exitCode, stdout, stderr) = await ProcessRunHelper.RunAsync(
            psi, stdinContent: viaStdin ? script : null, timeout: TimeSpan.FromSeconds(60));

        Assert.Contains("parse error", stderr);
        Assert.Equal(2, exitCode);
        Assert.DoesNotContain("before", stdout);
    }

    [SkippableFact]
    public async Task ScriptFileWithSyntaxError_ReportsParseErrorOnStderr_ExitsTwo()
    {
        var file = Path.Combine(Path.GetTempPath(), $"psb_syntax_{Guid.NewGuid():N}.sh");
        File.WriteAllText(file, "echo before\nif true; then\n");
        try
        {
            var (exitCode, stdout, stderr) = await RunShellAsync(file);

            Assert.Contains("parse error", stderr);
            Assert.Equal(2, exitCode);
            // Like bash, which reads a script a command at a time: the lines above the error have already run.
            Assert.Equal("before\n", stdout.Replace("\r\n", "\n"));
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    [SkippableFact]
    public async Task Command_PowerShellKeyword_IsAnUnknownCommandLikeInBash()
    {
        // `throw` is a PowerShell keyword, not a bash word: bash looks it up as a command and fails with 127.
        var (exitCode, stdout, stderr) = await RunShellAsync("-c", "throw 'deliberate failure'; echo st=$?");

        Assert.Equal(0, exitCode);
        Assert.Equal("st=127\n", stdout.Replace("\r\n", "\n"));
        Assert.Contains("throw: command not found", stderr);
    }

    // R04 (01M37WN0F4QPXGZMBH51CVHYVE): a single output line over the IPC frame
    // cap used to make the reader throw IOException, which IpcWorker treated as a
    // retryable transport reset — re-running the whole command (side effect twice)
    // and exiting 125 with no output. The command below writes a side-effect
    // counter AND emits one >1 MB line, so it proves both: the line round-trips
    // and the command ran exactly once.
    [SkippableFact]
    public async Task Command_OutputLineOverOneMegabyte_RunsOnceAndRoundTrips()
    {
        var side = Path.Combine(Path.GetTempPath(), $"ps-bash-bigline-{Guid.NewGuid():N}.txt");
        var escaped = side.Replace("\\", "/");
        try
        {
            var (exitCode, stdout, stderr) = await RunShellAsync(
                new[] { "-c", $"echo run >> '{escaped}'; printf '%0900000d\\n' 0" },
                TimeSpan.FromSeconds(60));

            Assert.Equal(0, exitCode);
            var counter = File.ReadAllLines(side);
            Assert.Single(counter);
            var body = stdout.TrimEnd('\r', '\n');
            Assert.Equal(900000, body.Length);
            Assert.All(body.ToCharArray(), c => Assert.Equal('0', c));
        }
        finally
        {
            try { File.Delete(side); } catch { /* best effort */ }
        }
    }

    // Regression: a host that cannot start (or hangs) must surface a one-line
    // "ps-bash:" diagnostic and a defined exit code — never an unhandled-exception
    // managed stack trace with exit 82, which is what an embedding parent (the
    // Claude Code Bash tool) saw when ps-bash served as its shell and the host
    // wedged. We force the failure deterministically by pointing PSBASH_HOST at a
    // binary that does not exist on a fresh isolated endpoint (no host can serve),
    // so StartAsync throws HostUnavailableException, which Main now maps to a clean
    // message + exit 125.
    [SkippableFact]
    public async Task Command_HostBinaryMissing_FailsCleanlyWithoutStackTrace()
    {
        Skip.If(InteractiveShellHarness.FindPsBashBinary() is null, "ps-bash binary not built");

        var bogusHost = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"ps-bash-host-missing-{System.Guid.NewGuid():N}.exe");
        var psi = PsBashTestProcess.Create(
            new[] { "-c", "echo hi" },
            env: new System.Collections.Generic.Dictionary<string, string?> { ["PSBASH_HOST"] = bogusHost },
            ipcEndpoint: PsBashTestProcess.CreateEndpoint());

        var (exitCode, _, stderr) = await ProcessRunHelper.RunAsync(psi, timeout: TimeSpan.FromSeconds(30));

        Assert.Equal(125, exitCode);
        Assert.Contains("ps-bash:", stderr);
        Assert.DoesNotContain("Unhandled exception", stderr);
        Assert.DoesNotContain("   at PsBash", stderr); // no leaked managed stack trace
    }

    // Regression: `ps-bash -c "git log --oneline -20"` was reported to fail
    // with "The term '-l' is not recognized". The command string must be
    // handed to the transpiler intact — long flags whose first char collides
    // with a recognized ps-bash short flag (-l / -o / -n / -i / -e) must not
    // be mistaken for shell-host flags.
    [SkippableTheory]
    [InlineData("echo --oneline -20", "--oneline -20")]
    [InlineData("echo --list --long", "--list --long")]
    [InlineData("echo --name --include", "--name --include")]
    public async Task Command_LongFlagStartingWithShortFlagLetter_PassesToTranspilerIntact(
        string command, string expectedOutput)
    {

        var (exitCode, stdout, stderr) = await RunShellAsync("-c", command);

        Assert.Equal(0, exitCode);
        Assert.Contains(expectedOutput, stdout);
        Assert.DoesNotContain("is not recognized", stderr);
    }

    [SkippableFact]
    public async Task Stdin_ReadsAndExecutes()
    {

        var (exitCode, stdout, _) = await RunShellWithStdinAsync(
            "Write-Host 'from stdin'", "-s");

        Assert.Equal(0, exitCode);
        Assert.Contains("from stdin", stdout);
    }

    [SkippableFact]
    public async Task NoArgs_EntersInteractiveModeAndExitsCleanly()
    {

        var (exitCode, _, _) = await RunShellWithStdinAsync("");

        Assert.Equal(0, exitCode);
    }

    [SkippableFact]
    public async Task Debug_WritesToStderr()
    {

        var psi = BuildPsi(new[] { "-c", "Write-Host ok" });
        psi.Environment["PSBASH_DEBUG"] = "1";

        var (exitCode, _, stderr) = await ProcessRunHelper.RunAsync(psi);

        Assert.Equal(0, exitCode);
        Assert.Contains("[ps-bash] input:", stderr);
        Assert.Contains("[ps-bash] transpiled:", stderr);
        Assert.Contains("[ps-bash] exit:", stderr);
    }

    // ── Reliability: hung commands time out + kill entire process tree ───────

    [SkippableFact]
    public async Task HangingCommand_TimesOut_AndKillsProcessTree()
    {

        // Track only the SDK hosts THIS launcher spawns. The previous version diffed
        // every `pwsh` on the machine against a pre-run snapshot, so any concurrently
        // running test project — or the developer's own shell — failed it. Descendants
        // are collected while the launcher is alive, because once it is killed their
        // parent PID no longer resolves to it.
        int launcherPid = 0;
        var ourHosts = new HashSet<int>();
        using var stopCollecting = new CancellationTokenSource();

        // The command sleeps an hour, so the harness's (strict, 10 s) timeout always fires, however loaded the box: the
        // TimeoutException is the proof it fired and killed the tree; no elapsed-time check.
        var timeout = TimeSpan.FromSeconds(10);
        var ex = await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            var psi = PsBashTestProcess.Create(["-c", "Start-Sleep 3600"]);
            await ProcessRunHelper.RunAsync(
                psi, stdinContent: null, timeout: timeout, strictTimeout: true, // measures the harness timeout itself
                onStarted: p =>
                {
                    launcherPid = p.Id;
                    _ = Task.Run(() => CollectChildHosts(p.Id, ourHosts, stopCollecting.Token));
                });
        });
        stopCollecting.Cancel();

        Assert.Contains("did not exit within", ex.Message);
        Assert.NotEqual(0, launcherPid);

        // Poll for child reap, bounded by the hang guard. Usually completes in <100 ms.
        var reapDeadline = DateTime.UtcNow + PsBash.Testing.HangGuard.Limit;
        List<int> leaked;
        while (true)
        {
            lock (ourHosts) leaked = ourHosts.Where(IsAlive).ToList();
            if (leaked.Count == 0 || DateTime.UtcNow >= reapDeadline) break;
            await Task.Delay(50);
        }
        Assert.True(leaked.Count == 0,
            $"Leaked SDK host PIDs after timeout: {string.Join(",", leaked)}");
    }

    /// <summary>Record every <c>pwsh</c> whose parent is <paramref name="parentPid"/>,
    /// until cancelled. Runs while the launcher lives so the parent link still resolves.</summary>
    private static void CollectChildHosts(
        int parentPid, HashSet<int> sink, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            foreach (var p in Process.GetProcessesByName("pwsh"))
            {
                try
                {
                    if (JobObjectWatchdog.GetParentProcessId(p.Handle) == parentPid)
                    {
                        lock (sink) sink.Add(p.Id);
                    }
                }
                catch { /* exited mid-enumeration, or access denied */ }
                finally { p.Dispose(); }
            }

            try { Task.Delay(50, token).Wait(token); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static bool IsAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }   // already gone
    }

    // Regression: `ps-bash -c 'echo a; echo b; echo c'` must produce three
    // distinct output lines, not a single concatenated line like `abc`.
    // See Dart task FpyEHvFl7EXM.
    [SkippableFact]
    public async Task Command_ChainedCommands_EachOutputsOwnLine()
    {

        var (exitCode, stdout, _) = await RunShellAsync(
            "-c", "echo alpha; echo beta; echo gamma");

        Assert.Equal(0, exitCode);

        var lines = stdout
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        Assert.Contains("alpha", lines);
        Assert.Contains("beta", lines);
        Assert.Contains("gamma", lines);
        Assert.True(lines.Count >= 3,
            $"Expected >=3 output lines, got {lines.Count}: [{string.Join("|", lines)}]");
    }

    [SkippableFact]
    public async Task Command_PipeToLess_NonInteractivePassesThroughWithoutHanging()
    {

        var (exitCode, stdout, stderr) = await RunShellAsync(
            new[] { "-c", "printf 'x\\n' | less" },
            TimeSpan.FromSeconds(10));

        Assert.Equal(0, exitCode);
        Assert.Contains("x", stdout);
        Assert.DoesNotContain("native less executable not found", stderr);
    }

    [SkippableFact]
    public async Task Command_LessFile_NonInteractivePrintsFileWithoutHanging()
    {

        var path = Path.Combine(Path.GetTempPath(), $"ps-bash-less-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "from file\n");
        try
        {
            var escaped = path.Replace("\\", "/");
            var (exitCode, stdout, _) = await RunShellAsync(
                new[] { "-c", $"less '{escaped}'" },
                TimeSpan.FromSeconds(10));

            Assert.Equal(0, exitCode);
            Assert.Contains("from file", stdout);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [SkippableFact]
    public async Task Command_PipeToMore_NonInteractivePassesThroughWithoutHanging()
    {
        var (exitCode, stdout, _) = await RunShellAsync(
            new[] { "-c", "printf 'one\\ntwo\\n' | more" },
            TimeSpan.FromSeconds(10));

        Assert.Equal(0, exitCode);
        Assert.Contains("one", stdout);
        Assert.Contains("two", stdout);
    }

    [SkippableFact]
    public async Task Command_MoreFile_NonInteractivePrintsFileWithoutHanging()
    {
        var path = Path.Combine(Path.GetTempPath(), $"ps-bash-more-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, "from more file\n");
        try
        {
            var escaped = path.Replace("\\", "/");
            var (exitCode, stdout, _) = await RunShellAsync(
                new[] { "-c", $"more '{escaped}'" },
                TimeSpan.FromSeconds(10));

            Assert.Equal(0, exitCode);
            Assert.Contains("from more file", stdout);
        }
        finally
        {
            File.Delete(path);
        }
    }

    // M3: file-arg mode — a nonexistent script exits 127 like bash (oracle: `bash /nonexist.sh; echo $?` -> 127).
    // Does not require pwsh because the missing-file check runs before worker spawn.
    [Fact]
    public async Task ScriptFile_DoesNotExist_Exits127WithStderrMessage()
    {
        var (exitCode, _, stderr) = await RunShellAsync("nonexistent.sh");

        Assert.Equal(127, exitCode);
        Assert.Contains("ps-bash: nonexistent.sh: No such file or directory", stderr);
    }

    // A directory as the script is 126 "Is a directory" (oracle: `d=$(mktemp -d); bash $d; echo $?` -> 126).
    [Fact]
    public async Task ScriptFile_IsADirectory_Exits126()
    {
        var dir = Directory.CreateTempSubdirectory("ps-bash-scriptdir-").FullName;
        try
        {
            var (exitCode, _, stderr) = await RunShellAsync(dir);

            Assert.Equal(126, exitCode);
            Assert.Contains("Is a directory", stderr);
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    // `bash -n` takes the same open check: missing is 127, a directory 126.
    [Fact]
    public async Task NoExec_ScriptFile_OpenFailuresMatchTheRunPath()
    {
        var (missing, _, _) = await RunShellAsync("-n", "nonexistent.sh");
        Assert.Equal(127, missing);

        var dir = Directory.CreateTempSubdirectory("ps-bash-scriptdir-").FullName;
        try
        {
            var (isDir, _, _) = await RunShellAsync("-n", dir);
            Assert.Equal(126, isDir);
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    /// <summary>
    /// A batch file run by command word in the host (npm, npx): the host's lookup hook hands it to
    /// <c>Invoke-BashNative</c>, whose own lookup the hook answered with the same stand-in, so the cmdlet started itself
    /// over until "call depth overflow" and the status was 0. It runs once, gets <c>a&amp;b</c> as one literal word
    /// (CVE-2024-24576), and its status comes back. Spec program-files.md §Batch files.
    /// </summary>
    [SkippableFact]
    public async Task BatchFile_ByCommandWord_RunsOnce_GetsItsWordLiterally_AndItsStatus()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "batch files are Windows-only");
        string dir = Directory.CreateTempSubdirectory("psbash-bat-e2e").FullName;
        try
        {
            string tool = Path.Combine(dir, "tool.cmd");
            File.WriteAllText(tool, "@echo off\r\necho [%1]\r\nexit /b 3\r\n");
            var (code, stdout, stderr) = await RunShellAsync(["-c", $"'{tool}' 'a&echo PWNED'; echo \"rc=$?\""],
                timeout: TimeSpan.FromSeconds(60));
            var lines = stdout.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.DoesNotContain("call depth", stderr + stdout);
            // %1 keeps the quotes cmd.exe needs around a word with `&`; the word itself arrives whole.
            Assert.Equal(["[\"a&echo PWNED\"]", "rc=3"], lines);
            Assert.Equal(0, code);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    // M3: .sh file execution ─────────────────────────────────────────────────

    private static string WriteTempScript(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ps-bash-test-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, content);
        return path;
    }

    private static string WriteTempPs1(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"ps-bash-test-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(path, content);
        return path;
    }

    // M3: .ps1 file execution ─────────────────────────────────────────────────

    [SkippableFact]
    public async Task ScriptFile_Ps1_DotSourced()
    {

        var script = WriteTempPs1("Write-Host \"hello from ps1\"");
        try
        {
            var (exitCode, stdout, _) = await RunShellAsync(script);

            Assert.Equal(0, exitCode);
            Assert.Contains("hello from ps1", stdout);
        }
        finally { File.Delete(script); }
    }

    /// <summary>
    /// REGRESSION: `ps-bash p.ps1` (a bare name in the working directory) was "p.ps1: command not found", 127: the
    /// host dot-sourced the bare name, which PowerShell looks up as a command, never in the working directory. bash
    /// runs a script operand by path; `./p.ps1` already worked.
    /// </summary>
    [SkippableFact]
    public async Task ScriptFile_Ps1_BareNameInTheWorkingDirectory_Runs()
    {
        var dir = Directory.CreateTempSubdirectory("ps-bash-ps1-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "p.ps1"), "Write-Output \"bare ps1 ran\"; exit 3");
            var psi = PsBashTestProcess.Create(new[] { "p.ps1" }, workingDirectory: dir, isolatedIpc: true);
            var (exitCode, stdout, stderr) = await ProcessRunHelper.RunAsync(psi, timeout: TimeSpan.FromSeconds(120));

            Assert.True(exitCode == 3, $"exit {exitCode}, stderr: {stderr}");
            Assert.Contains("bare ps1 ran", stdout);
            Assert.DoesNotContain("command not found", stderr);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [SkippableFact]
    public async Task ScriptFile_Ps1_ExitCodePropagates()
    {

        var script = WriteTempPs1("exit 42");
        try
        {
            var (exitCode, _, _) = await RunShellAsync(script);

            Assert.Equal(42, exitCode);
        }
        finally { File.Delete(script); }
    }

    // Regression (01M3GWY9AX7BY4MDB7YFVWP4BZ): a .ps1 that calls `exit 42` must
    // report 42, but the host's warm pool opens runspaces CONCURRENTLY and races
    // SMA's process-global execution-policy init. A loser resolves to Restricted,
    // the dot-source of the .ps1 fails to LOAD as a non-terminating error, and
    // the host returns $LASTEXITCODE=0 — a silent success for a script that never
    // ran. Reproduced at ~27% per cold host (8/30) before the fix; the fix seeds
    // PSExecutionPolicyPreference=Bypass in the launcher so every spawned host
    // inherits it at process start.
    //
    // Each iteration spawns a FRESH private host (PSBASH_PER_INVOCATION=1), so
    // the race is re-rolled every time. 12 iterations makes a pre-fix pass
    // ~0.73^12 ≈ 2% likely — reliably red before the fix, green after. This is
    // not a retry: every iteration MUST succeed; the loop only widens exposure to
    // the concurrency the defect needs. An iteration that fails for an UNRELATED
    // reason (host startup contention under load) is reported distinctly below so
    // the policy signature is unambiguous.
    [SkippableFact]
    public async Task ScriptFile_Ps1_ExitCodePropagates_AcrossConcurrentColdHosts()
    {
        var script = WriteTempPs1("exit 42");
        try
        {
            var policyFailures = new List<string>();
            var otherFailures = new List<string>();
            for (int i = 0; i < 12; i++)
            {
                var psi = PsBashTestProcess.Create(
                    new[] { script }, ipcEndpoint: null, isolatedIpc: true);
                var (exitCode, _, stderr) = await ProcessRunHelper.RunAsync(
                    psi, timeout: TimeSpan.FromSeconds(120));
                if (exitCode == 42) continue;
                var detail = $"iteration {i}: exit={exitCode} stderr={stderr.Trim()}";
                if (stderr.Contains("running scripts is disabled", StringComparison.OrdinalIgnoreCase))
                    policyFailures.Add(detail);
                else
                    otherFailures.Add(detail);
            }

            Assert.True(policyFailures.Count == 0 && otherFailures.Count == 0,
                $"ps-bash reported a non-42 exit for `exit 42` in "
                + $"{policyFailures.Count} policy-race and {otherFailures.Count} other cold hosts:\n"
                + string.Join("\n", policyFailures)
                + (otherFailures.Count > 0 ? "\n[other]\n" + string.Join("\n", otherFailures) : ""));
        }
        finally { File.Delete(script); }
    }

    [SkippableFact]
    public async Task ScriptFile_Sh_ExecutesTranspiled()
    {

        var script = WriteTempScript("echo hello");
        try
        {
            var (exitCode, stdout, _) = await RunShellAsync(script);

            Assert.Equal(0, exitCode);
            Assert.Contains("hello", stdout);
        }
        finally { File.Delete(script); }
    }

    [SkippableFact]
    public async Task ScriptFile_Sh_PositionalArgs()
    {

        var script = WriteTempScript("echo $1 $2");
        try
        {
            var (exitCode, stdout, _) = await RunShellAsync(script, "foo", "bar");

            Assert.Equal(0, exitCode);
            Assert.Contains("foo", stdout);
            Assert.Contains("bar", stdout);
        }
        finally { File.Delete(script); }
    }

    [SkippableFact]
    public async Task ScriptFile_Sh_Shebang_Ignored()
    {

        var script = WriteTempScript("#!/bin/bash\necho ok");
        try
        {
            var (exitCode, stdout, _) = await RunShellAsync(script);

            Assert.Equal(0, exitCode);
            Assert.Contains("ok", stdout);
        }
        finally { File.Delete(script); }
    }

    [SkippableFact]
    public async Task ScriptFile_Sh_SetE_PropagatesExit()
    {

        var script = WriteTempScript("set -e\nfalse");
        try
        {
            var (exitCode, _, _) = await RunShellAsync(script);

            Assert.NotEqual(0, exitCode);
        }
        finally { File.Delete(script); }
    }

    // Regression: mixed chained commands (echo + pwd + piped ls) must each
    // produce their own line(s). Original repro from FpyEHvFl7EXM.
    [SkippableFact]
    public async Task Command_EchoPwdLsPipeHead_OutputsDistinctLines()
    {

        var (exitCode, stdout, _) = await RunShellAsync(
            "-c", "echo \"bash tool works\"; pwd; echo FINAL_MARKER_XYZ");

        Assert.Equal(0, exitCode);

        var lines = stdout
            .Replace("\r\n", "\n")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .ToList();

        Assert.Contains(lines, l => l.Contains("bash tool works"));
        Assert.Contains(lines, l => l.Contains("FINAL_MARKER_XYZ"));
        // The "bash tool works" line and "FINAL_MARKER_XYZ" line must be on
        // different lines — that's the core regression. Also expect at least
        // one line between them for pwd output.
        var worksIdx = lines.FindIndex(l => l.Contains("bash tool works"));
        var doneIdx = lines.FindIndex(l => l.Contains("FINAL_MARKER_XYZ"));
        Assert.True(worksIdx >= 0 && doneIdx > worksIdx,
            $"'bash tool works' and 'done' must be on separate lines. Got: [{string.Join("|", lines)}]");
        Assert.True(lines.Count >= 3,
            $"Expected >=3 output lines, got {lines.Count}: [{string.Join("|", lines)}]");
    }

    // ── General CLI options ──────────────────────────────────────────────────
    // The informational flags (--version / -V / --help) short-circuit before any
    // host/worker spawn, so they run without pwsh and must NEVER hang. Each test
    // carries a timeout: the pre-fix launcher had no case for these flags, so a
    // `-`-prefixed token fell through to the interactive/stdin branch and blocked
    // forever when no tty was attached — exactly the dogfooding probe
    // (`ps-bash --version`) that wedged the caller. A timeout makes a regression
    // back to that behavior fail loudly instead of hanging the suite.

    // The canonical version lives in PsBash.Core.csproj's <Version> — the only
    // project the release process bumps (alongside the module manifest). Reading
    // it independently here is what catches the drift regression: the first
    // --version impl anchored on PsBash.Transpiler's assembly, which sat at 0.9.8
    // while Core (and the real release) was 0.9.10. Returns null if the source
    // tree isn't reachable (e.g. a packaged-only run) so the format assertions
    // still run.
    private static string? ResolveExpectedVersion()
    {
        var dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            var csproj = Path.Combine(dir, "src", "PsBash.Core", "PsBash.Core.csproj");
            if (File.Exists(csproj))
            {
                var m = System.Text.RegularExpressions.Regex.Match(
                    File.ReadAllText(csproj), @"<Version>([^<]+)</Version>");
                return m.Success ? m.Groups[1].Value.Trim() : null;
            }
            dir = Path.GetDirectoryName(dir.TrimEnd(Path.DirectorySeparatorChar));
        }
        return null;
    }

    [Fact]
    public async Task VersionLongFlag_PrintsCanonicalVersion_ExitsZero_NoHang()
    {
        var (exitCode, stdout, _) = await RunShellAsync(
            new[] { "--version" }, TimeSpan.FromSeconds(15));

        Assert.Equal(0, exitCode);
        Assert.Contains("ps-bash, version", stdout);
        Assert.Contains("Bash-to-PowerShell transpiler", stdout);
        Assert.Matches(@"ps-bash, version \d+\.\d+\.\d+", stdout);

        // Regression: must report the canonical Core/manifest version, not a
        // drifted sibling-project version (was 0.9.8 from PsBash.Transpiler).
        var expected = ResolveExpectedVersion();
        if (expected is not null)
            Assert.Contains($"ps-bash, version {expected}", stdout);
    }

    [Fact]
    public async Task VersionShortFlag_PrintsCanonicalVersion_ExitsZero_NoHang()
    {
        var (exitCode, stdout, _) = await RunShellAsync(
            new[] { "-V" }, TimeSpan.FromSeconds(15));

        Assert.Equal(0, exitCode);
        Assert.Matches(@"ps-bash, version \d+\.\d+\.\d+", stdout);

        var expected = ResolveExpectedVersion();
        if (expected is not null)
            Assert.Contains($"ps-bash, version {expected}", stdout);
    }

    [Fact]
    public async Task HelpLongFlag_PrintsUsage_ExitsZero_NoHang()
    {
        var (exitCode, stdout, _) = await RunShellAsync(
            new[] { "--help" }, TimeSpan.FromSeconds(15));

        Assert.Equal(0, exitCode);
        Assert.Contains("Usage: ps-bash", stdout);
        Assert.Contains("-c COMMAND", stdout);
        Assert.Contains("--version", stdout);
    }

    // --version returns before any worker spawn, so a missing/broken host must
    // not matter and the call must not hang. Guards the exact dogfooding probe:
    // Claude Code (which runs ps-bash as its shell) may probe `--version`, and
    // that must succeed even if the host binary is unavailable.
    [Fact]
    public async Task VersionFlag_DoesNotRequireHost_EvenWithBogusHostBinary()
    {
        var bogusHost = Path.Combine(
            Path.GetTempPath(), $"ps-bash-host-missing-{Guid.NewGuid():N}.exe");
        var psi = PsBashTestProcess.Create(
            new[] { "--version" },
            env: new System.Collections.Generic.Dictionary<string, string?> { ["PSBASH_HOST"] = bogusHost },
            ipcEndpoint: PsBashTestProcess.CreateEndpoint());

        var (exitCode, stdout, _) = await ProcessRunHelper.RunAsync(
            psi, timeout: TimeSpan.FromSeconds(15));

        Assert.Equal(0, exitCode);
        Assert.Contains("ps-bash, version", stdout);
    }

    // -l / --login must not swallow the -c command. Both the bundled (-lc) and
    // split (-l -c, --login -c) forms — plus the `-c -l "cmd"` form where flags
    // trail -c — must reach the transpiler with the command intact and still run
    // it. These exact argv shapes were captured from Claude Code via PSBASH_TRACE
    // (see ShellArgsTests); this is the end-to-end counterpart that proves the
    // command actually executes, not just that the parse populates Command.
    [SkippableTheory]
    [InlineData("-lc", "echo login-ok", null)]
    [InlineData("-l", "-c", "echo login-ok")]
    [InlineData("--login", "-c", "echo login-ok")]
    [InlineData("-c", "-l", "echo login-ok")]
    public async Task LoginWithCommand_RunsCommand(string a1, string a2, string? a3 = null)
    {
        var args = new[] { a1, a2, a3 }
            .Where(s => s is not null).Select(s => s!).ToArray();

        var (exitCode, stdout, _) = await RunShellAsync(args, TimeSpan.FromSeconds(30));

        Assert.Equal(0, exitCode);
        Assert.Contains("login-ok", stdout);
    }

    // END-TO-END: the CURRENT Claude Code Bash-tool wrapper must run.
    //
    // Claude Code wraps every Bash-tool command in a shell prelude and invokes
    // ps-bash as `-c -l "<wrapper>"`. The wrapper shape evolved past the one
    // captured in ShellArgsTests.Parse_ClaudeCodeSnapshotPattern: the live tool
    // now injects a TEMP/TMP env-setup as a MULTI-VAR bare assignment before the
    // real command:
    //   shopt ... || true && TEMP=<t> TMP=<t> && eval '<cmd>' < /dev/null && pwd -P >| <out>
    // A multi-pair bare assignment in a && chain emitted
    //   [void]($env:TEMP = ..; $env:TMP = ..)
    // and PowerShell's grouping `(...)` cannot hold a `;`-separated statement
    // list, so the host's PowerShell parser rejected it ("Missing closing ')'")
    // and EVERY Bash-tool command failed with "ps-bash: parse error" before
    // running. Fixed in PsEmitter (multi-statement assignment -> `[void]($(...))`).
    //
    // This is the launcher-level "the Bash tool works" guarantee: it runs the
    // full wrapper through ps-bash.exe and asserts the inner command executed
    // (sentinel on stdout), the process exited 0, and no parse error leaked.
    // The TEMP/TMP value and the `|| true` guard / pwd redirect mirror the live
    // wrapper so the multi-var-assignment-in-chain path is exercised exactly as
    // Claude Code drives it. Captured from the live PSBASH parse error
    // (2026-05-28); see ShellArgsTests for the arg-shape companion.
    [SkippableTheory]
    [InlineData("-lc")]          // bundled login+command (Windows form per ShellArgsTests)
    [InlineData("-c", "-l")]     // split form Claude Code also uses
    public async Task ClaudeCodeBashToolWrapper_RunsAndExitsZero(string a1, string? a2 = null)
    {
        const string sentinel = "PSBASH_WRAPPER_SENTINEL_42";
        var wrapper =
            "shopt -u extglob 2>/dev/null || true && "
          + "TEMP='C:\\Temp' TMP='C:\\Temp' && "
          + $"eval 'echo {sentinel}' < /dev/null && "
          + "pwd -P >| /tmp/psbash-cwd-probe";

        var args = (a2 is null ? new[] { a1, wrapper } : new[] { a1, a2, wrapper });

        var (exitCode, stdout, stderr) = await RunShellAsync(args, TimeSpan.FromSeconds(30));

        Assert.Equal(0, exitCode);
        Assert.Contains(sentinel, stdout);
        // The exact pre-fix failure must never reappear.
        Assert.DoesNotContain("parse error", stderr);
        Assert.DoesNotContain("Missing closing", stderr);
    }

    // R06 (01M3F77T4SM4M9T6B9DF8CCE0K): each request must carry the launcher's
    // own environment block, and the daemon must reset to exactly that block
    // before running the command. Without this the shared daemon keeps the
    // environment of whichever launcher spawned it plus every `$env:` write from
    // earlier requests — so a var CHANGED in a later launcher was not observed
    // (all three runs printed the first value), and exported bash variables
    // leaked across invocations.
    //
    // A DEDICATED endpoint per test makes the daemon-spawn deterministic: the
    // FIRST invocation spawns the daemon under its own environment, and the
    // second must still observe its own (different) value.
    [SkippableFact]
    public async Task Command_ChangedEnvVarAcrossInvocations_EachRunSeesItsOwnValue()
    {
        var endpoint = PsBashTestProcess.CreateEndpoint();
        var psiFirst = PsBashTestProcess.Create(
            new[] { "-c", "echo \"X=$REVIEW_X\"" },
            env: new Dictionary<string, string?> { ["REVIEW_X"] = "first" },
            ipcEndpoint: endpoint);
        var psiSecond = PsBashTestProcess.Create(
            new[] { "-c", "echo \"X=$REVIEW_X\"" },
            env: new Dictionary<string, string?> { ["REVIEW_X"] = "second" },
            ipcEndpoint: endpoint);

        var first = await ProcessRunHelper.RunAsync(psiFirst, timeout: TimeSpan.FromSeconds(60));
        var second = await ProcessRunHelper.RunAsync(psiSecond, timeout: TimeSpan.FromSeconds(60));

        Assert.Equal(0, first.ExitCode);
        Assert.Equal(0, second.ExitCode);
        Assert.Contains("X=first", first.Stdout);
        Assert.Contains("X=second", second.Stdout);
    }

    // A variable UNSET in the launcher must be UNSET in the host: the reset is to
    // exactly the launcher block, not "apply the launcher block on top of the
    // daemon's current environment".
    [SkippableFact]
    public async Task Command_RemovedEnvVarAcrossInvocations_SecondRunSeesItUnset()
    {
        var endpoint = PsBashTestProcess.CreateEndpoint();
        var psiWithVar = PsBashTestProcess.Create(
            new[] { "-c", "echo \"V=$REMOVED_ENV_PROBE\"" },
            env: new Dictionary<string, string?> { ["REMOVED_ENV_PROBE"] = "present" },
            ipcEndpoint: endpoint);
        var psiWithoutVar = PsBashTestProcess.Create(
            new[] { "-c", "echo \"V=[$REMOVED_ENV_PROBE]\"" },
            ipcEndpoint: endpoint);

        var withVar = await ProcessRunHelper.RunAsync(psiWithVar, timeout: TimeSpan.FromSeconds(60));
        var withoutVar = await ProcessRunHelper.RunAsync(psiWithoutVar, timeout: TimeSpan.FromSeconds(60));

        Assert.Equal(0, withVar.ExitCode);
        Assert.Equal(0, withoutVar.ExitCode);
        Assert.Contains("V=present", withVar.Stdout);
        Assert.Contains("V=[]", withoutVar.Stdout);
    }

    // `export` in one -c must not be visible to the next -c on the same daemon:
    // export reaches the following command's environment in a single bash process,
    // but a fresh `bash -c` never inherits it.
    [SkippableFact]
    public async Task Command_ExportInOneInvocation_NotVisibleToNext()
    {
        var endpoint = PsBashTestProcess.CreateEndpoint();
        var exportName = "PSBASH_LEAK_" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var psiExport = PsBashTestProcess.Create(
            new[] { "-c", $"export {exportName}=leak; echo exported" },
            ipcEndpoint: endpoint);
        var psiRead = PsBashTestProcess.Create(
            new[] { "-c", $"echo \"leaked=[${exportName}]\"" },
            ipcEndpoint: endpoint);

        var exported = await ProcessRunHelper.RunAsync(psiExport, timeout: TimeSpan.FromSeconds(60));
        var read = await ProcessRunHelper.RunAsync(psiRead, timeout: TimeSpan.FromSeconds(60));

        Assert.Equal(0, exported.ExitCode);
        Assert.Equal(0, read.ExitCode);
        Assert.Contains("exported", exported.Stdout);
        Assert.Contains("leaked=[]", read.Stdout);
    }

    // --unix-paths / --windows-paths are accepted as leading flags and the -c
    // command still runs. (Path-translation semantics are exercised by the
    // emitter suite; this is the launcher-level smoke that the flag is consumed,
    // not mistaken for the command or a script path.)
    [SkippableTheory]
    [InlineData("--unix-paths")]
    [InlineData("--windows-paths")]
    public async Task PathModeFlag_WithCommand_RunsAndExitsZero(string pathFlag)
    {
        var (exitCode, stdout, _) = await RunShellAsync(
            new[] { pathFlag, "-c", "echo paths-ok" }, TimeSpan.FromSeconds(30));

        Assert.Equal(0, exitCode);
        Assert.Contains("paths-ok", stdout);
    }

    // Regression: under --unix-paths a bare `/c` switch was rewritten to the drive root `C:\`,
    // so `cmd /c echo hi` started an interactive cmd instead of running the command.
    [SkippableFact]
    public async Task UnixPaths_CmdSlashC_RunsCommandAndExits()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "cmd.exe is Windows-only");
        var (exitCode, stdout, _) = await RunShellAsync(
            new[] { "--unix-paths", "-c", "cmd /c echo hi-from-cmd" }, TimeSpan.FromSeconds(30));

        Assert.Equal(0, exitCode);
        Assert.Contains("hi-from-cmd", stdout);
    }

    // --noprofile / --norc are consumed as leading flags; the -c command runs.
    // (Profile-skipping only changes interactive startup, which has no observable
    // effect in -c mode — this asserts the flag doesn't break the -c path.)
    [SkippableTheory]
    [InlineData("--noprofile")]
    [InlineData("--norc")]
    public async Task NoProfileFlag_WithCommand_RunsAndExitsZero(string flag)
    {
        var (exitCode, stdout, _) = await RunShellAsync(
            new[] { flag, "-c", "echo noprofile-ok" }, TimeSpan.FromSeconds(30));

        Assert.Equal(0, exitCode);
        Assert.Contains("noprofile-ok", stdout);
    }
}
