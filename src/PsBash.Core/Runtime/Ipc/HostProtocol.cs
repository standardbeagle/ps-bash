namespace PsBash.Core.Runtime.Ipc;

/// <summary>
/// Stream discriminator for host → launcher response data lines. REFACTOR-4:
/// every host output stream flows through the IPC channel — the launcher routes
/// each frame to the matching launcher stream by this tag. <see cref="Stdout"/>
/// frames are wire-identical to the pre-REFACTOR-4 untagged data line so older
/// readers and existing fixtures round-trip byte-for-byte; <see cref="Stderr"/>
/// frames carry an explicit <c>STDERR:</c> prefix.
/// </summary>
public enum StreamTag
{
    /// <summary>Default. Wire form: bare base64 data line (back-compat with pre-REFACTOR-4).</summary>
    Stdout = 0,

    /// <summary>Wire form: <c>STDERR:</c> + base64 data line. Routed to the launcher's Console.Error.</summary>
    Stderr = 1,
}

/// <summary>
/// Wire-protocol framing for the ps-bash host/launcher IPC channel. Reuses
/// the worker sentinel format byte-for-byte: <c>&lt;&lt;&lt;END&gt;&gt;&gt;</c>
/// terminates a request body and <c>&lt;&lt;&lt;EXIT:N&gt;&gt;&gt;</c> terminates a
/// response stream. A single new <c>MODE:&lt;kind&gt;</c> header line precedes
/// each request so the dispatcher (T05a) can route Command/Stdin/Script/Interactive
/// without reading the body.
/// </summary>
/// <remarks>
/// Encoding: UTF-8, no BOM, with escaped-byte markers (<see cref="PsBash.Core.RawBytes"/>: an invalid UTF-8
/// byte in a payload travels as itself, never as U+FFFD). Line terminator on the wire is LF (<c>\n</c>);
/// readers tolerate CRLF for cross-platform robustness. Fields that may contain
/// newlines (script path, argv elements, script body) are base64-encoded so
/// every protocol line is a single physical line.
/// The parts: <c>HostProtocol.Request.cs</c>, <c>HostProtocol.Stdin.cs</c>, <c>HostProtocol.Response.cs</c>,
/// <c>HostProtocol.BuildIdentity.cs</c>; here is what they share.
/// </remarks>
public static partial class HostProtocol
{
    /// <summary>
    /// IPC protocol version. PTY-6 minor bump 2 → 3: adds the
    /// <see cref="BusySentinel"/> and <see cref="HostExitingSentinel"/>
    /// foreground/background-handoff lifecycle events. The bump is
    /// backward-compatible — both events are emitted ONLY in
    /// <see cref="SessionMode.Interactive"/>, exactly like PTY-4's
    /// <see cref="PromptReadySentinel"/> and PTY-4's <c>SESSION:</c> header. A
    /// pre-PTY-6 launcher running framed mode never sees them; a pre-PTY-6
    /// host simply never emits them and the launcher's handoff state machine
    /// stays in its initial state. No request-frame wire format changed.
    /// <para>
    /// 3 → 4: a Command / Stdin body may travel as <see cref="BodyHeaderPrefix"/> lines (see
    /// <see cref="AppendCommandBody"/>). That one IS a request-frame change, in both directions: an older host runs
    /// each <c>BODY:&lt;base64&gt;</c> line as bash text, and a newer host decodes an older launcher's raw body whose
    /// first line starts with <c>BODY:</c>. The health payload and the sidecar carry this number, so either side sees
    /// the other as Obsolete and never sends it a command (the build identity alone does not: it is the version
    /// string, plus a file stamp only in the sidecar, and a host with no sidecar matches on the payload alone).
    /// </para>
    /// <para>
    /// 4 → 5: the launcher forwards its stdin only once the host asks for it (<see cref="StdinWantedSentinel"/>). An older
    /// host never asks, so a command that reads stdin would wait for ever; an older launcher would print the frame.
    /// </para>
    /// </summary>
    public const int ProtocolVersion = 5;

    /// <summary>
    /// Hard per-frame line cap enforced by <see cref="StreamLineReader"/>. A frame
    /// whose raw bytes exceed this is a malformed/foreign-host protocol error, NOT
    /// a broken connection, so it is surfaced as
    /// <see cref="FrameSizeExceededException"/> rather than a plain
    /// <see cref="IOException"/> (which the launcher retries as a transport reset).
    /// <see cref="WriteResponseLineAsync(Stream, string, StreamTag, CancellationToken)"/>
    /// keeps every emitted frame well below it by splitting oversized payloads.
    /// </summary>
    internal const int MaxLineBytes = 1 * 1024 * 1024; // 1 MB

