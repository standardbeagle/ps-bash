using PsBash.Core.Runtime.Ipc;
using PsBash.Host.Server;
using Xunit;
using PsBash.Testing;

namespace PsBash.Host.Tests.Server;

public sealed class LauncherStdinFeedTests
{
    [Fact]
    public async Task Pump_DrainsPastTheMemoryBound_SoPeerEofIsStillSeen_AndOrderSurvivesTheSpill()
    {
        // A command that never reads stdin must not park the pump: a parked pump cannot see the
        // launcher disconnect. 200 x 48 KiB is well past MaxMemoryBytes and nobody consumes it here.
        const int chunks = 200;
        var wire = new MemoryStream();
        for (int i = 0; i < chunks; i++)
        {
            var line = new byte[HostProtocol.MaxStdinChunkBytes];
            Array.Fill(line, (byte)'a', 0, line.Length - 1);
            line[^1] = (byte)'\n';
            await HostProtocol.WriteStdinFrameAsync(wire, line);
        }
        wire.Position = 0; // no EOF marker: the peer simply closes

        using var feed = new LauncherStdinFeed(CancellationToken.None);
        bool peerGone = await feed.PumpAsync(wire, CancellationToken.None).WaitAsync(HangGuard.Limit);
        Assert.True(peerGone);

        var cursor = feed.CreateCursor();
        int records = 0;
        while (cursor.TryDequeue(CancellationToken.None, out _)) records++;
        Assert.Equal(chunks, records);
    }

    [Fact]
    public async Task TheLauncherIsAsked_AtTheFirstRead_AndOnlyOnce()
    {
        var wire = new MemoryStream();
        await HostProtocol.WriteStdinFrameAsync(wire, "a\nb\n"u8.ToArray());
        await HostProtocol.WriteStdinFrameAsync(wire, "c\n"u8.ToArray());
        await HostProtocol.WriteStdinEofAsync(wire);
        wire.Position = 0;

        int asked = 0;
        using var feed = new LauncherStdinFeed(CancellationToken.None) { AskLauncher = () => asked++ };
        var cursor = feed.CreateCursor();
        await feed.PumpAsync(wire, CancellationToken.None).WaitAsync(HangGuard.Limit);
        Assert.Equal(0, asked);

        var read = new List<object?>();
        while (cursor.TryDequeue(CancellationToken.None, out var record)) read.Add(record);
        Assert.Equal(new object?[] { "a", "b", "c" }, read);
        Assert.Equal(1, asked);
    }

    [Fact]
    public void TheLauncherIsNotAsked_ByAReadThatIsAlreadyCancelled()
    {
        int asked = 0;
        using var stopped = new CancellationTokenSource();
        using var feed = new LauncherStdinFeed(stopped.Token) { AskLauncher = () => asked++ };
        var cursor = feed.CreateCursor();

        Assert.Throws<OperationCanceledException>(() => cursor.TryDequeue(new CancellationToken(canceled: true), out _));
        Assert.Equal(0, asked);

        stopped.Cancel(); // the command itself is stopped: its reads see the end of input
        Assert.False(cursor.TryDequeue(CancellationToken.None, out _));
        Assert.Equal(0, asked);
    }
}
