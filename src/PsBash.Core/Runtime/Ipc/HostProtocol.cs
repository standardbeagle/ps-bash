using System.Text;
using System.Reflection;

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
/// </remarks>
public static class HostProtocol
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
    public const int HealthStartingExitCode = 75;

    /// <summary>
    /// Exit status of a framed command request the host refused because it is already running another
    /// command (docs/specs/executor-slots.md). Sent with NO <see cref="StartedSentinel"/> and no output, so
    /// the launcher knows nothing ran and no stdin was consumed, and tries another executor slot.
    /// </summary>
    public const int ExecBusyExitCode = 76;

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

    /// <summary>
    /// Largest response payload (in UTF-16 chars) written as a single frame. 128K
    /// chars base64-encode to at most ~683 KB even in the worst case (every char
    /// is a 4-byte astral code point) — comfortably under
    /// <see cref="MaxLineBytes"/>, so a chunked line can never trip the reader cap.
    /// </summary>
    internal const int MaxResponseChunkChars = 128 * 1024;
    public const string EndSentinel = "<<<END>>>";
    public const string ExitPrefix = "<<<EXIT:";
    public const string ExitSuffix = ">>>";
    public const string ModeHeaderPrefix = "MODE:";
    public const string PathHeaderPrefix = "PATH:";
    public const string ArgvHeaderPrefix = "ARGV:";
    public const string BodyHeaderPrefix = "BODY:";
    public const string DeadlineHeaderPrefix = "DEADLINE:";
    /// <summary>The signal number of a <see cref="Mode.Signal"/> request (1..64).</summary>
    public const string SignalHeaderPrefix = "SIGNAL:";
    /// <summary>The one response line of a <see cref="Mode.Signal"/> request, before the <c>ShellSignals.Outcome</c> name.</summary>
    public const string SignalOutcomePrefix = "ps-bash-host signal=";
    /// <summary>
    /// R06: request header carrying one launcher environment entry,
    /// <c>ENV:&lt;base64 name&gt;,&lt;base64 value&gt;</c>. Emitted once per entry,
    /// immediately after the MODE/SESSION header for Command/Stdin/Script frames.
    /// The comma separator is outside the base64 alphabet, and both fields are
    /// base64 so a name or value containing a newline stays on one physical line.
    /// A frame with no ENV lines decodes to <c>null</c> (the caller does not
    /// manage the environment), keeping pre-R06 launchers and fixtures
    /// wire-compatible.
    /// </summary>
    public const string EnvironmentHeaderPrefix = "ENV:";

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
    /// PTY-4: optional <c>SESSION:Framed</c> / <c>SESSION:Interactive</c> header
    /// emitted between <see cref="ModeHeaderPrefix"/> and the body for
    /// Command/Stdin/Script frames. Absent header decodes to
    /// <see cref="SessionMode.Framed"/> so pre-PTY-4 launchers stay wire-compatible.
    /// </summary>
    public const string SessionHeaderPrefix = "SESSION:";
    /// <summary>
    /// PTY-4 lifecycle sentinel emitted by the host after
    /// <see cref="ExitPrefix"/> when running in <see cref="SessionMode.Interactive"/>.
    /// Signals the launcher that the host runspace is idle and the launcher may
    /// re-take terminal control (restore line-editor cursor, repaint prompt).
    /// In <see cref="SessionMode.Framed"/> the sentinel is NOT emitted (back-compat).
    /// </summary>
    public const string PromptReadySentinel = "<<<PROMPT-READY>>>";

    /// <summary>
    /// Deadline for the trailing <see cref="PromptReadySentinel"/> read AFTER the EXIT
    /// sentinel has been observed. A live host emits the sentinel (or closes the stream)
    /// within milliseconds; this bounds the wait so a wedged host cannot hang a caller
    /// that passed no cancellation token. Generous relative to the expected latency.
    /// </summary>
    private const int PostExitSentinelDeadlineMs = 2000;

    /// <summary>
    /// PTY-5 lifecycle sentinel: the launcher emits this on the interactive
    /// response stream after it has forwarded a terminal signal (Ctrl-C /
    /// SIGINT, Ctrl-Z / SIGTSTP) to the host's foreground process group. It is
    /// informational — it lets a launcher-side prompt renderer know the host
    /// was interrupted so it can reset its own prompt state (e.g. drop a
    /// half-typed line, repaint a fresh prompt) without having to infer the
    /// interruption from the host's exit code.
    ///
    /// <para>The signal name follows the sentinel as a bare token, e.g.
    /// <c>&lt;&lt;&lt;SIGNAL-DELIVERED:SIGINT&gt;&gt;&gt;</c>. In the PTY raw
    /// byte-pump path (<c>RunHostUnderPtyAsync</c>) the launcher and host share
    /// no framed IPC channel, so the launcher tracks delivered signals via
    /// <c>SignalForwarder</c> directly; this constant is the canonical wire
    /// token for launchers that <i>do</i> run a framed interactive channel.</para>
    /// </summary>
    public const string SignalDeliveredPrefix = "<<<SIGNAL-DELIVERED:";

    /// <summary>Suffix paired with <see cref="SignalDeliveredPrefix"/>.</summary>
    public const string SignalDeliveredSuffix = ">>>";

    /// <summary>
    /// Format a <see cref="SignalDeliveredPrefix"/> frame for the given signal
    /// name (e.g. <c>SIGINT</c>, <c>SIGTSTP</c>).
    /// </summary>
    public static string FormatSignalDelivered(string signalName)
    {
        ArgumentException.ThrowIfNullOrEmpty(signalName);
        return SignalDeliveredPrefix + signalName + SignalDeliveredSuffix;
    }

    /// <summary>
    /// PTY-6 lifecycle sentinel: emitted by the host on the interactive
    /// response stream when a command it is running is taking long enough that
    /// the launcher should reflect a "busy" status (e.g. dim the prompt, show a
    /// spinner). It is OPTIONAL — a host that never emits it is fully
    /// conformant, and the launcher's handoff state machine treats its absence
    /// as "assume busy from the moment the execute request was sent until
    /// <see cref="PromptReadySentinel"/> arrives". Emitted only in
    /// <see cref="SessionMode.Interactive"/>; in <see cref="SessionMode.Framed"/>
    /// callers MUST NOT emit it (a pre-PTY-6 launcher would treat it as a stray
    /// data line). Follows PTY-5's <c>&lt;&lt;&lt;EVENT&gt;&gt;&gt;</c> wire-token
    /// convention.
    /// </summary>
    public const string BusySentinel = "<<<BUSY>>>";

    /// <summary>
    /// PTY-6 lifecycle sentinel: emitted by the host immediately before the
    /// host process exits, so the launcher can restore terminal modes
    /// (<c>TerminalMode</c>) and tear down signal forwarding
    /// (<c>SignalForwarder</c>) BEFORE the host's stdio closes and the PTY
    /// master goes away. The ordering the launcher relies on is:
    /// <c>host-exiting</c> → launcher restores modes / detaches signals →
    /// host process actually exits. Emitted only in
    /// <see cref="SessionMode.Interactive"/>; framed-mode callers MUST NOT emit
    /// it. A launcher that never sees it still restores terminal state in its
    /// <c>finally</c> block — the sentinel only makes the restore happen a few
    /// milliseconds earlier and deterministically rather than racing the
    /// process exit.
    /// </summary>
    public const string HostExitingSentinel = "<<<HOST-EXITING>>>";

    /// <summary>
    /// R05 execution-start acknowledgement: emitted by the host on the framed
    /// response stream <b>immediately before it starts executing</b> a
    /// Command/Stdin/Script request, and before any output frame. It is the
    /// launcher's proof that the request reached execution, so a transport
    /// reset observed AFTER it must NOT be retried (the command may have
    /// completed with no observable output — <c>echo x &gt;&gt; f</c>,
    /// <c>rm</c>, <c>mkdir</c>). Before this, the launcher inferred "not yet
    /// executed" from "no output frame received", which is false for any
    /// silent command: a reset after the host ran it re-ran the whole command.
    /// </summary>
    /// <remarks>
    /// Only emitted in <see cref="SessionMode.Framed"/> (the mode whose
    /// launcher applies the pre-output-retry policy). Like the other
    /// <c>&lt;&lt;&lt;EVENT&gt;&gt;&gt;</c> tokens, <c>&lt;</c> is outside the
    /// base64 alphabet, so a <see cref="StreamTag.Stdout"/> data frame can
    /// never collide with it. A reader that predates this token must consume
    /// it as a lifecycle event, not deliver it as a data line — a new host is
    /// only ever paired with a matching launcher (the build-identity gate
    /// retires obsolete hosts), so a matching reader is always present.
    /// </remarks>
    public const string StartedSentinel = "<<<STARTED>>>";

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

    /// <summary>
    /// Write the R05 <see cref="StartedSentinel"/> to the framed response
    /// stream and flush, so the launcher observes the execution-start
    /// acknowledgement before any output. Callers MUST only invoke this in
    /// <see cref="SessionMode.Framed"/>, and MUST do so before executing the
    /// command.
    /// </summary>
    public static async Task WriteStartedAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = RawBytes.GetBytes(StartedSentinel + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Write the optional PTY-6 <see cref="BusySentinel"/> to the interactive
    /// response stream and flush. Callers MUST only invoke this in
    /// <see cref="SessionMode.Interactive"/>.
    /// </summary>
    public static async Task WriteBusyAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = RawBytes.GetBytes(BusySentinel + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Write the PTY-6 <see cref="HostExitingSentinel"/> to the interactive
    /// response stream and flush. Callers MUST only invoke this in
    /// <see cref="SessionMode.Interactive"/>, and MUST do so before the host
    /// process exits so the launcher can restore terminal state in time.
    /// </summary>
    public static async Task WriteHostExitingAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = RawBytes.GetBytes(HostExitingSentinel + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// REFACTOR-4: prefix marking a response data line as a <see cref="StreamTag.Stderr"/>
    /// frame. The colon is outside the base64 alphabet (<c>[A-Za-z0-9+/=]</c>), so a
    /// <see cref="StreamTag.Stdout"/> frame — a bare base64 line — can never begin with
    /// this prefix. A line without the prefix decodes to <see cref="StreamTag.Stdout"/>,
    /// keeping the wire format back-compatible with pre-REFACTOR-4 launchers.
    /// </summary>
    public const string StderrPrefix = "STDERR:";

    /// <summary>
    /// Default drain deadline for graceful shutdown when the launcher does not
    /// supply an explicit value. Five seconds is long enough for short-running
    /// commands to finish and short enough that an obsolete host does not
    /// block a replacement for an unbounded time.
    /// </summary>
    public const int DefaultShutdownDeadlineMs = 5_000;

    /// <summary>
    /// Response body line written before exit when a host accepts a graceful
    /// shutdown request. Allows the launcher to confirm the request reached a
    /// shutdown-aware host (older hosts respond with a protocol error).
    /// </summary>
    public const string ShutdownAcceptedPayload = "ps-bash-host shutdown=accepted";

    public static string HealthPayload { get; } =
        $"ps-bash-host protocol={ProtocolVersion} build={GetBuildIdentity()}";
    public static string HealthStartingPayload { get; } =
        $"ps-bash-host protocol={ProtocolVersion} status=starting build={GetBuildIdentity()}";

    /// <summary>
    /// Serialize a <see cref="Mode"/> request to <paramref name="stream"/>. The
    /// frame ends with a final <see cref="EndSentinel"/> line. Caller is
    /// responsible for flushing if needed; this method writes and flushes the
    /// underlying writer once.
    /// </summary>
    public static async Task WriteRequestAsync(Stream stream, Mode mode, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(mode);

        var sb = new StringBuilder();
        switch (mode)
        {
            case Mode.Command cmd:
                sb.Append(ModeHeaderPrefix).Append("Command").Append('\n');
                AppendSessionHeader(sb, cmd.Session);
                AppendEnvironmentHeaders(sb, cmd.Environment);
                if (cmd.StdinFollows) sb.Append(StdinFeedHeader).Append('\n');
                AppendCommandBody(sb, cmd.Body);
                break;
            case Mode.Stdin stdin:
                sb.Append(ModeHeaderPrefix).Append("Stdin").Append('\n');
                AppendSessionHeader(sb, stdin.Session);
                AppendEnvironmentHeaders(sb, stdin.Environment);
                AppendCommandBody(sb, stdin.Body);
                break;
            case Mode.Script script:
                sb.Append(ModeHeaderPrefix).Append("Script").Append('\n');
                AppendSessionHeader(sb, script.Session);
                AppendEnvironmentHeaders(sb, script.Environment);
                sb.Append(PathHeaderPrefix).Append(EncodeBase64(script.Path)).Append('\n');
                sb.Append(ArgvHeaderPrefix).Append(EncodeArgv(script.Argv)).Append('\n');
                sb.Append(BodyHeaderPrefix).Append(EncodeBase64(script.Body)).Append('\n');
                break;
            case Mode.Interactive:
                sb.Append(ModeHeaderPrefix).Append("Interactive").Append('\n');
                break;
            case Mode.Health:
                sb.Append(ModeHeaderPrefix).Append("Health").Append('\n');
                break;
            case Mode.Shutdown sd:
                sb.Append(ModeHeaderPrefix).Append("Shutdown").Append('\n');
                sb.Append(DeadlineHeaderPrefix).Append(sd.DeadlineMs.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
                break;
            case Mode.Signal sig:
                sb.Append(ModeHeaderPrefix).Append("Signal").Append('\n');
                sb.Append(SignalHeaderPrefix).Append(sig.Number.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
                break;
            default:
                throw new InvalidOperationException($"Unknown mode: {mode.GetType().Name}");
        }
        sb.Append(EndSentinel).Append('\n');

        var bytes = RawBytes.GetBytes(sb.ToString());
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Read and parse a request frame from <paramref name="stream"/>. Throws
    /// <see cref="IOException"/> if the stream closes before the
    /// <see cref="EndSentinel"/> is observed.
    /// </summary>
    public static async Task<Mode> ReadRequestAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var reader = new StreamLineReader(stream, readAhead: false);

        var header = await reader.ReadLineAsync(ct).ConfigureAwait(false)
            ?? throw new IOException("Request stream closed before MODE header");
        if (!header.StartsWith(ModeHeaderPrefix, StringComparison.Ordinal))
            throw new IOException($"Expected '{ModeHeaderPrefix}' header but got: {header}");

        var kind = header[ModeHeaderPrefix.Length..];
        switch (kind)
        {
            case "Command":
                {
                    var (body, session, environment, stdinFollows) = await ReadBodyAndSessionAsync(reader, ct).ConfigureAwait(false);
                    return new Mode.Command(body, session, environment, stdinFollows);
                }
            case "Stdin":
                {
                    var (body, session, environment, _) = await ReadBodyAndSessionAsync(reader, ct).ConfigureAwait(false);
                    return new Mode.Stdin(body, session, environment);
                }
            case "Script":
                return await ReadScriptAsync(reader, ct).ConfigureAwait(false);
            case "Interactive":
                {
                    var next = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                        ?? throw new IOException("Request stream closed before END sentinel (Interactive)");
                    if (next != EndSentinel)
                        throw new IOException($"Expected END sentinel after Interactive header, got: {next}");
                    return new Mode.Interactive();
                }
            case "Health":
                {
                    var next = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                        ?? throw new IOException("Request stream closed before END sentinel (Health)");
                    if (next != EndSentinel)
                        throw new IOException($"Expected END sentinel after Health header, got: {next}");
                    return new Mode.Health();
                }
            case "Shutdown":
                return await ReadShutdownAsync(reader, ct).ConfigureAwait(false);
            case "Signal":
                return await ReadSignalAsync(reader, ct).ConfigureAwait(false);
            default:
                throw new IOException($"Unknown MODE kind: {kind}");
        }
    }

    /// <summary>
    /// The body of a Command / Stdin frame, delivered to the host EXACTLY. As raw lines it is read back line by line,
    /// and a line reader drops a CR before each LF (<c>v=$'a\r\nb'</c> lost its CR, so <c>[[ $v == $'a\r\nb' ]]</c>
    /// failed), a line that is <see cref="EndSentinel"/> ends the frame early, a first line that looks like a header is
    /// read as one, and a line over <see cref="MaxLineBytes"/> fails the read. Such a body travels as
    /// <see cref="BodyHeaderPrefix"/> lines instead (base64, one or more chunks, each under <see cref="MaxLineBytes"/>);
    /// any other body stays raw lines, byte-identical to the older wire.
    /// As raw lines, a final LF is the line's end, not body text: an encoded body leaves it off the same way.
    /// </summary>
    private static void AppendCommandBody(StringBuilder sb, string body)
    {
        if (!BodyNeedsEncoding(body))
        {
            sb.Append(body);
            if (!body.EndsWith('\n')) sb.Append('\n');
            return;
        }
        string payload = body.EndsWith('\n') ? body[..^1] : body;
        for (int at = 0; at < payload.Length;)
        {
            int take = Math.Min(MaxResponseChunkChars, payload.Length - at);
            if (at + take < payload.Length && char.IsHighSurrogate(payload[at + take - 1])) take--;
            sb.Append(BodyHeaderPrefix).Append(EncodeBase64(payload.Substring(at, take))).Append('\n');
            at += take;
        }
        if (payload.Length == 0) sb.Append(BodyHeaderPrefix).Append('\n');
    }

    /// <summary>True when <paramref name="body"/> as raw lines would not read back as itself (see <see cref="AppendCommandBody"/>).</summary>
    internal static bool BodyNeedsEncoding(string body)
    {
        if (body.Contains('\r')) return true;
        int firstEnd = body.IndexOf('\n');
        var first = firstEnd < 0 ? body.AsSpan() : body.AsSpan(0, firstEnd);
        if (first.StartsWith(SessionHeaderPrefix, StringComparison.Ordinal)
            || first.StartsWith(EnvironmentHeaderPrefix, StringComparison.Ordinal)
            || first.StartsWith(BodyHeaderPrefix, StringComparison.Ordinal)
            || first.SequenceEqual(StdinFeedHeader))
            return true;
        for (int at = 0; at <= body.Length;)
        {
            int end = body.IndexOf('\n', at);
            if (end < 0) end = body.Length;
            var line = body.AsSpan(at, end - at);
            if (line.SequenceEqual(EndSentinel)) return true;
            // The reader refuses a line over MaxLineBytes: a longer raw line (a 2 MB literal) failed the request.
            if (line.Length > MaxLineBytes / 3 && RawBytes.GetByteCount(line) > MaxLineBytes) return true;
            at = end + 1;
        }
        return false;
    }

    /// <summary>
    /// Emit the PTY-4 <see cref="SessionHeaderPrefix"/> header. Suppressed when
    /// the value is <see cref="SessionMode.Framed"/> so existing wire fixtures
    /// (and pre-PTY-4 launchers) round-trip byte-for-byte. Hosts MUST treat
    /// absent SESSION as <see cref="SessionMode.Framed"/>; only an explicit
    /// <c>SESSION:Interactive</c> opts into the PTY-4 codepath.
    /// </summary>
    private static void AppendSessionHeader(StringBuilder sb, SessionMode session)
    {
        if (session == SessionMode.Framed) return;
        sb.Append(SessionHeaderPrefix).Append(session.ToString()).Append('\n');
    }

    /// <summary>
    /// R06: emit one <see cref="EnvironmentHeaderPrefix"/> line per entry. A null
    /// block emits nothing (back-compat). Names are sorted so the wire form is
    /// deterministic for byte-exact fixtures.
    /// </summary>
    private static void AppendEnvironmentHeaders(
        StringBuilder sb, IReadOnlyList<KeyValuePair<string, string>>? environment)
    {
        if (environment is null) return;
        foreach (var entry in environment.OrderBy(static e => e.Key, StringComparer.Ordinal))
        {
            sb.Append(EnvironmentHeaderPrefix)
              .Append(EncodeBase64(entry.Key))
              .Append(',')
              .Append(EncodeBase64(entry.Value))
              .Append('\n');
        }
    }

    /// <summary>
    /// R06: parse one <see cref="EnvironmentHeaderPrefix"/> line into its
    /// (name, value) pair. Both fields are base64; the separator is the first
    /// comma (base64 never contains one). Throws <see cref="IOException"/> on a
    /// malformed line so a corrupt frame cannot silently produce a partial
    /// environment block.
    /// </summary>
    private static KeyValuePair<string, string> ParseEnvironmentLine(string line)
    {
        var payload = line[EnvironmentHeaderPrefix.Length..];
        var comma = payload.IndexOf(',');
        if (comma < 0)
            throw new IOException($"Malformed {EnvironmentHeaderPrefix} line: missing separator");
        try
        {
            var name = DecodeBase64(payload[..comma]);
            var value = DecodeBase64(payload[(comma + 1)..]);
            return new KeyValuePair<string, string>(name, value);
        }
        catch (FormatException ex)
        {
            throw new IOException($"Malformed {EnvironmentHeaderPrefix} line: invalid base64", ex);
        }
    }

    /// <summary>
    /// R06: finalize the accumulated <see cref="EnvironmentHeaderPrefix"/> lines
    /// into a block, or null when none were present (back-compat). Sorted to a
    /// stable order matching the writer.
    /// </summary>
    private static IReadOnlyList<KeyValuePair<string, string>>? BuildEnvironmentBlock(
        List<KeyValuePair<string, string>>? entries)
        => entries is null || entries.Count == 0
            ? null
            : entries.OrderBy(static e => e.Key, StringComparer.Ordinal).ToList();

    /// <summary>
    /// Read the optional <see cref="SessionHeaderPrefix"/> header. Returns
    /// <see cref="SessionMode.Framed"/> if the first line is not a SESSION
    /// header and pushes the line back into <paramref name="firstBodyLine"/>
    /// for the caller's body loop. Returns the parsed mode if the line WAS a
    /// SESSION header and sets <paramref name="firstBodyLine"/> to null.
    /// </summary>
    private static SessionMode ParseOptionalSessionHeader(string line, out string? firstBodyLine)
    {
        if (line.StartsWith(SessionHeaderPrefix, StringComparison.Ordinal))
        {
            var raw = line[SessionHeaderPrefix.Length..];
            firstBodyLine = null;
            return raw switch
            {
                "Framed" => SessionMode.Framed,
                "Interactive" => SessionMode.Interactive,
                _ => throw new IOException($"Invalid {SessionHeaderPrefix} value: {raw}"),
            };
        }
        firstBodyLine = line;
        return SessionMode.Framed;
    }

    private static async Task<(string Body, SessionMode Session, IReadOnlyList<KeyValuePair<string, string>>? Environment, bool StdinFollows)>
        ReadBodyAndSessionAsync(StreamLineReader reader, CancellationToken ct)
    {
        var first = await reader.ReadLineAsync(ct).ConfigureAwait(false)
            ?? throw new IOException("Request stream closed before END sentinel");
        var session = ParseOptionalSessionHeader(first, out var carryover);
        var lines = new List<string>();
        List<KeyValuePair<string, string>>? environment = null;
        // R06: ENV: lines are headers and may only appear before the first body
        // line. After the body starts, an `ENV: ...` line is command data (e.g.
        // a heredoc) and must be delivered verbatim, never parsed as a header.
        // The STDIN-FEED header follows the same rule.
        var inHeaderBlock = true;
        var stdinFollows = false;
        // BODY: lines (AppendCommandBody) carry the whole body, base64 in chunks; no raw body line follows them.
        StringBuilder? encoded = null;
        if (carryover is not null)
        {
            if (carryover == EndSentinel) return (string.Empty, session, null, false);
            if (carryover.StartsWith(EnvironmentHeaderPrefix, StringComparison.Ordinal))
                (environment ??= new()).Add(ParseEnvironmentLine(carryover));
            else if (carryover == StdinFeedHeader)
                stdinFollows = true;
            else if (carryover.StartsWith(BodyHeaderPrefix, StringComparison.Ordinal))
                (encoded = new()).Append(DecodeBodyChunk(carryover));
            else
            {
                lines.Add(carryover);
                inHeaderBlock = false;
            }
        }
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                ?? throw new IOException("Request stream closed before END sentinel");
            if (line == EndSentinel) break;
            if (encoded is not null)
            {
                if (!line.StartsWith(BodyHeaderPrefix, StringComparison.Ordinal))
                    throw new IOException($"Expected '{BodyHeaderPrefix}' or END sentinel after an encoded body, got a raw line");
                encoded.Append(DecodeBodyChunk(line));
                continue;
            }
            if (inHeaderBlock && line.StartsWith(EnvironmentHeaderPrefix, StringComparison.Ordinal))
            {
                (environment ??= new()).Add(ParseEnvironmentLine(line));
                continue;
            }
            if (inHeaderBlock && line == StdinFeedHeader)
            {
                stdinFollows = true;
                continue;
            }
            if (inHeaderBlock && line.StartsWith(BodyHeaderPrefix, StringComparison.Ordinal))
            {
                (encoded = new()).Append(DecodeBodyChunk(line));
                continue;
            }
            lines.Add(line);
            inHeaderBlock = false;
        }
        return (encoded?.ToString() ?? string.Join('\n', lines), session, BuildEnvironmentBlock(environment), stdinFollows);
    }

    private static string DecodeBodyChunk(string line)
    {
        try
        {
            return DecodeBase64(line[BodyHeaderPrefix.Length..]);
        }
        catch (FormatException ex)
        {
            throw new IOException($"Malformed {BodyHeaderPrefix} line: invalid base64", ex);
        }
    }

    private static async Task<string> ReadBodyUntilEndAsync(StreamLineReader reader, CancellationToken ct)
    {
        var lines = new List<string>();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                ?? throw new IOException("Request stream closed before END sentinel");
            if (line == EndSentinel) break;
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    private static async Task<Mode.Shutdown> ReadShutdownAsync(StreamLineReader reader, CancellationToken ct)
    {
        int? deadlineMs = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                ?? throw new IOException("Request stream closed before END sentinel (Shutdown)");
            if (line == EndSentinel) break;
            if (line.StartsWith(DeadlineHeaderPrefix, StringComparison.Ordinal))
            {
                var raw = line[DeadlineHeaderPrefix.Length..];
                if (!int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n))
                    throw new IOException($"Invalid {DeadlineHeaderPrefix} value: {raw}");
                deadlineMs = n;
            }
            else
            {
                throw new IOException($"Unexpected line in Shutdown frame: {line}");
            }
        }
        if (deadlineMs is null)
            throw new IOException("Shutdown frame missing DEADLINE field");
        return new Mode.Shutdown(deadlineMs.Value);
    }

    private static async Task<Mode.Signal> ReadSignalAsync(StreamLineReader reader, CancellationToken ct)
    {
        int? number = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                ?? throw new IOException("Request stream closed before END sentinel (Signal)");
            if (line == EndSentinel) break;
            if (!line.StartsWith(SignalHeaderPrefix, StringComparison.Ordinal))
                throw new IOException($"Unexpected line in Signal frame: {line}");
            var raw = line[SignalHeaderPrefix.Length..];
            if (!int.TryParse(raw, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                || n < 1 || n > 64)
                throw new IOException($"Invalid {SignalHeaderPrefix} value: {raw}");
            number = n;
        }
        if (number is null)
            throw new IOException("Signal frame missing SIGNAL field");
        return new Mode.Signal(number.Value);
    }

    private static async Task<Mode.Script> ReadScriptAsync(StreamLineReader reader, CancellationToken ct)
    {
        string? path = null, argvLine = null, body = null;
        var session = SessionMode.Framed;
        List<KeyValuePair<string, string>>? environment = null;
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false)
                ?? throw new IOException("Request stream closed before END sentinel (Script)");
            if (line == EndSentinel) break;
            if (line.StartsWith(SessionHeaderPrefix, StringComparison.Ordinal))
                session = ParseOptionalSessionHeader(line, out _);
            else if (line.StartsWith(EnvironmentHeaderPrefix, StringComparison.Ordinal))
                (environment ??= new()).Add(ParseEnvironmentLine(line));
            else if (line.StartsWith(PathHeaderPrefix, StringComparison.Ordinal))
                path = DecodeBase64(line[PathHeaderPrefix.Length..]);
            else if (line.StartsWith(ArgvHeaderPrefix, StringComparison.Ordinal))
                argvLine = line[ArgvHeaderPrefix.Length..];
            else if (line.StartsWith(BodyHeaderPrefix, StringComparison.Ordinal))
                body = DecodeBase64(line[BodyHeaderPrefix.Length..]);
            else
                throw new IOException($"Unexpected line in Script frame: {line}");
        }

        if (path is null || argvLine is null || body is null)
            throw new IOException("Script frame missing PATH, ARGV, or BODY field");
        return new Mode.Script(path, DecodeArgv(argvLine), body, session, BuildEnvironmentBlock(environment));
    }

    /// <summary>
    /// Serialize a single response line. Caller is responsible for emitting one
    /// call per output line, then a final <see cref="WriteExitAsync"/>.
    /// </summary>
    /// <remarks>
    /// Response data lines are base64-encoded so arbitrary command output
    /// (including bytes that look like the EXIT sentinel, embedded newlines,
    /// or control characters) is safe on the wire. Base64's alphabet
    /// (<c>[A-Za-z0-9+/=]</c>) cannot collide with the <c>&lt;&lt;&lt;EXIT:</c>
    /// prefix, so the response reader can unambiguously distinguish data
    /// lines from the exit sentinel.
    /// </remarks>
    public static Task WriteResponseLineAsync(Stream stream, string line, CancellationToken ct = default)
        => WriteResponseLineAsync(stream, line, StreamTag.Stdout, ct);

    /// <summary>
    /// REFACTOR-4: serialize a single response data line tagged with the host
    /// stream it came from. <see cref="StreamTag.Stdout"/> emits the bare
    /// base64 line (wire-identical to the pre-REFACTOR-4 format);
    /// <see cref="StreamTag.Stderr"/> emits <see cref="StderrPrefix"/> + the
    /// base64 line. The launcher's response reader routes each frame to the
    /// matching launcher stream by inspecting the prefix.
    /// </summary>
    public static async Task WriteResponseLineAsync(Stream stream, string line, StreamTag tag, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(line);

        // A single item can exceed the reader's hard frame cap once base64 grows
        // it by 4/3 (batched stdout especially: the batcher coalesces up to a
        // whole 10 MB output line into one item). Split it into frames that each
        // stay under the cap; the reader delivers them in order and the launcher
        // concatenates, so the byte stream is preserved exactly. Never slice
        // BETWEEN the halves of a surrogate pair.
        if (line.Length <= MaxResponseChunkChars)
        {
            await WriteResponseFrameAsync(stream, line, tag, ct).ConfigureAwait(false);
            return;
        }

        int offset = 0;
        while (offset < line.Length)
        {
            int len = Math.Min(MaxResponseChunkChars, line.Length - offset);
            if (len < line.Length - offset && char.IsHighSurrogate(line[offset + len - 1]))
                len--;
            await WriteResponseFrameAsync(stream, line.Substring(offset, len), tag, ct).ConfigureAwait(false);
            offset += len;
        }
    }

    private static async Task WriteResponseFrameAsync(Stream stream, string payload, StreamTag tag, CancellationToken ct)
    {
        var encoded = Convert.ToBase64String(RawBytes.GetBytes(payload));
        var framed = tag == StreamTag.Stderr ? StderrPrefix + encoded : encoded;
        var bytes = RawBytes.GetBytes(framed + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Emit the terminating <c>&lt;&lt;&lt;EXIT:N&gt;&gt;&gt;</c> sentinel and flush.
    /// </summary>
    public static async Task WriteExitAsync(Stream stream, int exitCode, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = RawBytes.GetBytes($"{ExitPrefix}{exitCode}{ExitSuffix}\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// PTY-4 lifecycle: emit the <see cref="PromptReadySentinel"/> after
    /// <see cref="WriteExitAsync"/> when the host completes a command that ran
    /// in <see cref="SessionMode.Interactive"/>. The launcher consumes this
    /// signal to restore line-editor state and repaint the prompt knowing
    /// command output (which went straight to the PTY slave) has fully landed.
    /// In <see cref="SessionMode.Framed"/> callers MUST NOT emit this sentinel:
    /// pre-PTY-4 launchers' <see cref="ReadResponseAsync(System.IO.Stream, System.Action{string}, System.Threading.CancellationToken)"/> would interpret it
    /// as a stray data line.
    /// </summary>
    public static async Task WritePromptReadyAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var bytes = RawBytes.GetBytes(PromptReadySentinel + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Read a response from <paramref name="stream"/>, invoking
    /// <paramref name="onLine"/> for each output line, and returning the parsed
    /// exit code from the trailing sentinel. Throws <see cref="IOException"/>
    /// if the stream closes before the EXIT sentinel.
    /// </summary>
    public static async Task<int> ReadResponseAsync(
        Stream stream,
        Action<string> onLine,
        CancellationToken ct = default)
    {
        var (exit, _) = await ReadResponseWithLifecycleAsync(stream, onLine, ct).ConfigureAwait(false);
        return exit;
    }

    /// <summary>
    /// REFACTOR-4: tag-aware read. Like <see cref="ReadResponseAsync(Stream, Action{string}, CancellationToken)"/>
    /// but <paramref name="onLine"/> receives each data line together with the
    /// <see cref="StreamTag"/> it was framed with, so the launcher can route
    /// <see cref="StreamTag.Stdout"/> to Console.Out and
    /// <see cref="StreamTag.Stderr"/> to Console.Error.
    /// </summary>
    public static async Task<int> ReadResponseAsync(
        Stream stream,
        Action<string, StreamTag> onLine,
        CancellationToken ct = default)
    {
        var (exit, _) = await ReadResponseWithLifecycleAsync(stream, onLine, ct).ConfigureAwait(false);
        return exit;
    }

    /// <summary>
    /// R05: tag-aware read that additionally reports the host's execution-start
    /// acknowledgement. <paramref name="onStarted"/> is invoked once, when the
    /// <see cref="StartedSentinel"/> is observed (before any output frame), and
    /// the sentinel is never delivered to <paramref name="onLine"/>. The
    /// launcher uses this to gate its pre-output retry: a reset after STARTED
    /// is never retried.
    /// </summary>
    public static async Task<int> ReadResponseAsync(
        Stream stream,
        Action<string, StreamTag> onLine,
        Action onStarted,
        CancellationToken ct = default,
        Action? onStdinWanted = null)
    {
        ArgumentNullException.ThrowIfNull(onStarted);
        var (exit, _) = await ReadResponseWithLifecycleAsync(stream, onLine, onStarted, ct, onStdinWanted).ConfigureAwait(false);
        return exit;
    }

    /// <summary>
    /// PTY-4 lifecycle-aware read. Like <see cref="ReadResponseAsync(System.IO.Stream, System.Action{string}, System.Threading.CancellationToken)"/> but also
    /// observes a trailing <see cref="PromptReadySentinel"/> if the host
    /// emits one (interactive sessions). Returns <c>(exitCode, promptReady)</c>
    /// where <c>promptReady</c> is true iff the sentinel was observed. Callers
    /// in framed mode can safely ignore the flag; pre-PTY-4 hosts never emit
    /// the sentinel and this method returns <c>(exitCode, false)</c>.
    /// </summary>
    /// <remarks>
    /// The prompt-ready scan is bounded: after reading <see cref="ExitPrefix"/>
    /// the method does ONE additional non-blocking-ish read for the sentinel
    /// using a short deadline. If the underlying stream blocks past the deadline
    /// the method returns with <c>promptReady = false</c> rather than hanging —
    /// the launcher decides whether the absent sentinel is meaningful. Today
    /// every host (PTY-4 framed mode AND legacy hosts) closes the connection
    /// immediately after EXIT, so the read either returns EOF (legacy) or the
    /// sentinel line (PTY-4 interactive). Both paths exit the loop deterministically.
    /// </remarks>
    public static Task<(int ExitCode, bool PromptReady)> ReadResponseWithLifecycleAsync(
        Stream stream,
        Action<string> onLine,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onLine);
        // Back-compat callers ignore the stream tag — collapse both streams onto
        // the single delegate. Stdout and stderr both still surface; only the
        // routing distinction is dropped.
        return ReadResponseWithLifecycleAsync(stream, (line, _) => onLine(line), ct);
    }

    /// <summary>
    /// REFACTOR-4: tag-aware lifecycle read. As
    /// <see cref="ReadResponseWithLifecycleAsync(Stream, Action{string}, CancellationToken)"/>
    /// but each data line is delivered with the <see cref="StreamTag"/> it was
    /// framed with so the caller can route stdout and stderr independently.
    /// </summary>
    public static Task<(int ExitCode, bool PromptReady)> ReadResponseWithLifecycleAsync(
        Stream stream,
        Action<string, StreamTag> onLine,
        CancellationToken ct = default)
        => ReadResponseWithLifecycleAsync(stream, onLine, onStarted: null, ct);

    /// <summary>
    /// R05: lifecycle-aware read that also observes the
    /// <see cref="StartedSentinel"/>. <paramref name="onStarted"/> (optional) is
    /// invoked once when the execution-start acknowledgement arrives; the
    /// sentinel is consumed and never surfaced as data. <paramref name="onStdinWanted"/> (optional) likewise for
    /// <see cref="StdinWantedSentinel"/>.
    /// </summary>
    public static async Task<(int ExitCode, bool PromptReady)> ReadResponseWithLifecycleAsync(
        Stream stream,
        Action<string, StreamTag> onLine,
        Action? onStarted,
        CancellationToken ct = default,
        Action? onStdinWanted = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(onLine);
        var reader = new StreamLineReader(stream);
        int? exitCode = null;
        bool promptReady = false;
        while (true)
        {
            // Once EXIT is observed, the only remaining protocol event is the optional
            // trailing PromptReadySentinel, which a live host emits within milliseconds
            // (or it closes the stream). Bound that read with the deadline the doc
            // comment promises: a wedged host that sent EXIT but neither the sentinel
            // nor an EOF must not hang the caller (which often passes ct = default).
            string? line;
            if (exitCode is null)
            {
                line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            }
            else
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(PostExitSentinelDeadlineMs);
                try
                {
                    line = await reader.ReadLineAsync(linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Post-EXIT deadline elapsed with no sentinel, or the caller's token fired: either way the
                    // command already finished with this status. The caller's token carries the launcher's idle
                    // timer (--timeout), armed only by data frames, so failing here turned a host that closed late
                    // into exit 124 for a command that had completed (DEMOS.md R11; PostExitCancelTests).
                    return (exitCode.Value, promptReady);
                }
            }
            if (line is null)
            {
                if (exitCode is null)
                    throw new IOException("Response stream closed before EXIT sentinel");
                return (exitCode.Value, promptReady);
            }
            if (exitCode is null
                && line.StartsWith(ExitPrefix, StringComparison.Ordinal)
                && line.EndsWith(ExitSuffix, StringComparison.Ordinal))
            {
                var code = line[ExitPrefix.Length..^ExitSuffix.Length];
                exitCode = int.TryParse(code, out var n) ? n : 1;
                continue;
            }
            if (line == PromptReadySentinel)
            {
                promptReady = true;
                // Sentinel arrives after EXIT; once observed we can stop reading.
                // If EXIT hasn't been seen yet, this is a protocol bug — treat as
                // garbled stream and continue scanning for EXIT defensively.
                if (exitCode is not null) return (exitCode.Value, promptReady);
                continue;
            }
            if (line == StartedSentinel)
            {
                // R05: execution-start acknowledgement. Consume it (never a data
                // line) and let the launcher gate its pre-output retry on it.
                onStarted?.Invoke();
                continue;
            }
            if (line == StdinWantedSentinel)
            {
                onStdinWanted?.Invoke();
                continue;
            }
            if (exitCode is not null)
            {
                // Unexpected line after EXIT in framed mode would only happen
                // with a malformed host; close out gracefully rather than
                // hanging. Discard the line.
                continue;
            }
            // REFACTOR-4: a data line carrying the StderrPrefix is a stderr
            // frame; the colon in the prefix is outside the base64 alphabet so
            // this can never collide with a bare base64 stdout line.
            var tag = StreamTag.Stdout;
            var payload = line;
            if (line.StartsWith(StderrPrefix, StringComparison.Ordinal))
            {
                tag = StreamTag.Stderr;
                payload = line[StderrPrefix.Length..];
            }
            // Data lines are base64-encoded by WriteResponseLineAsync; decode
            // before delivering to the caller. Tolerate undecodable lines
            // (e.g. legacy/raw senders) by passing through verbatim — keeps
            // the reader robust against partial-rollouts.
            string decoded;
            try
            {
                decoded = RawBytes.GetString(Convert.FromBase64String(payload));
            }
            catch (FormatException)
            {
                decoded = payload;
            }
            onLine(decoded, tag);
        }
    }

    private static string EncodeBase64(string s)
        => Convert.ToBase64String(RawBytes.GetBytes(s));

    private static string DecodeBase64(string s)
        => RawBytes.GetString(Convert.FromBase64String(s));

    /// <summary>
    /// Build-identity string the host advertises in its health payload and
    /// writes into its metadata sidecar. Stable for the lifetime of the
    /// assembly; lets clients detect protocol-compatible-but-build-drifted
    /// hosts as Obsolete.
    /// </summary>
    public static string BuildIdentity { get; } = ResolveBuildIdentity();

    private static string GetBuildIdentity() => BuildIdentity;

    private static string ResolveBuildIdentity()
    {
        var asm = typeof(HostProtocol).Assembly;
        return asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? asm.GetName().Version?.ToString()
            ?? "unknown";
    }

    /// <summary>
    /// <see cref="BuildIdentity"/> augmented with the host binary's file stamp
    /// (last-write-time + size). The bare <see cref="BuildIdentity"/> is the
    /// assembly <c>InformationalVersion</c>, which does NOT change between dev
    /// rebuilds of the same <c>&lt;Version&gt;</c> — so without this, a launcher
    /// happily reuses a daemon running OLD code after a recompile (the stale-host
    /// trap). The stamp folds the actual on-disk binary into the identity:
    /// <list type="bullet">
    /// <item>the launcher computes it from the host binary it will spawn
    /// (<c>_hostBinaryPath</c>);</item>
    /// <item>the host computes it from its own executable
    /// (<see cref="Environment.ProcessPath"/>).</item>
    /// </list>
    /// Because the launcher spawns exactly that file, both sides stat the same
    /// physical file and agree — until a rebuild changes it, at which point the
    /// running daemon's recorded identity no longer matches and the
    /// obsolete-replacement path fires. If the file cannot be stat'd the bare
    /// version is returned, so a stat failure degrades to the prior version-only
    /// behavior instead of looping on respawn.
    /// </summary>
    public static string BuildIdentityFor(string? hostBinaryPath)
    {
        var stamp = BinaryStamp(hostBinaryPath);
        return stamp is null ? BuildIdentity : $"{BuildIdentity}#{stamp}";
    }

    private static string? BinaryStamp(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return null;
            return $"{fi.LastWriteTimeUtc.Ticks:x}-{fi.Length:x}";
        }
        catch
        {
            return null;
        }
    }

    private static string EncodeArgv(IReadOnlyList<string> argv)
    {
        if (argv.Count == 0) return "";
        var parts = new string[argv.Count];
        for (int i = 0; i < argv.Count; i++) parts[i] = EncodeBase64(argv[i]);
        return string.Join(',', parts);
    }

    private static IReadOnlyList<string> DecodeArgv(string argvLine)
    {
        if (argvLine.Length == 0) return Array.Empty<string>();
        var parts = argvLine.Split(',');
        var result = new string[parts.Length];
        for (int i = 0; i < parts.Length; i++) result[i] = DecodeBase64(parts[i]);
        return result;
    }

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
