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

        // cmd.exe starts ps-bash with a command that runs for ten minutes, twice the hang guard, and is then
        // killed. Only the parent watcher (JobObjectWatchdog.StartParentDeathWatcher) ends ps-bash with code 0
        // in that time: a command that finished, or failed, by itself must not pass for it.
        // cmd.exe has quirky argument parsing, so build the /c line manually.
        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"\"{PsBashExe}\" -c \"Start-Sleep 600\"\"",
            RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8,
            RedirectStandardError = true, StandardErrorEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // cmd.exe passes this to ps-bash: a private host that dies with the launcher.
        // Under the default shared daemon the host kept running Start-Sleep and then
        // idled for 600 s after the launcher this test is about had exited.
        psi.Environment["PSBASH_PER_INVOCATION"] = "1";
        // The host's log for this test alone: it names the host that runs the sleep.
        var logDir = Directory.CreateTempSubdirectory("ps-bash-parent-death-");
        var hostLog = Path.Combine(logDir.FullName, "host.log");
        psi.Environment["PSBASH_HOST_LOG"] = hostLog;
        PsBashTestProcess.ClearInheritedNesting(psi);
        using var parent = Process.Start(psi)!;
        Process? psBash = null, host = null;
        try
        {
            psBash = await WaitForChildAsync("ps-bash", parent);
            if (psBash is null)
            {
                var stderr = await parent.StandardError.ReadToEndAsync();
                var stdout = await parent.StandardOutput.ReadToEndAsync();
                Assert.Fail($"Did not discover ps-bash child of cmd.exe pid {parent.Id}. parent.HasExited={parent.HasExited} exitCode={(parent.HasExited ? parent.ExitCode.ToString() : "-")} stdout={stdout} stderr={stderr}");
            }
            // The host that runs the sleep: known before the kill, so that the clean-up can end it.
            host = await WaitForHostOfAsync(psBash!, hostLog);
            Assert.True(host is not null, $"no host for ps-bash (pid {psBash!.Id}) in the host log (ps-bash has exited: {psBash.HasExited})");
            Assert.False(psBash!.HasExited, "ps-bash exited before parent was killed");

            // Kill the intermediate cmd.exe parent forcibly.
            parent.Kill(entireProcessTree: false);
            await parent.WaitForExitAsync();

            Assert.True(psBash.WaitForExit(HangGuard.LimitMs),
                $"ps-bash (pid {psBash.Id}) still ran {HangGuard.Limit.TotalMinutes} min after its parent died");
            Assert.True(psBash.ExitCode == 0,
                $"ps-bash ended with code {psBash.ExitCode}, not by its parent watcher (code 0)");
        }
        finally
        {
            // Each by the handle opened while it ran: no other process can have taken its id.
            foreach (var p in new[] { parent, psBash, host })
            {
                if (p is null) continue;
                try { if (!p.HasExited) p.Kill(); } catch { }
            }
            psBash?.Dispose();
            host?.WaitForExit(5000); // it holds its log until it is gone
            host?.Dispose();
            try { logDir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The process called <paramref name="name"/> that <paramref name="parent"/> started, its handle open,
    /// or null once the parent has exited or the hang guard is over.</summary>
    private static async Task<Process?> WaitForChildAsync(string name, Process parent)
    {
        var deadline = DateTime.UtcNow + HangGuard.Limit;
        while (DateTime.UtcNow < deadline && !parent.HasExited)
        {
            Process? found = null;
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    if (found is null && JobObjectWatchdog.GetParentProcessId(p.Handle) == parent.Id) { found = p; continue; }
                }
                catch { /* it may have exited during the enumeration */ }
                p.Dispose();
            }
            if (found is not null) return found;
            await Task.Delay(100);
        }
        return null;
    }

    /// <summary>The host that <paramref name="launcher"/> started, its handle open, or null once the launcher has
    /// exited or the hang guard is over. Windows hosts are started through a trampoline that has exited, so the
    /// launcher is not their parent: the first line of the host's log names both.</summary>
    private static async Task<Process?> WaitForHostOfAsync(Process launcher, string hostLog)
    {
        var start = new System.Text.RegularExpressions.Regex($@" pid=(\d+) .* start launcher-pid={launcher.Id} ");
        var deadline = DateTime.UtcNow + HangGuard.Limit;
        while (DateTime.UtcNow < deadline && !launcher.HasExited)
        {
            try
            {
                using var stream = new FileStream(hostLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                if (start.Match(await reader.ReadToEndAsync()) is { Success: true } line)
                {
                    var host = Process.GetProcessById(int.Parse(line.Groups[1].Value));
                    _ = host.Handle;
                    return host;
                }
            }
            catch (IOException) { /* not written yet */ }
            await Task.Delay(100);
        }
        return null;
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
