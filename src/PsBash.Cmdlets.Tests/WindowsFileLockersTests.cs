using Xunit;

namespace PsBash.Cmdlets.Tests;

/// <summary>
/// The Restart Manager attribution behind <c>rm: cannot remove 'x': ... being used by another process [held by: ...]</c>.
/// Oracle note: bash unlinks open files, so there is no bash equivalent of "who holds this file".
/// </summary>
public class WindowsFileLockersTests
{
    [SkippableFact]
    public void Describe_AFileHeldOpenByThisProcess_NamesThisProcess()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Restart Manager is Windows-only");
        var dir = Directory.CreateTempSubdirectory("ps-bash-lockers-").FullName;
        try
        {
            var file = Path.Combine(dir, "held.txt");
            using var held = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.Read);   // no FileShare.Delete

            // This process holds the file, so it is named in every logon: by the Restart Manager in an interactive
            // one, by the handle table where the Restart Manager refuses (ssh, a service - or a scanner such as
            // Defender holding the fresh file too).
            Assert.Contains(Self, WindowsFileLockers.Describe(file));
            Assert.Contains(Self, WindowsFileLockers.Describe(dir));   // a directory reports its files' holders
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [SkippableFact]
    public void Describe_ADirectoryThatAnotherProcessUsesAsItsCwd_NamesThatProcess()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "working directories pin directories on Windows only");
        var dir = Directory.CreateTempSubdirectory("ps-bash-lockers-cwd-").FullName;
        System.Diagnostics.Process? child = null;
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 11 127.0.0.1 >nul")
            {
                WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true,
            };
            child = System.Diagnostics.Process.Start(psi)!;

            var described = WindowsFileLockers.Describe(dir);

            Assert.Contains($"pid {child.Id}, parent {Environment.ProcessId} (", described);
            Assert.Contains("ping -n 11", described);   // the command line is reported too
            Assert.Contains(", cwd ", described);
        }
        finally
        {
            try { child?.Kill(entireProcessTree: true); child?.WaitForExit(PsBash.Testing.HangGuard.LimitMs); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [SkippableFact]
    public void DeleteDirectoryForce_ADirectoryOurOwnCompatSessionUsesAsCwd_IsStillRemoved()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "working directories pin directories on Windows only");
        var dir = Directory.CreateTempSubdirectory("ps-bash-compat-cwd-").FullName;
        System.Diagnostics.Process? child = null;
        try
        {
            // Same command-line shape as pwsh's implicit Windows PowerShell compatibility session (-Version 5.1 -s...).
            var psi = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                "-Version 5.1 -sta -NoLogo -NoProfile -Command Start-Sleep -Seconds 3600")
            { WorkingDirectory = dir, UseShellExecute = false, CreateNoWindow = true };
            child = System.Diagnostics.Process.Start(psi)!;
            PsBash.Testing.HangGuard.SpinUntil(() => WindowsFileLockers.Describe(dir).Contains($"pid {child.Id}"));

            FileSystemHelpers.DeleteDirectoryForce(dir);

            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            try { child?.Kill(entireProcessTree: true); child?.WaitForExit(PsBash.Testing.HangGuard.LimitMs); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static string Self => $"pid {Environment.ProcessId}";

    [SkippableFact]
    public void HandleScan_NamesAnotherProcessOfThisUser_InAnyLogon()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "handle table is Windows-only");
        var dir = Directory.CreateTempSubdirectory("ps-bash-scan-").FullName;
        System.Diagnostics.Process? child = null;
        try
        {
            var file = Path.Combine(dir, "out.txt");
            // cmd holds its redirect target open (no delete sharing) for as long as ping runs.
            child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "cmd.exe", $"/c ping -n 30 127.0.0.1 > \"{file}\"") { UseShellExecute = false, CreateNoWindow = true })!;
            for (int i = 0; i < 100 && !File.Exists(file); i++) Thread.Sleep(50);

            // The scan directly: the path the Restart Manager hides wherever it answers.
            var holders = WindowsHandleScan.Find(new[] { file });
            Assert.NotNull(holders);
            Assert.Contains(holders!, h => h.Pid == child.Id && h.Name.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(WindowsHandleScan.Find(new[] { dir })!, h => h.Pid == child.Id);   // a directory: anything under it

            Assert.Contains($"pid {child.Id}", WindowsFileLockers.Describe(file));
        }
        finally
        {
            try { child?.Kill(entireProcessTree: true); child?.WaitForExit(PsBash.Testing.HangGuard.LimitMs); } catch { }
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [SkippableFact]
    public void HandleScan_AFileNobodyHolds_HasNoHolders()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "handle table is Windows-only");
        var dir = Directory.CreateTempSubdirectory("ps-bash-scan-").FullName;
        try
        {
            var file = Path.Combine(dir, "free.txt");
            File.WriteAllText(file, "x");
            Assert.Empty(WindowsHandleScan.Find(new[] { file })!);
            Assert.Empty(WindowsHandleScan.Find(new[] { Path.Combine(dir, "missing") })!);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [SkippableFact]
    public void Describe_AFileNobodyHolds_IsEmpty_AndAMissingPathNeverThrows()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Restart Manager is Windows-only");
        var dir = Directory.CreateTempSubdirectory("ps-bash-lockers-").FullName;
        try
        {
            var file = Path.Combine(dir, "free.txt");
            File.WriteAllText(file, "x");

            // In a logon where the Restart Manager refuses every query (ssh, a service) its refusal used to be
            // reported as "a protected process" holding this file. Nothing holds it, so nothing is reported.
            Assert.Equal("", WindowsFileLockers.Describe(file));
            Assert.Equal("", WindowsFileLockers.Describe(Path.Combine(dir, "missing")));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }
}
