using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Runtime.Ipc;

/// <summary>
/// Once the host's EXIT frame is read the command is over: a cancellation that fires while the reader waits for the
/// trailing prompt-ready sentinel or the host's close is not the command's. REGRESSION (DEMOS.md R11): the launcher's
/// idle timer (<c>--timeout</c>) is part of the read's token and is armed only by data frames, so a host that sent
/// EXIT but closed the connection late let the timer fire in that window; the read threw, and a command that had
/// printed everything and finished exited 124 "no output from host for 2s".
/// </summary>
public class PostExitCancelTests
{
    /// <summary>Serves <paramref name="prefix"/>, then blocks (honouring cancellation) as a host that never closes.</summary>
    private sealed class OpenEndedStream(byte[] prefix) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_pos < prefix.Length)
            {
                int n = Math.Min(buffer.Length, prefix.Length - _pos);
                prefix.AsMemory(_pos, n).CopyTo(buffer);
                _pos += n;
                return n;
            }
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
            => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }

    [Fact]
    public async Task ReadResponse_CancelledAfterExit_ReturnsTheExitCode()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "step 5");
        await HostProtocol.WriteExitAsync(ms, 0);
        var stream = new OpenEndedStream(ms.ToArray());

        // Fires after EXIT was read but well inside the post-EXIT sentinel window: the idle timer of the bug.
        using var idle = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var lines = new List<string>();
        var code = await HostProtocol.ReadResponseAsync(stream, (line, _) => lines.Add(line), idle.Token);

        Assert.Equal(0, code);
        Assert.Equal(new[] { "step 5" }, lines);
    }

    [Fact]
    public async Task ReadResponse_CancelledBeforeExit_StillThrows()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "step 1");
        var stream = new OpenEndedStream(ms.ToArray());

        using var idle = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => HostProtocol.ReadResponseAsync(stream, (_, _) => { }, idle.Token));
    }
}
