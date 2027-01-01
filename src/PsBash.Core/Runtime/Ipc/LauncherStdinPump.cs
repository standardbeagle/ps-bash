namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// The launcher's stdin on its way to the host, for one exchange (docs/specs/executor-slots.md; the model:
/// models/races/stdin-on-request.kdl). Forwarding begins once the host ASKS for it (the command's first read, after it
/// started): what is read here is gone for whoever shares this stdin
/// (<c>while read f; do ps-bash -c ...; done &lt; list</c>), and a reset before the start is retried against a fresh host,
/// where it could not be replayed.
/// </summary>
internal sealed class LauncherStdinPump : IDisposable
{
    private readonly Stream _transport;
    private readonly CancellationTokenSource _stop = new();
    private Stream? _input; // taken by the first Start

    /// <param name="input">The launcher's stdin, or null when none is to be forwarded.</param>
    /// <param name="transport">The connection to the host.</param>
    public LauncherStdinPump(Stream? input, Stream transport)
    {
        _input = input;
        _transport = transport;
    }

    /// <summary>The host asked: start forwarding. A second call does nothing.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _input, null) is not { } input) return;
        var stop = _stop.Token;
        _ = Task.Run(() => PumpAsync(input, _transport, stop));
    }

    public void Stop()
    {
        try { _stop.Cancel(); } catch { /* disposed, or a callback of the abandoned read failed */ }
    }

    public void Dispose() => _stop.Dispose();

    /// <summary>
    /// Copy the launcher's stdin to the host as <c>STDIN:</c> frames (raw bytes, as read: a chunk goes out as
    /// soon as it arrives, so an interactive producer is not held back for a full buffer), then the
    /// end-of-input marker. Best effort: a failed write means the host is gone, which the response reader
    /// reports; a read blocked on the console cannot be cancelled and is simply abandoned at process exit.
    /// </summary>
    private static async Task PumpAsync(Stream input, Stream transport, CancellationToken ct)
    {
        var buffer = new byte[HostProtocol.MaxStdinChunkBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n;
                try { n = await input.ReadAsync(buffer, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or UnauthorizedAccessException)
                {
                    break; // unreadable stdin (closed handle, broken pipe) is end of input
                }
                if (n <= 0) break;
                await HostProtocol.WriteStdinFrameAsync(transport, buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            if (!ct.IsCancellationRequested)
                await HostProtocol.WriteStdinEofAsync(transport, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Host gone / command finished: nothing more to forward.
        }
    }
}
