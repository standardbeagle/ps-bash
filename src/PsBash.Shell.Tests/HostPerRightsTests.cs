using System.Diagnostics;
using System.Security.Principal;
using PsBash.Core.Runtime.Ipc;
using PsBash.Testing;
using Xunit;

namespace PsBash.Shell.Tests;

/// <summary>
/// Windows: ps-bash started as administrator and ps-bash started normally never share a host
/// (docs/specs/host-lifecycle-contract.md). Two real processes with different rights; <c>$$</c> is the host's pid.
/// Oracle note (qa-rubric Directive 1): bash has no shared host, so there is nothing to compare with.
/// </summary>
[Trait("Category", "Integration")]
public sealed class HostPerRightsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "r-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<int> _hosts = [];

    public HostPerRightsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var pid in _hosts.Distinct())
        {
            try { using var h = Process.GetProcessById(pid); h.Kill(entireProcessTree: true); h.WaitForExit(5000); }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { /* gone */ }
        }
        try { Directory.Delete(_dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneSessionName_TwoKindsOfRights_TwoHosts(bool administratorFirst)
    {
        SkipUnlessAdministrator();
        var setting = ("PSBASH_SESSION", "both");
        var first = HostPid(await RunAsync(administratorFirst, setting));
        var second = HostPid(await RunAsync(!administratorFirst, setting));
        Assert.NotEqual(first, second);
        // Each kind still reuses its own warm host.
        Assert.Equal(first, HostPid(await RunAsync(administratorFirst, setting)));
        Assert.Equal(second, HostPid(await RunAsync(!administratorFirst, setting)));
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEndpointOfTheOtherRights_IsRefused_AndItsHostLivesOn(bool administratorsHost)
    {
        SkipUnlessAdministrator();
        var setting = (IpcTransportFactory.EndpointEnvVar, "unix:" + Path.Combine(_dir, "e.sock"));
        var host = HostPid(await RunAsync(administratorsHost, setting));
        var other = await RunAsync(!administratorsHost, setting);
        Assert.EndsWith("rc=125", other.TrimEnd());
        Assert.Contains("administrator rights", other);
        Assert.Equal(host, HostPid(await RunAsync(administratorsHost, setting)));
    }

    [SkippableFact]
    public async Task HostStatus_AtAnEndpointOfTheOtherRights_SaysSoInOneLine()
    {
        SkipUnlessAdministrator();
        var setting = (IpcTransportFactory.EndpointEnvVar, "unix:" + Path.Combine(_dir, "s.sock"));
        HostPid(await RunAsync(administrator: false, setting));
        var status = await RunAsync(administrator: true, setting, "host status");
        Assert.EndsWith("rc=125", status.TrimEnd());
        Assert.Contains("administrator rights", status);
        Assert.DoesNotContain("Unhandled", status);
    }

    [SkippableFact]
    public async Task TheModuleOfAnAdministratorsHost_CannotBeChangedWithoutThoseRights()
    {
        SkipUnlessAdministrator();
        if (!OperatingSystem.IsWindows()) return;
        var setting = ("PSBASH_SESSION", "module");
        HostPid(await RunAsync(administrator: true, setting));
        Assert.Empty(Directory.GetDirectories(Path.Combine(_dir, "psb-admin"), "module-*"));
        var modules = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "ps-bash-modules");
        var copies = Directory.GetDirectories(modules, "module-*");
        Assert.NotEmpty(copies);
        HostPid(await RunAsync(administrator: false, setting)); // the host of the writes below, ended with the test
        foreach (var folder in copies.Append(modules))
        {
            var file = Path.Combine(folder, "write-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                // The same command writes to a folder of the user, and not here.
                Assert.EndsWith("rc=0", (await RunAsync(administrator: false, setting, $"-c \"echo x > '{Path.Combine(_dir, "mine")}'\"")).TrimEnd());
                Assert.DoesNotContain("rc=0", await RunAsync(administrator: false, setting, $"-c \"echo x > '{file}'\""));
                Assert.False(File.Exists(file));
            }
            finally { if (File.Exists(file)) File.Delete(file); } // the folder of an older build may be gone
        }
    }

    private static void SkipUnlessAdministrator()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows-only");
        if (!OperatingSystem.IsWindows()) return;
        using var me = WindowsIdentity.GetCurrent();
        Skip.IfNot(new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator),
            "needs a Windows administrator: only one can start a process without those rights as the same user");
    }

    private int HostPid(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(lines is [_, "rc=0"], output);
        int pid = int.Parse(lines[0], System.Globalization.CultureInfo.InvariantCulture);
        _hosts.Add(pid);
        return pid;
    }

    /// <summary>One launcher with or without administrator rights, through the same batch file; its output and <c>rc=N</c>.</summary>
    private async Task<string> RunAsync(bool administrator, (string Name, string Value) setting, string arguments = "-c \"echo $$\"")
    {
        var name = Path.Combine(_dir, Guid.NewGuid().ToString("N")[..8]);
        string script = name + ".cmd", output = name + ".out", done = name + ".done";
        var exe = InteractiveShellHarness.FindPsBashBinary() ?? throw new InvalidOperationException("ps-bash binary not found");
        await File.WriteAllLinesAsync(script,
        [
            "@echo off",
            "set PSBASH_SESSION=", "set PSBASH_IPC_ENDPOINT=",
            $"set \"TEMP={_dir}\"", $"set \"TMP={_dir}\"",
            "set PSBASH_PER_INVOCATION=0", "set PSBASH_HOST_IDLE_SECS=60", "set PSBASH_NO_WARN=1",
            $"set \"{setting.Name}={setting.Value}\"",
            $"\"{exe}\" {arguments} > \"{output}\" 2>&1 < nul",
            $">> \"{output}\" echo rc=%ERRORLEVEL%",   // the redirection first: `=0>>` would redirect handle 0
            $"> \"{done}\" echo done",
        ]);
        var psi = new ProcessStartInfo { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _dir };
        if (administrator)
        {
            psi.FileName = "cmd.exe";
            psi.Arguments = $"/d /c \"{script}\"";
        }
        else
        {
            // Same user, administrator rights taken away. runas returns at once; the batch file reports when it is done.
            psi.FileName = "runas.exe";
            psi.Arguments = $"/trustlevel:0x20000 \"cmd.exe /d /c \\\"{script}\\\"\"";
        }
        using (var p = Process.Start(psi)!) await p.WaitForExitAsync().WaitAsync(HangGuard.Limit);
        var clock = Stopwatch.StartNew();
        while (!File.Exists(done))
        {
            Assert.True(clock.Elapsed < HangGuard.Limit, "the launcher did not end: " + psi.Arguments);
            await Task.Delay(100);
        }
        return await File.ReadAllTextAsync(output);
    }
}
