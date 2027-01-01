using System.Text;

namespace PsBash.Core.Runtime.Ipc;

/// <summary>The request frame: what a launcher asks the host to do (<see cref="Mode"/>).</summary>
public static partial class HostProtocol
{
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
    /// PTY-4: optional <c>SESSION:Framed</c> / <c>SESSION:Interactive</c> header
    /// emitted between <see cref="ModeHeaderPrefix"/> and the body for
    /// Command/Stdin/Script frames. Absent header decodes to
    /// <see cref="SessionMode.Framed"/> so pre-PTY-4 launchers stay wire-compatible.
    /// </summary>
    public const string SessionHeaderPrefix = "SESSION:";

    /// <summary>
    /// Default drain deadline for graceful shutdown when the launcher does not
    /// supply an explicit value. Five seconds is long enough for short-running
    /// commands to finish and short enough that an obsolete host does not
    /// block a replacement for an unbounded time.
    /// </summary>
    public const int DefaultShutdownDeadlineMs = 5_000;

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
}
