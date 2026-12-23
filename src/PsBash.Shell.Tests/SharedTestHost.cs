using System.Diagnostics;
using System.Text;
using PsBash.Core.Runtime.Ipc;

namespace PsBash.Shell.Tests;

/// <summary>
/// One private daemon, used by several launchers one after another: each launcher is a caller with its own environment, the
/// host is the same process. For what one caller must not get from another. Dispose ends the host.
/// </summary>
internal sealed class SharedTestHost : IDisposable
{
    private readonly string _endpoint = PsBashTestProcess.CreateEndpoint();

    /// <summary>Run <c>ps-bash -c script</c>. A null value in <paramref name="env"/> removes the variable.</summary>
    public Task<(int Exit, string Stdout, string Stderr)> RunAsync(
        string script, IReadOnlyDictionary<string, string?>? env = null, string? cwd = null, TimeSpan? limit = null)
        => RunArgsAsync(["-c", script], env, cwd, limit);

    /// <summary>Run <c>ps-bash</c> with <paramref name="args"/>, a script file for one.</summary>
    public async Task<(int Exit, string Stdout, string Stderr)> RunArgsAsync(
        string[] args, IReadOnlyDictionary<string, string?>? env = null, string? cwd = null, TimeSpan? limit = null)
    {
        var bound = limit ?? TimeSpan.FromSeconds(60);
        var psi = PsBashTestProcess.Create(args, workingDirectory: cwd, env: env, ipcEndpoint: _endpoint);
        psi.RedirectStandardOutput = psi.RedirectStandardError = psi.RedirectStandardInput = true;
        psi.StandardOutputEncoding ??= Encoding.UTF8;
        psi.StandardErrorEncoding ??= Encoding.UTF8;
        psi.UseShellExecute = false;
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("ps-bash did not start");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(bound); }
        catch (TimeoutException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* it just ended */ }
            throw new TimeoutException($"ps-bash {string.Join(' ', args)} did not end within {bound.TotalSeconds} s");
        }
        return (process.ExitCode, await stdout.WaitAsync(bound), await stderr.WaitAsync(bound));
    }

    /// <summary>The host's process id, so a test can assert that its callers met in one host.</summary>
    public int Pid()
    {
        var colon = _endpoint.IndexOf(':');
        for (var deadline = DateTime.UtcNow.AddSeconds(10); ; Thread.Sleep(50))
        {
            if (HostMetadata.TryRead(_endpoint[..colon], _endpoint[(colon + 1)..])?.Pid is > 0 and var pid) return pid;
            if (DateTime.UtcNow > deadline) throw new InvalidOperationException("host sidecar never appeared");
        }
    }

    public void Dispose()
    {
        var colon = _endpoint.IndexOf(':');
        if (HostMetadata.TryRead(_endpoint[..colon], _endpoint[(colon + 1)..])?.Pid is not (> 0 and var pid)) return;
        try
        {
            using var host = Process.GetProcessById(pid);
            host.Kill(entireProcessTree: true);
            host.WaitForExit(TimeSpan.FromSeconds(10)); // it holds its module copy until it is gone
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { /* already gone */ }
    }
}