    public const string EndSentinel = "<<<END>>>";

    private static string EncodeBase64(string s)
        => Convert.ToBase64String(RawBytes.GetBytes(s));

    private static string DecodeBase64(string s)
        => RawBytes.GetString(Convert.FromBase64String(s));

    /// <summary>
    /// UTF-8 line reader that tolerates CRLF or LF and returns null at EOF.
    ///
    /// <para>In the default read-ahead mode it reads into a shared buffer and
    /// scans for the LF terminator, so a long line costs a handful of reads
    /// rather than one per byte. This is used for the response stream, which is
    /// read by a single consumer start-to-finish: buffering past a frame boundary
    /// is safe because later calls resume from the unconsumed region.</para>
    ///
    /// <para>The request reader passes <c>readAhead: false</c>. The request and the
    /// response share one duplex channel, so the request reader must NOT pull bytes
    /// past the END sentinel into its own buffer — the response is written after the
    /// request is fully consumed, and an over-read would both steal nothing in
    /// production and break single-buffer/duplex test doubles. Exact mode keeps the
    /// historical one-byte-per-read frame-boundary guarantee.</para>
    /// </summary>
    private sealed class StreamLineReader
    {
        private const int ReadChunkBytes = 64 * 1024;
        private readonly Stream _stream;
        private readonly bool _readAhead;
        private readonly byte[] _buf = new byte[ReadChunkBytes];
        private readonly byte[] _one = new byte[1];
        private int _start; // first unconsumed byte in _buf
        private int _end;   // one past the last valid byte in _buf
        private readonly List<byte> _line = new(256);

        public StreamLineReader(Stream stream, bool readAhead = true)
        {
            _stream = stream;
            _readAhead = readAhead;
        }

        public async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            _line.Clear();
            if (!_readAhead) return await ReadLineExactAsync(ct).ConfigureAwait(false);

            while (true)
            {
                while (_start < _end)
                {
                    byte b = _buf[_start++];
                    if (b == (byte)'\n')
                    {
                        if (_line.Count > 0 && _line[^1] == (byte)'\r') _line.RemoveAt(_line.Count - 1);
                        return RawBytes.GetString(_line.ToArray());
                    }
                    _line.Add(b);
                    if (_line.Count > MaxLineBytes)
                        throw new FrameSizeExceededException(
                            $"IPC line exceeded {MaxLineBytes / 1024} KB limit — possible malformed frame");
                }

                int n = await _stream.ReadAsync(_buf.AsMemory(), ct).ConfigureAwait(false);
                if (n == 0)
                    return _line.Count == 0 ? null : RawBytes.GetString(_line.ToArray());
                _start = 0;
                _end = n;
            }
        }

        private async Task<string?> ReadLineExactAsync(CancellationToken ct)
        {
            while (true)
            {
                int n = await _stream.ReadAsync(_one.AsMemory(), ct).ConfigureAwait(false);
                if (n == 0)
                    return _line.Count == 0 ? null : RawBytes.GetString(_line.ToArray());
                byte b = _one[0];
                if (b == (byte)'\n')
                {
                    if (_line.Count > 0 && _line[^1] == (byte)'\r') _line.RemoveAt(_line.Count - 1);
                    return RawBytes.GetString(_line.ToArray());
                }
                _line.Add(b);
                if (_line.Count > MaxLineBytes)
                    throw new FrameSizeExceededException(
                        $"IPC line exceeded {MaxLineBytes / 1024} KB limit — possible malformed frame");
            }
        }
    }

    /// <summary>
    /// A frame violated the wire's <see cref="MaxLineBytes"/> cap. This is a
    /// protocol/data error — the connection itself is fine — so it must NOT be
    /// treated as a retryable transport reset: <c>IpcWorker.IsTransportReset</c>
    /// excludes this type explicitly. The launcher surfaces it as a one-line
    /// diagnostic instead of re-running a side-effecting command. It derives from
    /// <see cref="System.IO.IOException"/> so existing stream-error handling still
    /// sees it as an I/O failure.
    /// </summary>
    public sealed class FrameSizeExceededException : System.IO.IOException
    {
        public FrameSizeExceededException(string message) : base(message) { }
    }
}
