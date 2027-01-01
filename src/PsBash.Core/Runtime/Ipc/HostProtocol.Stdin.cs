using System.Text;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>The launcher's stdin on its way to the command, as frames after the request.</summary>
public static partial class HostProtocol
{
    /// <summary>
    /// Request header (Command frames only, in the header block next to <c>ENV:</c>) announcing that
    /// the launcher can forward ITS OWN stdin: once the host has asked (<see cref="StdinWantedSentinel"/>), zero or
    /// more <see cref="StdinFramePrefix"/> frames and then one <see cref="StdinEofSentinel"/>. Absent =
    /// no stdin follows, and the host never asks.
    /// </summary>
    public const string StdinFeedHeader = "STDIN-FEED:1";

    /// <summary>
    /// Launcher-to-host stdin data frame, sent on the request stream AFTER the request's END
    /// sentinel while the command runs: <c>STDIN:&lt;base64 bytes&gt;</c>. The payload is raw bytes
    /// (a chunk may end mid-character); the host decodes them with the
    /// <see cref="PsBash.Core.RawBytes"/> codec. One physical line per frame, like every other frame.
    /// </summary>
    public const string StdinFramePrefix = "STDIN:";

    /// <summary>Launcher-to-host end-of-input marker closing the stdin frames (launcher stdin hit EOF).</summary>
    public const string StdinEofSentinel = "<<<STDIN-EOF>>>";

    /// <summary>Largest raw stdin chunk the launcher puts in ONE frame (base64 stays far under <see cref="MaxLineBytes"/>).</summary>
    public const int MaxStdinChunkBytes = 48 * 1024;

    /// <summary>
    /// Host-to-launcher: the command is about to read its stdin for the first time, so the launcher starts forwarding its
    /// own (<see cref="StdinFeedHeader"/>). Sent at most once per command, between <see cref="StartedSentinel"/> and EXIT.
    /// Until then the launcher takes nothing: what it reads is gone for whoever shares that stdin, so in
    /// <c>while read -r f; do ps-bash -c 'read x &lt;&lt;&lt; q'; done &lt; list</c> the loop lost the rest of its list.
    /// </summary>
    public const string StdinWantedSentinel = "<<<STDIN-WANTED>>>";

    /// <summary>Write the <see cref="StdinWantedSentinel"/> frame.</summary>
    public static async Task WriteStdinWantedAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        await stream.WriteAsync(RawBytes.GetBytes(StdinWantedSentinel + "\n"), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Write one stdin data frame (<paramref name="bytes"/> must not exceed <see cref="MaxStdinChunkBytes"/>).</summary>
    public static async Task WriteStdinFrameAsync(Stream stream, ReadOnlyMemory<byte> bytes, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var line = StdinFramePrefix + Convert.ToBase64String(bytes.Span) + "\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(line), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Write the end-of-input marker.</summary>
    public static async Task WriteStdinEofAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(StdinEofSentinel + "\n"), ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Classify one launcher-to-host line read after the request: a data frame (payload decoded into
    /// <paramref name="bytes"/>), the end-of-input marker (<paramref name="eof"/>), or anything else
    /// (returns false).
    /// </summary>
    public static bool TryParseStdinFrame(string line, out byte[]? bytes, out bool eof)
    {
        bytes = null;
        eof = false;
        if (line == StdinEofSentinel) { eof = true; return true; }
        if (!line.StartsWith(StdinFramePrefix, StringComparison.Ordinal)) return false;
        try { bytes = Convert.FromBase64String(line[StdinFramePrefix.Length..]); return true; }
        catch (FormatException) { return false; }
    }

    /// <summary>
    /// Public, read-ahead line reader over a connection stream for the host's stdin-frame pump: after the
    /// request has been consumed the stream carries only launcher-to-host stdin frames, so a single buffered
    /// consumer is safe (and a 64 KB frame must not cost one read per byte).
    /// </summary>
    public sealed class FrameLineReader
    {
        private readonly StreamLineReader _reader;

        public FrameLineReader(Stream stream) => _reader = new StreamLineReader(stream, readAhead: true);

        /// <summary>The next LF-terminated line, or null at end of stream.</summary>
        public Task<string?> ReadLineAsync(CancellationToken ct) => _reader.ReadLineAsync(ct);
    }
}
