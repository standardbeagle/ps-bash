using System.Diagnostics;
using System.Runtime.InteropServices;

namespace PsBash.Cmdlets.Tests;

/// <summary>Creates a hard link with the OS primitive (Windows <c>CreateHardLinkW</c>, Unix <c>ln</c>); .NET has no API.</summary>
internal static class TestHardLink
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string newName, string existing, IntPtr security);

    public static void Create(string newPath, string existingPath)
    {
        bool ok;
        if (OperatingSystem.IsWindows()) ok = CreateHardLinkW(newPath, existingPath, IntPtr.Zero);
        else
        {
            var psi = new ProcessStartInfo("ln") { CreateNoWindow = true };
            psi.ArgumentList.Add(existingPath);
            psi.ArgumentList.Add(newPath);
            using var p = Process.Start(psi)!;
            p.WaitForExit(PsBash.Testing.HangGuard.LimitMs);
            ok = p.ExitCode == 0;
        }
        if (!ok) throw new InvalidOperationException($"test setup: could not hard-link {newPath} -> {existingPath}");
    }
}
