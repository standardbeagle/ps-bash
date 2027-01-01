namespace PsBash.Core.Runtime.Ipc;

/// <summary>The response: output frames, the events of a command's life, and its exit status.</summary>
public static partial class HostProtocol
{
    public const int HealthStartingExitCode = 75;

    /// <summary>
    /// Exit status of a framed command request the host refused because it is already running another
    /// command (docs/specs/executor-slots.md). Sent with NO <see cref="StartedSentinel"/> and no output, so
    /// the launcher knows nothing ran and no stdin was consumed, and tries another executor slot.
    /// </summary>
    public const int ExecBusyExitCode = 76;

    /// <summary>
    /// Largest response payload (in UTF-16 chars) written as a single frame. 128K
    /// chars base64-encode to at most ~683 KB even in the worst case (every char
    /// is a 4-byte astral code point) — comfortably under
    /// <see cref="MaxLineBytes"/>, so a chunked line can never trip the reader cap.
    /// </summary>
    internal const int MaxResponseChunkChars = 128 * 1024;

    public const string ExitPrefix = "<<<EXIT:";
    public const string ExitSuffix = ">>>";

    /// <summary>
    /// REFACTOR-4: prefix marking a response data line as a <see cref="StreamTag.Stderr"/>
    /// frame. The colon is outside the base64 alphabet (<c>[A-Za-z0-9+/=]</c>), so a
    /// <see cref="StreamTag.Stdout"/> frame — a bare base64 line — can never begin with
    /// this prefix. A line without the prefix decodes to <see cref="StreamTag.Stdout"/>,
    /// keeping the wire format back-compatible with pre-REFACTOR-4 launchers.
    /// </summary>
    public const string StderrPrefix = "STDERR:";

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
    /// Response body line written before exit when a host accepts a graceful
    /// shutdown request. Allows the launcher to confirm the request reached a
    /// shutdown-aware host (older hosts respond with a protocol error).
    /// </summary>
    public const string ShutdownAcceptedPayload = "ps-bash-host shutdown=accepted";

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
}
