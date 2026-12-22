using System.Diagnostics;
using PsBash.Core.Runtime.Ipc;
using PsBash.Shell;
using Xunit;
using PsBash.Testing;

namespace PsBash.Shell.Tests;

/// <summary>
/// Windows-only process lifecycle tests for the reliability watchdog:
///  - ps-bash.exe must exit when its launching parent dies (Job Object + poller).
///  - ps-bash.exe -c must exit immediately when stdin is a closed pipe and no
///    command was passed (EOF fast-path), rather than hanging.
/// </summary>
[Trait("Category", "Integration")]
public class ProcessLifecycleTests
{
    // The launcher of the build under test. REGRESSION: the path said Debug, so in a Release run (CI) all of these skipped.
    private static string PsBashExe => InteractiveShellHarness.FindPsBashBinary()
        ?? throw new FileNotFoundException("no ps-bash.exe of this build: build src/PsBash.Shell first");

    [SkippableFact]
    public async Task ClosedStdinPipeWithEmptyCommand_ExitsImmediately()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");

        // Launch ps-bash with stdin redirected then close it immediately.
        // With no -c arg and closed stdin, the process must exit 0 without hanging.
        var psi = new ProcessStartInfo
        {
            FileName = PsBashExe,
            RedirectStandardInput = true,
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        PsBashTestProcess.ClearInheritedNesting(psi);
        using var process = Process.Start(psi)!;
        try
        {
            // Close the stdin pipe immediately — simulates a dead parent whose
            // handle was inherited but never written to.
            process.StandardInput.Close();

            using var cts = new CancellationTokenSource(HangGuard.Limit);
            await process.WaitForExitAsync(cts.Token);

            Assert.True(process.HasExited, "ps-bash did not exit within 15s on closed-stdin EOF");
            Assert.Equal(0, process.ExitCode);
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    [SkippableFact]
    public async Task LauncherTreeKilledMidCommand_SharedHostItStartedSurvives()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");

        // An agent harness stops a timed-out command with a process-tree kill (taskkill /T /F). The host that
        // launcher started is a shared daemon other commands run on; it used to be the launcher's child, died
        // with it, and every other command on it failed with "host process exited with code 1".
        var spec = PsBashTestProcess.CreateEndpoint();
        var endpoint = spec["unix:".Length..];
        var psi = new ProcessStartInfo
        {
            FileName = PsBashExe,
            Arguments = "-c \"sleep 30\"",
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment[IpcTransportFactory.EndpointEnvVar] = spec;
        psi.Environment["PSBASH_HOST_IDLE_SECS"] = "5";
        PsBashTestProcess.ClearInheritedNesting(psi);
        using var launcher = Process.Start(psi)!;
        Process? host = null;
        try
        {
            // The host writes its sidecar once it is listening; the command is running by the time it is read back.
            var deadline = DateTime.UtcNow + HangGuard.Limit;
            HostMetadata? meta;
            while ((meta = HostMetadata.TryRead("unix", endpoint)) is null && DateTime.UtcNow < deadline)
                await Task.Delay(100);
            Assert.NotNull(meta);
            host = Process.GetProcessById(meta!.Pid);

            launcher.Kill(entireProcessTree: true);
            await launcher.WaitForExitAsync();

            Assert.False(host.WaitForExit(1000), "the shared host died with the launcher's process tree");
        }
        finally
        {
            try { launcher.Kill(entireProcessTree: true); } catch { }
            try { host?.Kill(); } catch { }
            host?.Dispose();
        }
    }

    [SkippableFact]
    public async Task ShortCommand_ExitsPromptly_WithNoLingeringWorker()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");

        // Acceptance: `ps-bash -c "exit 0"` must exit within a couple seconds
        // and leave no orphaned host process whose command-line references our
        // ps-bash PID. The Job Object ensures the host dies with us.
        var psi = new ProcessStartInfo
        {
            FileName = PsBashExe,
            Arguments = "-c \"exit 0\"",
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment[IpcTransportFactory.EndpointEnvVar] = PsBashTestProcess.CreateEndpoint();
        psi.Environment["PSBASH_HOST_IDLE_SECS"] = "1";
        PsBashTestProcess.ClearInheritedNesting(psi);
        using var process = Process.Start(psi)!;
        int ourPid = process.Id;
        try
        {
            // Hang guard only: the test's purpose is "no orphan workers leak," not a perf gate.
            using var cts = new CancellationTokenSource(HangGuard.Limit);
            await process.WaitForExitAsync(cts.Token);
            Assert.True(process.HasExited, "ps-bash -c 'exit 0' did not exit (hang guard)");
            Assert.Equal(0, process.ExitCode);

            // Poll until no host process remains whose parent was our (now-dead) ps-bash (its 1 s idle window
            // ends it), bounded by the hang guard: a loaded box only makes that slower.
            var reapDeadline = DateTime.UtcNow + HangGuard.Limit;
            while (true)
            {
                var orphan = false;
                foreach (var p in Process.GetProcessesByName("ps-bash-host"))
                {
                    try
                    {
                        var pp = JobObjectWatchdog.GetParentProcessId(p.Handle);
                        if (pp == ourPid) orphan = true;
                    }
                    catch { /* process may have exited during enumeration */ }
                    finally { p.Dispose(); }
                }
                if (!orphan || DateTime.UtcNow >= reapDeadline) break;
                await Task.Delay(50);
            }

            // Final assertion: no orphan whose parent is ours.
            foreach (var p in Process.GetProcessesByName("ps-bash-host"))
            {
                try
                {
                    var pp = JobObjectWatchdog.GetParentProcessId(p.Handle);
                    Assert.NotEqual(ourPid, pp);
                }
                catch { /* process may have exited during enumeration */ }
                finally { p.Dispose(); }
            }
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }
        }
    }

    [SkippableFact]
    public async Task ParentProcessDies_ChildPsBashExitsPromptly()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");

        // Spawn an intermediate cmd.exe which in turn spawns ps-bash -c "Start-Sleep 30".
        // Kill cmd.exe (the parent). The Job Object chain + parent-death watcher in
        // ps-bash must cause it to exit within a few seconds even though its
        // own command (Start-Sleep 30) would otherwise keep it alive.
        // Use cmd.exe as an intermediate "parent" that we can force-kill. cmd.exe
        // has quirky argument parsing, so build the /c line manually.
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"\"{PsBashExe}\" -c \"Start-Sleep 30\"\"",
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // cmd.exe passes this to ps-bash: a private host that dies with the launcher.
        // Under the default shared daemon the host kept running Start-Sleep and then
        // idled for 600 s after the launcher this test is about had exited.
        psi.Environment["PSBASH_PER_INVOCATION"] = "1";
        PsBashTestProcess.ClearInheritedNesting(psi);
        using var parent = Process.Start(psi)!;
        int? psBashPid = null;
        try
        {
            // Poll briefly to find the ps-bash.exe child whose parent is our cmd.exe.
            using (var discover = new CancellationTokenSource(HangGuard.Limit))
            {
                while (!discover.IsCancellationRequested && psBashPid is null)
                {
                    foreach (var p in Process.GetProcessesByName("ps-bash"))
                    {
                        try
                        {
                            // Filter to the ps-bash whose real parent is our cmd.exe.
                            var parentPid = JobObjectWatchdog.GetParentProcessId(p.Handle);
                            if (parentPid == parent.Id)
                            {
                                psBashPid = p.Id;
                                break;
                            }
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                    if (psBashPid is null) await Task.Delay(100, discover.Token);
                }
            }

            if (psBashPid is null)
            {
                var stderr = await parent.StandardError.ReadToEndAsync();
                var stdout = await parent.StandardOutput.ReadToEndAsync();
                Assert.Fail($"Did not discover ps-bash child of cmd.exe pid {parent.Id}. parent.HasExited={parent.HasExited} exitCode={(parent.HasExited ? parent.ExitCode.ToString() : "-")} stdout={stdout} stderr={stderr}");
            }

            // Confirm ps-bash is actually running Start-Sleep (give it a moment to
            // enter the long-lived state), so we know the subsequent exit is
            // attributable to the parent-death watchdog, not a fast natural exit.
            await Task.Delay(500);
            using (var alive = Process.GetProcessById(psBashPid.Value))
            {
                Assert.False(alive.HasExited, "ps-bash exited before parent was killed");
            }

            // Kill the intermediate cmd.exe parent forcibly.
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync();

            // Assert: the ps-bash child exits once its parent dies.
            // Poll by PID lookup — ArgumentException (or HasExited) signals exit.
            var deadline = DateTime.UtcNow + HangGuard.Limit; // a hang guard: the event is the exit, not its speed
            bool exited = false;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var child = Process.GetProcessById(psBashPid.Value);
                    if (child.HasExited) { exited = true; break; }
                }
                catch (ArgumentException) { exited = true; break; }
                await Task.Delay(100);
            }
            Assert.True(exited, $"ps-bash (pid {psBashPid}) did not exit within 8s after parent died");
        }
        finally
        {
            if (!parent.HasExited)
            {
                try { parent.Kill(entireProcessTree: true); } catch { }
            }
            if (psBashPid is not null)
            {
                try
                {
                    using var leftover = Process.GetProcessById(psBashPid.Value);
                    leftover.Kill(entireProcessTree: true);
                }
                catch { }
            }
        }
    }

