using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using PsBash.Testing;
using Xunit;

namespace PsBash.Core.Tests.Runtime;

/// <summary>A live process that a scripted host's sidecar can name as its host. It does nothing, and ends with the test.</summary>
internal sealed class HostProcess : IDisposable
{
    private readonly Process _process;

    public HostProcess()
    {
        var psi = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 3600 127.0.0.1") { CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8 }
            : new ProcessStartInfo("sleep", "3600");
        psi.UseShellExecute = false;
        _process = Process.Start(psi)!;
        string? program = null;
        bool named = HangGuard.SpinUntil(() => (program = ProgramOnceLoaded()) is not null);
        if (!named) Dispose();
        Assert.True(named, "the process never named its program");
        Program = program!;
    }

    public int Pid => _process.Id;

    /// <summary>The program it runs, as the launcher reads it from the process.</summary>
    public string Program { get; }

    public bool HasExited => _process.HasExited;

    public void End()
    {
        _process.Kill();
        Assert.True(_process.WaitForExit(HangGuard.LimitMs));
    }

    public void Dispose()
    {
        try { _process.Kill(); } catch (InvalidOperationException) { }
        _process.Dispose();
    }

    /// <summary>Windows names no main module for a process that has only just started, and then ntdll.dll for a moment.</summary>
    private string? ProgramOnceLoaded()
    {
        _process.Refresh();
        string? program;
        try { program = _process.MainModule?.FileName; }
        catch (Win32Exception) { return null; }   // its modules are being loaded
        return OperatingSystem.IsWindows() && !string.Equals(Path.GetFileName(program), "ping.exe", StringComparison.OrdinalIgnoreCase)
            ? null : program;
    }
}
