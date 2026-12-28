using System.Text;
using PsBash.Core.Runtime;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Runtime;

/// <summary>
/// The launcher takes its own stdin only when the host asks (<see cref="HostProtocol.StdinWantedSentinel"/>): what it
/// reads is gone for whoever shares that stdin. Drives <see cref="IpcWorker"/> against a scripted host on a real socket.
/// Model: <c>models/races/stdin-on-request.kdl</c>.
/// </summary>
public sealed class IpcWorkerStdinWantedTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task NotAsked_TheStdinIsNeverRead()
    {
        var stdin = new CountingStream("a\nb\n");
        var (exit, frames) = await RunAsync(stdin, async (stream, ct) =>
        {
            await HostProtocol.WriteStartedAsync(stream, ct);
            await HostProtocol.WriteResponseLineAsync(stream, "out", ct);
            await Task.Delay(300, ct); // room for a launcher that forwards at the start to do it
            return "";
        });

        Assert.Equal(0, exit);
        Assert.Equal("", frames);
        Assert.Equal(0, stdin.Reads);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task Asked_TheStdinIsForwardedOnce_HoweverOftenTheHostAsks(int requests)
    {
        var stdin = new CountingStream("a\nb\n");
        var (exit, frames) = await RunAsync(stdin, async (stream, ct) =>
        {
            await HostProtocol.WriteStartedAsync(stream, ct);
            for (int i = 0; i < requests; i++) await HostProtocol.WriteStdinWantedAsync(stream, ct);

            var got = new StringBuilder();
            var reader = new HostProtocol.FrameLineReader(stream);
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                Assert.True(HostProtocol.TryParseStdinFrame(line, out var bytes, out var eof), line);
                if (eof) break;
                got.Append(Encoding.UTF8.GetString(bytes!));
            }
            return got.ToString();
        });

        Assert.Equal(0, exit);
        Assert.Equal("a\nb\n", frames);
        Assert.Equal(2, stdin.Reads); // the data, then the end: a second pump would read once more
    }

    /// <summary>Run one command against a host that answers it with <paramref name="command"/>, then EXIT 0.</summary>
    private static async Task<(int Exit, string Frames)> RunAsync(
        Stream stdin, Func<Stream, CancellationToken, Task<string>> command)
    {
        var endpoint = Path.Combine(Path.GetTempPath(), "ps-bash", $"sw-{Guid.NewGuid():N}.sock");
        Directory.CreateDirectory(Path.GetDirectoryName(endpoint)!);
        using var cts = new CancellationTokenSource(Limit);
        await using var transport = new UnixSocketTransport(endpoint);
        await transport.ListenAsync(cts.Token);
        var frames = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task HandleAsync(Stream stream)
        {
            await using (stream)
            {
                var mode = await HostProtocol.ReadRequestAsync(stream, cts.Token);
                if (mode is Mode.Command { StdinFollows: true })
                {
                    try { frames.TrySetResult(await command(stream, cts.Token)); }
                    catch (Exception ex) { frames.TrySetException(ex); return; }
                }
                else if (mode is Mode.Health)
                {
                    await HostProtocol.WriteResponseLineAsync(stream, HostProtocol.HealthPayload, cts.Token);
                }
                await HostProtocol.WriteExitAsync(stream, 0, cts.Token);
            }
        }

        var loop = Task.Run(async () =>
        {
            try { while (true) _ = HandleAsync(await transport.AcceptAsync(cts.Token)); }
            catch (Exception) when (cts.IsCancellationRequested) { }
        });
        try
        {
            await using var worker = IpcWorker.ConnectForTest(
                "unix", endpoint, Path.Combine(Path.GetTempPath(), "ps-bash-host-fake"));
            worker.LauncherStdin = stdin;
            worker.OutputCallback = _ => { };
            var exit = await worker.ExecuteAsync("read x", cts.Token);
            return (exit, await frames.Task.WaitAsync(cts.Token));
        }
        finally
        {
            cts.Cancel();
            await loop;
        }
    }

    private sealed class CountingStream(string text) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        private int _reads;
        internal int Reads => Volatile.Read(ref _reads);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _reads);
            return base.ReadAsync(buffer, cancellationToken);
        }
    }
}
