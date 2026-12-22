using System.Diagnostics;
using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;
using PsBash.Testing;
using Xunit;

namespace PsBash.Host.Tests.Server;

/// <summary>
/// A host that cannot write its metadata file (process id, build) serves on, and says so in the host log.
/// REGRESSION: the write's result was ignored, so a host nobody could find by its file left no trace of why.
/// Oracle note (Directive 1): no bash oracle — ps-bash host lifecycle surface.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)] // PSBASH_IPC_ENDPOINT, PSBASH_HOST_LOG
public sealed class HostMetadataFailureTests
{
    [SkippableFact]
    public async Task HostThatCannotWriteItsMetadata_LogsTheError_AndServes()
    {
        var hostBinary = HostStartupStressTests.TryLocateHostBinary();
        Skip.If(hostBinary is null, "ps-bash-host binary not found — build src/PsBash.Host first");

        var dir = Path.Combine(Path.GetTempPath(), "ps-bash");
        Directory.CreateDirectory(dir);
        var endpoint = Path.Combine(dir, $"nometa-{Guid.NewGuid().ToString("N")[..8]}.sock");
        var blocker = HostMetadata.PathFor("unix", endpoint);
        Directory.CreateDirectory(blocker); // a directory has the file's name: no write there can succeed, on any system
        var log = endpoint + ".log";
        using var env = ProcessEnv.Set(
            (IpcTransportFactory.EndpointEnvVar, "unix:" + endpoint),
            ("PSBASH_HOST_LOG", log),
            ("PSBASH_HOST_IDLE_SECS", "30"));
        int? hostPid = null;
        try
        {
            using var cts = new CancellationTokenSource(HangGuard.Limit);
            await using (var worker = await IpcWorker.StartAsync(
                hostBinary!, startupTimeout: TimeSpan.FromSeconds(40), lifetime: Lifetime.Daemon, ct: cts.Token))
            {
                hostPid = int.Parse((await worker.QueryAsync("$PID", cts.Token)).Trim());
                Assert.Equal("served", (await worker.QueryAsync("'served'", cts.Token)).Trim());

                // The host binds before it writes the file, so the line can come after the first answer.
                string text;
                while (!(text = ReadShared(log)).Contains("host metadata not written") && !cts.IsCancellationRequested)
                    await Task.Delay(50);
                var line = Assert.Single(text.Split('\n'), l => l.Contains("host metadata not written"));
                Assert.Contains($"pid={hostPid} ", line);
                Assert.Contains(Path.GetFileName(blocker), line);
            }
        }
        finally
        {
            if (hostPid is { } pid)
                try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); p.WaitForExit(5000); } catch { }
            try { IpcTransportFactory.RetireEndpoint("unix", endpoint); } catch { }
            try { Directory.Delete(blocker); } catch { }
            try { File.Delete(log); } catch { }
        }
    }

    private static string ReadShared(string path)
    {
        if (!File.Exists(path)) return "";
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }
}