    [SkippableFact]
    public async Task IdleDaemon_AfterBackgroundJob_ExitsInsteadOfLingering()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");

        // A background job (`&`) runs in the psm1's lazily created runspace pool,
        // whose pipeline threads are FOREGROUND threads and are never closed. The
        // daemon's idle timer fired and Main returned, but those threads kept the
        // process alive indefinitely: every Differential run leaked its two oracle
        // hosts (~450 MB each) this way. After idling out, the host must be gone.
        var endpoint = PsBashTestProcess.CreateEndpoint();
        var psi = new ProcessStartInfo
        {
            FileName = PsBashExe,
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("sleep 1 & wait; echo bgdone");
        psi.Environment[IpcTransportFactory.EndpointEnvVar] = endpoint;
        // The host's log for this test alone: it says how the host ended.
        var logDir = Directory.CreateTempSubdirectory("ps-bash-idle-exit-");
        var hostLog = Path.Combine(logDir.FullName, "host.log");
        psi.Environment["PSBASH_HOST_LOG"] = hostLog;
        psi.Environment["PSBASH_HOST_IDLE_SECS"] = "2";
        psi.Environment["PSBASH_PER_INVOCATION"] = "0";
        // The sidecar below is named after THIS endpoint, which only a top-level launcher binds.
        PsBashTestProcess.ClearInheritedNesting(psi);

        var colon = endpoint.IndexOf(':');
        var scheme = endpoint[..colon];
        var name = endpoint[(colon + 1)..];
        int? hostPid = null;
        try
        {
            using (var launcher = Process.Start(psi)!)
            {
                var stdoutTask = launcher.StandardOutput.ReadToEndAsync();
                // The sidecar exists only while the host serves; read the pid now.
                var pidDeadline = DateTime.UtcNow + HangGuard.Limit;
                while (hostPid is null && DateTime.UtcNow < pidDeadline && !launcher.HasExited)
                {
                    hostPid = HostMetadata.TryRead(scheme, name)?.Pid;
                    if (hostPid is null) await Task.Delay(50);
                }
                // Under load this loop has paused for five seconds, past the launcher's exit. The host keeps the
                // sidecar for its idle window after that, so one more look tells "looked too late" from "never written".
                hostPid ??= HostMetadata.TryRead(scheme, name)?.Pid;
                using var cts = new CancellationTokenSource(HangGuard.Limit);
                await launcher.WaitForExitAsync(cts.Token);
                Assert.Contains("bgdone", await stdoutTask);
            }
            Assert.NotNull(hostPid);

            // Idle window is 2 s; the deadline is only a hang guard.
            var deadline = DateTime.UtcNow + HangGuard.Limit;
            bool exited = false;
            while (DateTime.UtcNow < deadline)
            {
                try
                {
                    using var host = Process.GetProcessById(hostPid!.Value);
                    if (host.HasExited) { exited = true; break; }
                }
                catch (ArgumentException) { exited = true; break; }
                await Task.Delay(200);
            }
            Assert.True(exited, $"ps-bash-host (pid {hostPid}) still alive {HangGuard.Limit.TotalMinutes:0} min after a background job, with a 2 s idle window");

            // Gone is not enough: a host that lingers is killed by its own ShutdownBackstop 30 s later, well inside the
            // hang guard. That one logs "forced exit"; only a host that ended by itself logs its exit code.
            var log = File.Exists(hostLog) ? await File.ReadAllLinesAsync(hostLog) : [];
            Assert.True(log.Any(l => l.Contains($" pid={hostPid} ") && l.Contains(" exit code=0 reason=idle timeout")),
                $"ps-bash-host (pid {hostPid}) did not end by itself after its idle window. Its log:\n{string.Join('\n', log)}");
        }
        finally
        {
            if (hostPid is not null)
            {
                try
                {
                    using var leftover = Process.GetProcessById(hostPid.Value);
                    leftover.Kill(entireProcessTree: true);
                }
                catch { }
            }
            try { logDir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [SkippableFact]
    public async Task SequentialCalls_FromOneParent_ReuseOneHost()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");

        // R07 acceptance: N sequential Bash-tool-style calls from ONE logical
        // session must reuse ONE warm daemon. Here the test process is the stable
        // ancestor of every child, so all children resolve the same session anchor
        // (<pid>-<startTicks>) and the same endpoint. No PSBASH_SESSION and no
        // PSBASH_IPC_ENDPOINT are set — this exercises the automatic fallback.
        // Leave room for the automatic pid/start-time endpoint under the 107-char
        // AF_UNIX budget; the old 42-char leaf failed before reaching host reuse.
        var tempRoot = Path.Combine(Path.GetTempPath(), "r-" + Guid.NewGuid().ToString("N")[..8]);
        var runtimeDir = Path.Combine(tempRoot, "ps-bash");
        Directory.CreateDirectory(runtimeDir);
        try
        {
            async Task<(int Exit, int? HostPid)> RunOnceAsync()
            {
                var psi = new ProcessStartInfo
                {
                    FileName = PsBashExe,
                    Arguments = "-c \"echo ok\"",
                    RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
                    RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                // Isolate the runtime dir so we neither read nor disturb the
                // user's real daemon.
                psi.Environment["TEMP"] = tempRoot;
                psi.Environment["TMP"] = tempRoot;
                psi.Environment["PSBASH_SESSION"] = null;
                psi.Environment["PSBASH_IPC_ENDPOINT"] = null;
                psi.Environment["PSBASH_PER_INVOCATION"] = "0";
                psi.Environment["PSBASH_HOST_IDLE_SECS"] = "30";
                PsBashTestProcess.ClearInheritedNesting(psi);

                using var child = Process.Start(psi)!;
                using var cts = new CancellationTokenSource(HangGuard.Limit);
                await child.WaitForExitAsync(cts.Token);

                int? hostPid = null;
                var sidecars = Directory.GetFiles(runtimeDir, "*.host.json");
                if (sidecars.Length > 0)
                {
                    var pidText = sidecars
                        .Select(f => HostMetadata.TryRead(
                            "unix", f[..^".host.json".Length])?.Pid)
                        .FirstOrDefault(p => p is > 0);
                    hostPid = pidText;
                }
                return (child.ExitCode, hostPid);
            }

            var first = await RunOnceAsync();
            Assert.Equal(0, first.Exit);
            Assert.NotNull(first.HostPid);

            var second = await RunOnceAsync();
            Assert.Equal(0, second.Exit);

            Assert.Equal(first.HostPid, second.HostPid);
            Assert.Single(Directory.GetFiles(runtimeDir, "*.host.json"));

            // The reused host is genuinely alive (warm), not a fresh spawn.
            using var host = Process.GetProcessById(second.HostPid!.Value);
            Assert.False(host.HasExited);
            Assert.Equal("ps-bash-host", host.ProcessName, ignoreCase: true);
            try { host.Kill(entireProcessTree: true); } catch { }
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
