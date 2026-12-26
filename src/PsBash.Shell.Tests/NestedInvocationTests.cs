using System.Diagnostics;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Shell.Tests;

/// <summary>
/// A ps-bash started BY a command that a ps-bash host is executing (nested <c>bash -c</c>, awk
/// <c>"cmd" | getline</c>) must never reuse the host that is running its parent: that host holds
/// its process-wide exec gate for the parent's command, so the child would queue behind the very
/// command that is waiting for it (deadlock / reset connection). Covers an explicit
/// <c>PSBASH_IPC_ENDPOINT</c> and the default per-session endpoint, one and two levels deep.
/// </summary>
[Trait("Category", "Integration")]
public class NestedInvocationTests
{
    private static readonly string? PsBashExe = InteractiveShellHarness.FindPsBashBinary();

    private static async Task<(int Exit, string Out, string Err)> RunAsync(
        ProcessStartInfo psi, TimeSpan timeout)
    {
        psi.RedirectStandardOutput = true; psi.StandardOutputEncoding ??= System.Text.Encoding.UTF8;
        psi.RedirectStandardError = true; psi.StandardErrorEncoding ??= System.Text.Encoding.UTF8;
        psi.UseShellExecute = false;
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        // Only a hang guard: never under HangGuard.Limit (a slow nested start is not a deadlock).
        if (timeout < PsBash.Testing.HangGuard.Limit) timeout = PsBash.Testing.HangGuard.Limit;
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            throw new Xunit.Sdk.XunitException(
                $"nested invocation did not finish within {timeout.TotalSeconds}s (deadlock). stdout={await so} stderr={await se}");
        }
        return (p.ExitCode, await so, await se);
    }

    private static ProcessStartInfo ExplicitEndpoint(string script, int idleSecs = 3)
    {
        var psi = PsBashTestProcess.Create(new[] { "-c", script }, ipcEndpoint: PsBashTestProcess.CreateEndpoint());
        psi.Environment["PSBASH_HOST_IDLE_SECS"] = idleSecs.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return psi;
    }

    [SkippableFact]
    public async Task NestedBashC_ExplicitEndpoint_OneLevel_Completes()
    {
        Skip.If(PsBashExe is null, "built ps-bash required");
        var r = await RunAsync(ExplicitEndpoint("bash -c 'echo hi'"), TimeSpan.FromSeconds(90));
        Assert.Equal("hi", r.Out.Trim());
        Assert.Equal(0, r.Exit);
    }

    [SkippableFact]
    public async Task NestedBashC_ExplicitEndpoint_TwoLevels_Completes()
    {
        Skip.If(PsBashExe is null, "built ps-bash required");
        var r = await RunAsync(ExplicitEndpoint("bash -c \"bash -c 'echo deep'\""), TimeSpan.FromSeconds(120));
        Assert.Equal("deep", r.Out.Trim());
        Assert.Equal(0, r.Exit);
    }

    [SkippableFact]
    public async Task NestedBashC_RepeatedCalls_ReuseOneWarmNestedHost()
    {
        Skip.If(PsBashExe is null, "built ps-bash required");
        // $$ is the PID of the host process running the command. Both nested calls must land on
        // the SAME nested daemon (not a fresh private host each), distinct from the outer host;
        // a doubly nested call lands on a third (depth 2) host.
        // The hosts' idle window is the hang guard's (the nested daemon's is then the product's own 60 s cap,
        // HostIdleWindow.NestedSecs): with 3 s, a loaded box that took over 3 s between the two calls retired the nested
        // daemon in between, and "reused" depended on speed. The hosts are killed at the end instead of idling out.
        var psi = ExplicitEndpoint(
            "a=$(bash -c 'echo $$'); b=$(bash -c 'echo $$'); " +
            "c=$(bash -c \"bash -c 'echo \\$\\$'\"); echo \"$a $b $c $$\"",
            idleSecs: (int)PsBash.Testing.HangGuard.Limit.TotalSeconds);
        // The launcher path under test: a plain nested `bash -c` now runs in the caller's host (NestedShell).
        psi.Environment["PSBASH_NESTED"] = "process";
        var r = await RunAsync(psi, PsBash.Testing.HangGuard.Limit);
        var pids = r.Out.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var pid in pids)
            if (int.TryParse(pid, out var id))
                try { using var h = Process.GetProcessById(id); h.Kill(entireProcessTree: true); } catch { /* gone */ }
        Assert.Equal(0, r.Exit);
        Assert.Equal(4, pids.Length);
        Assert.Equal(pids[0], pids[1]);                 // reused nested host
        Assert.NotEqual(pids[0], pids[3]);              // not the outer host
        Assert.NotEqual(pids[2], pids[0]);              // depth 2 is its own host
        Assert.NotEqual(pids[2], pids[3]);
    }

    // A cmdlet that wrote Console.Error directly (nested `bash -c` relaying its child's stderr, awk "/dev/stderr",
    // `time`) reached the host's own fd 2 and was lost: `bash -c 'echo e >&2'` printed nothing anywhere.
    [SkippableFact]
    public async Task NestedBashC_Stderr_ReachesTheCaller_InOrderWithStdout()
    {
        Skip.If(PsBashExe is null, "built ps-bash required");
        var r = await RunAsync(
            ExplicitEndpoint(
                "bash -c 'echo nested-err >&2'; x=$(bash -c 'echo captured-err >&2' 2>&1); echo \"x=$x\"; " +
                "awk 'BEGIN { print \"awk-err\" > \"/dev/stderr\" }'"),
            TimeSpan.FromSeconds(90));
        Assert.Equal(0, r.Exit);
        Assert.Contains("nested-err", r.Err);
        Assert.Contains("awk-err", r.Err);
        Assert.Contains("x=captured-err", r.Out);
        Assert.DoesNotContain("nested-err", r.Out);
    }

    [SkippableFact]
    public async Task AwkGetlineFromCommand_ExplicitEndpoint_Completes()
    {
        Skip.If(PsBashExe is null, "built ps-bash required");
        var r = await RunAsync(
            ExplicitEndpoint("awk 'BEGIN { \"echo hi\" | getline x; print x }'"), TimeSpan.FromSeconds(90));
        Assert.Equal("hi", r.Out.Trim());
        Assert.Equal(0, r.Exit);
    }

    [SkippableFact]
    public async Task NestedBashC_DefaultSessionEndpoint_TwoLevels_Completes()
    {
        Skip.If(PsBashExe is null, "built ps-bash required");
        // Default (per-session) endpoint in an isolated runtime dir; no explicit endpoint.
        var tempRoot = Path.Combine(Path.GetTempPath(), "psb-nest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempRoot);
        try
        {
            var psi = PsBashTestProcess.Create(
                new[] { "-c", "bash -c \"bash -c 'echo deep'\"" }, isolatedIpc: false);
            psi.Environment["TEMP"] = tempRoot;
            psi.Environment["TMP"] = tempRoot;
            psi.Environment["TMPDIR"] = tempRoot;
            psi.Environment[IpcTransportFactory.EndpointEnvVar] = null;
            psi.Environment["PSBASH_SESSION"] = null;
            psi.Environment["PSBASH_PER_INVOCATION"] = "0";
            psi.Environment["PSBASH_HOST_IDLE_SECS"] = "3";
                var r = await RunAsync(psi, TimeSpan.FromSeconds(120));
            Assert.Equal("deep", r.Out.Trim());
            Assert.Equal(0, r.Exit);
        }
        finally
        {
            KillHostsUnder(Path.Combine(tempRoot, Path.GetFileName(PsBash.Core.Runtime.PsBashRuntimeDirectory.GetPath())));
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    // A nested ps-bash under the default per-session endpoint anchored a new session on the host running its parent
    // and started one more full daemon there (with its own slots), one per host: 19-21 hosts, 3.5 GB in one session.
    // It now joins the enclosing host's session: every host is the session base or one of its -x slots.
    // A second, unrelated session is busy in the same socket directory all the while, so joining the wrong one shows.
    // The hosts are found by the pids the commands print, wherever the sockets are. REGRESSION: the test looked only under
    // its own temp directory, but a temp path too long for a socket name moves the sockets out of it (macOS, Windows CI),
    // so it found no host there and said nothing about the session. longTemp makes every system take that path.
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NestedBashC_DefaultSessionEndpoint_JoinsTheSessionSlots_NoSecondDaemon(bool longTemp)
    {
        Skip.If(PsBashExe is null, "built ps-bash required");
        var tempRoot = Path.Combine(Path.GetTempPath(), "psb-nest-" + Guid.NewGuid().ToString("N")[..8]);
        var temp = longTemp ? Path.Combine(tempRoot, new string('t', 60)) : tempRoot;
        Directory.CreateDirectory(temp);
        var release = Path.Combine(tempRoot, "release");
        var pids = new List<int>();
        Process? other = null;
        try
        {
            other = Process.Start(Redirected(NestedSession(
                $"a=$(bash -c 'echo $$'); echo \"$a $$\"; until [ -e '{release.Replace('\\', '/')}' ]; do sleep 0.1; done",
                temp, session: "psb-nest-other")))!;
            var otherErr = other.StandardError.ReadToEndAsync();
            var otherLine = await other.StandardOutput.ReadLineAsync().WaitAsync(PsBash.Testing.HangGuard.Limit);
            Assert.False(otherLine is null, "the other session printed nothing: " + (other.HasExited ? await otherErr : ""));
            var (otherInner, otherOuter) = TwoPids(otherLine!, pids);

            var r = await RunAsync(NestedSession("a=$(bash -c 'echo $$'); echo \"$a $$\"", temp, session: null), TimeSpan.FromSeconds(120));
            Assert.True(r.Exit == 0, r.Err);
            var (inner, outer) = TwoPids(r.Out, pids);
            Assert.False(other.HasExited, "the other session ended before the check: " + (other.HasExited ? await otherErr : ""));

            var hosts = HostsNear(tempRoot, temp);
            string Endpoint(int pid) => Assert.Single(hosts, h => h.Pid == pid).Endpoint;
            var session = Endpoint(outer);
            Assert.Equal(session, IpcTransportFactory.BaseOfSlotEndpoint(session)); // the outer command: the session's own host
            Assert.Equal(session + "-x1", Endpoint(inner));                         // the nested one: its first slot
            // Every other host belongs to the other session: the nested call neither joined it nor started a third.
            var otherSession = Endpoint(otherOuter);
            Assert.NotEqual(session, otherSession);
            Assert.Equal(otherSession + "-x1", Endpoint(otherInner));
            Assert.Equal(2, hosts.Count(h => IpcTransportFactory.BaseOfSlotEndpoint(h.Endpoint) == session));
            // Named after the same user and temp directory: a daemon of its own would be one more session here.
            string Family(string endpoint) => endpoint[..(endpoint.LastIndexOf("-s", StringComparison.Ordinal) + 2)];
            Assert.Equal(4, hosts.Count(h => h.Endpoint.StartsWith(Family(session), StringComparison.Ordinal)));
        }
        finally
        {
            File.WriteAllText(release, "");
            if (other is not null)
            {
                try { await other.WaitForExitAsync().WaitAsync(PsBash.Testing.HangGuard.Limit); }
                catch (TimeoutException) { other.Kill(entireProcessTree: true); }
                other.Dispose();
            }
            foreach (var pid in pids)
                try { using var h = Process.GetProcessById(pid); h.Kill(entireProcessTree: true); } catch { /* gone */ }
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static ProcessStartInfo NestedSession(string script, string temp, string? session)
    {
        var psi = PsBashTestProcess.Create(new[] { "-c", script }, isolatedIpc: false);
        psi.Environment["TEMP"] = temp;
        psi.Environment["TMP"] = temp;
        psi.Environment["TMPDIR"] = temp;
        psi.Environment["XDG_RUNTIME_DIR"] = null;
        psi.Environment[IpcTransportFactory.EndpointEnvVar] = null;
        psi.Environment["PSBASH_SESSION"] = session;
        psi.Environment["PSBASH_PER_INVOCATION"] = "0";
        // The launcher path under test: a plain nested `bash -c` now runs in the caller's host (NestedShell).
        psi.Environment["PSBASH_NESTED"] = "process";
        psi.Environment["PSBASH_HOST_IDLE_SECS"] = "60";
        return psi;
    }

    private static ProcessStartInfo Redirected(ProcessStartInfo psi)
    {
        psi.RedirectStandardOutput = true; psi.StandardOutputEncoding ??= System.Text.Encoding.UTF8;
        psi.RedirectStandardError = true; psi.StandardErrorEncoding ??= System.Text.Encoding.UTF8;
        psi.UseShellExecute = false;
        return psi;
    }

    /// <summary>"inner outer", the pids of the hosts that ran the nested and the outer command: two different ones.</summary>
    private static (int Inner, int Outer) TwoPids(string line, List<int> seen)
    {
        var pids = line.Trim().Split(' ').Select(int.Parse).ToArray();
        seen.AddRange(pids);
        Assert.Equal(2, pids.Length);
        Assert.NotEqual(pids[0], pids[1]);
        return (pids[0], pids[1]);
    }

    /// <summary>
    /// The live hosts whose sidecars are where a launcher with this temp directory may put them: under it, or, when it is
    /// too long for a socket name, in the per-user directory (docs/specs/host-lifecycle-contract.md).
    /// </summary>
    private static List<HostMetadata> HostsNear(params string[] temps)
    {
        var dirs = new List<string>();
        foreach (var root in OperatingSystem.IsWindows()
                     ? temps.Append(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
                     : temps.Append("/tmp"))
        {
            dirs.AddRange(Directory.GetDirectories(root, "ps-bash*"));
            dirs.AddRange(Directory.GetDirectories(root, "psb-admin")); // Windows, with administrator rights
        }
        var hosts = new List<HostMetadata>();
        foreach (var dir in dirs.Distinct())
        {
            try { hosts.AddRange(HostMetadata.ReadAll(dir)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* another user's */ }
        }
        return hosts.Where(h => { try { using var p = Process.GetProcessById(h.Pid); return !p.HasExited; } catch (ArgumentException) { return false; } }).ToList();
    }

    private static void KillHostsUnder(string runtimeDir)
    {
        try
        {
            foreach (var f in Directory.GetFiles(runtimeDir, "*.host.json"))
            {
                var pid = HostMetadata.TryRead("unix", f[..^".host.json".Length])?.Pid;
                if (pid is > 0)
                {
                    try { using var h = Process.GetProcessById(pid.Value); h.Kill(entireProcessTree: true); }
                    catch { }
                }
            }
        }
        catch { }
    }
}
