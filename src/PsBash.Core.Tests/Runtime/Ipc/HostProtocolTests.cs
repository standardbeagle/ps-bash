using System.Text;
using PsBash.Core.Runtime.Ipc;
using Xunit;

namespace PsBash.Core.Tests.Runtime.Ipc;

public class HostProtocolTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static string FixturePath(string name)
    {
        var baseDir = AppContext.BaseDirectory;
        return Path.Combine(baseDir, "fixtures", name);
    }

    [Fact]
    public async Task WriteRequest_Command_MatchesFixtureByteForByte()
    {
        // RED step: byte-exact match against checked-in fixture.
        var expected = await File.ReadAllBytesAsync(FixturePath("protocol-request-c.bin"));

        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo hello"));
        var actual = ms.ToArray();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task RoundTrip_Command_PreservesBody()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo hello"));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var cmd = Assert.IsType<Mode.Command>(decoded);
        Assert.Equal("echo hello", cmd.Body);
    }

    [Fact]
    public async Task RoundTrip_Stdin_MultilineBody()
    {
        var body = "line1\nline2\nline3";
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Stdin(body));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var stdin = Assert.IsType<Mode.Stdin>(decoded);
        Assert.Equal(body, stdin.Body);
    }

    // A Command / Stdin body reaches the host EXACTLY. As raw lines a CR before an LF was dropped (`v=$'a\r\nb'`
    // then failed `[[ $v == $'a\r\nb' ]]`), a line equal to the END sentinel ended the frame, and a first line shaped
    // like a header was read as one.
    [Theory]
    [InlineData("$v = \"a\r\nb\"")]
    [InlineData("line1\r\nline2\r\n\r\n")]
    [InlineData("a\rb")]
    [InlineData("\r")]
    [InlineData("echo 1\n<<<END>>>\necho 2")]
    [InlineData("ENV:eA==,eQ==\necho hi")]
    [InlineData("STDIN-FEED:1\necho hi")]
    [InlineData("SESSION:Interactive\necho hi")]
    [InlineData("BODY:ZWNobyBoaQ==")]
    public async Task RoundTrip_CommandAndStdin_BodyIsExact(string body)
    {
        foreach (var mode in new Mode[] { new Mode.Command(body), new Mode.Stdin(body) })
        {
            await using var ms = new MemoryStream();
            await HostProtocol.WriteRequestAsync(ms, mode);
            ms.Position = 0;
            var decoded = await HostProtocol.ReadRequestAsync(ms);
            // As raw lines a final LF is the line end, not body text (RoundTrip_Command_PreservesBody); the same here.
            string expected = body.EndsWith('\n') ? body[..^1] : body;
            Assert.Equal(expected, decoded switch { Mode.Command c => c.Body, Mode.Stdin s => s.Body, _ => null });
        }
    }

    [Fact]
    public async Task RoundTrip_Command_CrBodyWithEnvironmentAndStdinFeed()
    {
        var env = new List<KeyValuePair<string, string>> { new("A", "1") };
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("x\r\ny", SessionMode.Framed, env, StdinFollows: true));
        ms.Position = 0;
        var cmd = Assert.IsType<Mode.Command>(await HostProtocol.ReadRequestAsync(ms));
        Assert.Equal("x\r\ny", cmd.Body);
        Assert.True(cmd.StdinFollows);
        Assert.Equal("1", Assert.Single(cmd.Environment!).Value);
    }

    [Fact]
    public async Task RoundTrip_Command_LargeCrBodyIsChunkedUnderTheLineCap()
    {
        // Larger than one base64 line may be (1 MB): it travels as several BODY: chunks, none over the cap.
        var body = string.Concat(Enumerable.Repeat("Write-Output 'a\r\nb' # é\U0001F600\n", 60_000));
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command(body));
        var wire = Utf8NoBom.GetString(ms.ToArray()).Split('\n');
        Assert.True(wire.Count(l => l.StartsWith("BODY:", StringComparison.Ordinal)) > 1);
        Assert.All(wire, l => Assert.True(Utf8NoBom.GetByteCount(l) < 1024 * 1024));
        ms.Position = 0;
        var cmd = Assert.IsType<Mode.Command>(await HostProtocol.ReadRequestAsync(ms));
        Assert.Equal(body[..^1], cmd.Body);
    }

    [Theory]
    [InlineData('x', 1_500_000)] // one byte a char
    [InlineData('€', 400_000)]   // three bytes a char: 1.2 MB in fewer chars than the cap
    public async Task RoundTrip_Command_CrFreeLineOverTheCap_IsChunked(char c, int count)
    {
        // No CR, no header-shaped line: only the length forces BODY:. As a raw line it tripped the reader's 1 MB cap.
        var body = "echo start\nx='" + new string(c, count) + "'\necho end\n";
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command(body));
        var wire = Utf8NoBom.GetString(ms.ToArray()).Split('\n');
        Assert.Contains(wire, l => l.StartsWith("BODY:", StringComparison.Ordinal));
        Assert.All(wire, l => Assert.True(Utf8NoBom.GetByteCount(l) <= 1024 * 1024));
        ms.Position = 0;
        var cmd = Assert.IsType<Mode.Command>(await HostProtocol.ReadRequestAsync(ms));
        Assert.Equal(body[..^1], cmd.Body);
    }

    [Fact]
    public async Task WriteRequest_Command_LineAtTheCap_StaysRawLines()
    {
        var line = new string('x', 1024 * 1024); // exactly the cap: the reader takes it, so the wire is unchanged
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command(line + "\n"));
        Assert.Equal(Utf8NoBom.GetBytes("MODE:Command\n" + line + "\n<<<END>>>\n"), ms.ToArray());
        ms.Position = 0;
        var cmd = Assert.IsType<Mode.Command>(await HostProtocol.ReadRequestAsync(ms));
        Assert.Equal(line, cmd.Body);
    }

    [Fact]
    public async Task WriteRequest_Command_PlainBodyStaysRawLines()
    {
        // Only a body raw lines cannot carry is encoded: the wire of every other body is unchanged.
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo a\necho b\n"));
        Assert.Equal(Utf8NoBom.GetBytes("MODE:Command\necho a\necho b\n<<<END>>>\n"), ms.ToArray());
    }

    [Fact]
    public async Task ReadRequest_RawLineAfterEncodedBody_ThrowsIOException()
    {
        var bytes = Utf8NoBom.GetBytes("MODE:Command\nBODY:ZWNobyBoaQ==\necho x\n<<<END>>>\n");
        await using var ms = new MemoryStream(bytes);
        await Assert.ThrowsAsync<IOException>(() => HostProtocol.ReadRequestAsync(ms));
    }

    [Fact]
    public async Task RoundTrip_Script_ArgvWithNewlinesAndQuotes()
    {
        // Argv with newlines, quotes, commas — base64 envelope must keep one line per field.
        var path = "/tmp/my\nscript.sh";
        var argv = new[] { "first arg", "with \"quote\"", "and\nnewline", "with,comma" };
        var body = "#!/usr/bin/env bash\necho \"$1\" \"$2\"\n";

        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Script(path, argv, body));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var script = Assert.IsType<Mode.Script>(decoded);
        Assert.Equal(path, script.Path);
        Assert.Equal(argv, script.Argv);
        Assert.Equal(body, script.Body);
    }

    [Fact]
    public async Task RoundTrip_Script_EmptyArgv()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Script("/tmp/x.sh", Array.Empty<string>(), "echo hi"));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var script = Assert.IsType<Mode.Script>(decoded);
        Assert.Empty(script.Argv);
        Assert.Equal("/tmp/x.sh", script.Path);
    }

    [Fact]
    public async Task RoundTrip_Interactive_HeaderAndEndOnly()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Interactive());
        var bytes = ms.ToArray();

        // Wire format: "MODE:Interactive\n<<<END>>>\n" — exactly 27 bytes, no body.
        Assert.Equal(Utf8NoBom.GetBytes("MODE:Interactive\n<<<END>>>\n"), bytes);

        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);
        Assert.IsType<Mode.Interactive>(decoded);
    }

    [Fact]
    public async Task RoundTrip_Health_HeaderAndEndOnly()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Health());
        var bytes = ms.ToArray();

        Assert.Equal(Utf8NoBom.GetBytes("MODE:Health\n<<<END>>>\n"), bytes);

        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);
        Assert.IsType<Mode.Health>(decoded);
    }

    [Fact]
    public async Task ReadRequest_TruncatedBeforeEnd_ThrowsIOException()
    {
        // Write a request, then truncate before the END sentinel.
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo hi"));
        var bytes = ms.ToArray();
        // Cut off the trailing "<<<END>>>\n" (10 bytes) and a couple more so EOF lands mid-body.
        var truncated = bytes[..(bytes.Length - 12)];

        await using var src = new MemoryStream(truncated);
        await Assert.ThrowsAsync<IOException>(() => HostProtocol.ReadRequestAsync(src));
    }

    [Fact]
    public async Task ReadRequest_EmptyStream_ThrowsIOException()
    {
        await using var src = new MemoryStream(Array.Empty<byte>());
        await Assert.ThrowsAsync<IOException>(() => HostProtocol.ReadRequestAsync(src));
    }

    [Fact]
    public async Task ReadRequest_UnknownMode_ThrowsIOException()
    {
        var bytes = Utf8NoBom.GetBytes("MODE:Garbage\n<<<END>>>\n");
        await using var src = new MemoryStream(bytes);
        await Assert.ThrowsAsync<IOException>(() => HostProtocol.ReadRequestAsync(src));
    }

    [Fact]
    public async Task ReadRequest_MissingModeHeader_ThrowsIOException()
    {
        var bytes = Utf8NoBom.GetBytes("just a line\n<<<END>>>\n");
        await using var src = new MemoryStream(bytes);
        await Assert.ThrowsAsync<IOException>(() => HostProtocol.ReadRequestAsync(src));
    }

    [Fact]
    public async Task WriteAndReadResponse_MultipleLinesWithExit0()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "first");
        await HostProtocol.WriteResponseLineAsync(ms, "second");
        await HostProtocol.WriteResponseLineAsync(ms, "third");
        await HostProtocol.WriteExitAsync(ms, 0);

        ms.Position = 0;
        var collected = new List<string>();
        var exitCode = await HostProtocol.ReadResponseAsync(ms, collected.Add);

        Assert.Equal(0, exitCode);
        Assert.Equal(new[] { "first", "second", "third" }, collected);
    }

    [Fact]
    public async Task ReadResponse_NonZeroExit_PropagatesCode()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "error: boom");
        await HostProtocol.WriteExitAsync(ms, 42);

        ms.Position = 0;
        var lines = new List<string>();
        var code = await HostProtocol.ReadResponseAsync(ms, lines.Add);

        Assert.Equal(42, code);
        Assert.Single(lines, "error: boom");
    }

    [Fact]
    public async Task ReadResponse_EmptyOutputThenExit_ReturnsCode()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteExitAsync(ms, 7);
        ms.Position = 0;

        var lines = new List<string>();
        var code = await HostProtocol.ReadResponseAsync(ms, lines.Add);

        Assert.Equal(7, code);
        Assert.Empty(lines);
    }

    [Fact]
    public async Task ReadResponse_StreamClosedBeforeExit_ThrowsIOException()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "partial");
        ms.Position = 0;

        await Assert.ThrowsAsync<IOException>(
            () => HostProtocol.ReadResponseAsync(ms, _ => { }));
    }

    [Fact]
    public async Task WriteResponseLine_AcceptsExitSentinelLiteral_AndRoundTrips()
    {
        // Regression: response framing must NOT reject output that happens to
        // look like the EXIT sentinel. Real shell commands (e.g.
        // `echo '<<<EXIT:0>>>'`) emit that text verbatim; the prior raw-line
        // framing aborted the connection. Base64 framing makes data and exit
        // sentinels unambiguous on the wire.
        var payload = "<<<EXIT:0>>>";
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, payload);
        await HostProtocol.WriteExitAsync(ms, 0);

        ms.Position = 0;
        var lines = new List<string>();
        var code = await HostProtocol.ReadResponseAsync(ms, lines.Add);

        Assert.Equal(0, code);
        Assert.Single(lines);
        Assert.Equal(payload, lines[0]);
    }

    [Fact]
    public async Task WriteResponseLine_AcceptsArbitraryBytes_RoundTrips()
    {
        // Adversarial payloads: embedded newlines, CR, NUL, unicode, EXIT-shaped
        // content interleaved. All must survive the wire intact and exit sentinel
        // must still be recognised at the boundary.
        var payloads = new[]
        {
            "",                                        // empty line
            "plain ASCII",
            "<<<EXIT:42>>>",                           // looks like sentinel
            "<<<EXIT:not-a-number>>>",
            "embedded\nnewline",                       // newline inside one logical line
            "carriage\rreturn",
            "tab\there",
            "unicode: 日本語 🦀",
            "nul-\0-byte",
            "<<<EXIT:0>>>\nfollowed by junk\n<<<EXIT:1>>>",
        };

        await using var ms = new MemoryStream();
        foreach (var p in payloads)
            await HostProtocol.WriteResponseLineAsync(ms, p);
        await HostProtocol.WriteExitAsync(ms, 7);

        ms.Position = 0;
        var collected = new List<string>();
        var code = await HostProtocol.ReadResponseAsync(ms, collected.Add);

        Assert.Equal(7, code);
        Assert.Equal(payloads, collected);
    }

    [Fact]
    public async Task WriteResponseLine_EncodesAsBase64_DoesNotEmitRawPayload()
    {
        // Wire-format check: the raw EXIT sentinel string must NOT appear
        // anywhere in the data-frame bytes, even when the payload contains it.
        // This is the framing invariant that protects ReadResponseAsync.
        var payload = "<<<EXIT:0>>>";
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, payload);
        var wire = Utf8NoBom.GetString(ms.ToArray());

        Assert.DoesNotContain(HostProtocol.ExitPrefix, wire);
        // And the line must be a valid base64 payload (no <, >, : in the alphabet).
        var trimmed = wire.TrimEnd('\n');
        Assert.Matches("^[A-Za-z0-9+/=]+$", trimmed);
    }

    [Fact]
    public async Task ReadRequest_ToleratesCRLFLineEndings()
    {
        // Some platforms or stream wrappers emit CRLF. Reader must accept both.
        var bytes = Utf8NoBom.GetBytes("MODE:Command\r\necho ok\r\n<<<END>>>\r\n");
        await using var src = new MemoryStream(bytes);
        var decoded = await HostProtocol.ReadRequestAsync(src);
        var cmd = Assert.IsType<Mode.Command>(decoded);
        Assert.Equal("echo ok", cmd.Body);
    }

    [Fact]
    public async Task WriteRequest_Command_BodyAlreadyEndingInNewline_NoDoubleNewline()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo hello\n"));
        var text = Utf8NoBom.GetString(ms.ToArray());
        Assert.Equal("MODE:Command\necho hello\n<<<END>>>\n", text);
    }

    // -- R06: launcher environment forwarding --------------------------------

    /// <summary>
    /// R06: a Command frame carrying an environment block round-trips the block
    /// exactly, including an empty value (set-to-empty, distinct from absent) and
    /// a value containing a newline/unicode (the base64 envelope keeps it one
    /// physical line).
    /// </summary>
    [Fact]
    public async Task RoundTrip_Command_WithEnvironment_PreservesBlock()
    {
        var environment = new List<KeyValuePair<string, string>>
        {
            new("PATH", "/usr/bin:/bin"),
            new("EMPTY", ""),
            new("MULTILINE", "a\nb\tc"),
            new("UNICODE", "日本語 🦀"),
        };

        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo hi", SessionMode.Framed, environment));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var cmd = Assert.IsType<Mode.Command>(decoded);
        Assert.Equal("echo hi", cmd.Body);
        Assert.NotNull(cmd.Environment);
        // Writer sorts by name; compare as a dictionary to be order-independent.
        var map = cmd.Environment!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        Assert.Equal("/usr/bin:/bin", map["PATH"]);
        Assert.Equal("", map["EMPTY"]);
        Assert.Equal("a\nb\tc", map["MULTILINE"]);
        Assert.Equal("日本語 🦀", map["UNICODE"]);
    }

    /// <summary>
    /// R06 back-compat: a Command without an environment block emits no ENV line
    /// and decodes to a null block, so pre-R06 launchers and the byte-exact
    /// fixture keep working.
    /// </summary>
    [Fact]
    public async Task RoundTrip_Command_WithoutEnvironment_DecodesNull()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo hi"));
        var wire = Utf8NoBom.GetString(ms.ToArray());
        Assert.DoesNotContain(HostProtocol.EnvironmentHeaderPrefix, wire);

        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);
        Assert.Null(Assert.IsType<Mode.Command>(decoded).Environment);
    }

    [Fact]
    public async Task RoundTrip_Stdin_WithEnvironment_PreservesBlock()
    {
        var environment = new List<KeyValuePair<string, string>> { new("X", "y") };
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Stdin("read x", SessionMode.Framed, environment));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var stdin = Assert.IsType<Mode.Stdin>(decoded);
        Assert.Equal("read x", stdin.Body);
        Assert.Equal("y", Assert.Single(stdin.Environment!).Value);
    }

    [Fact]
    public async Task RoundTrip_Script_WithEnvironment_PreservesBlock()
    {
        var environment = new List<KeyValuePair<string, string>> { new("A", "1"), new("B", "2") };
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(
            ms, new Mode.Script("/tmp/x.sh", new[] { "arg" }, "echo hi", SessionMode.Framed, environment));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var script = Assert.IsType<Mode.Script>(decoded);
        var map = script.Environment!.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        Assert.Equal(2, map.Count);
        Assert.Equal("1", map["A"]);
        Assert.Equal("2", map["B"]);
    }

    /// <summary>
    /// R06: ENV header lines are only recognized in the header position (before
    /// the first body line). A Command body that happens to contain a line
    /// starting with <c>ENV:</c> (e.g. a heredoc) must reach the command
    /// unchanged, not be consumed as an environment header.
    /// </summary>
    [Fact]
    public async Task RoundTrip_Command_BodyLineStartingWithEnv_PreservedAsBody()
    {
        var body = "cat <<'EOF'\nENV: this is data, not a header\nEOF";

        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command(body));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var cmd = Assert.IsType<Mode.Command>(decoded);
        Assert.Equal(body, cmd.Body);
        Assert.Null(cmd.Environment);
    }

    /// <summary>
    /// R06: a Script body that contains an <c>ENV:</c> line must round-trip
    /// unchanged; only the leading header block carries environment entries.
    /// </summary>
    [Fact]
    public async Task RoundTrip_Script_BodyLineStartingWithEnv_PreservedAsBody()
    {
        var body = "echo hi\nENV: not a header";

        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(
            ms, new Mode.Script("/tmp/x.sh", new[] { "a" }, body));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var script = Assert.IsType<Mode.Script>(decoded);
        Assert.Equal(body, script.Body);
        Assert.Null(script.Environment);
    }

    // -- PTY-4 ----------------------------------------------------------------

    /// <summary>
    /// PTY-4 default: Command without an explicit SessionMode must decode to
    /// <see cref="SessionMode.Framed"/>. Back-compat: pre-PTY-4 launcher fixtures
    /// (which never emit a SESSION header) keep working.
    /// </summary>
    [Fact]
    public async Task RoundTrip_Command_DefaultSessionMode_IsFramed()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo hi"));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var cmd = Assert.IsType<Mode.Command>(decoded);
        Assert.Equal(SessionMode.Framed, cmd.Session);
    }

    /// <summary>
    /// PTY-4 back-compat: when SessionMode is Framed, no SESSION header is
    /// emitted on the wire. Existing wire fixture (protocol-request-c.bin) must
    /// continue to byte-match; the unrelated wire-format check above already
    /// guards that. Here we double-check the absence of "SESSION:" in the bytes.
    /// </summary>
    [Fact]
    public async Task WriteRequest_FramedCommand_DoesNotEmitSessionHeader()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("echo hi", SessionMode.Framed));
        var wire = Utf8NoBom.GetString(ms.ToArray());

        Assert.DoesNotContain(HostProtocol.SessionHeaderPrefix, wire);
        Assert.Equal("MODE:Command\necho hi\n<<<END>>>\n", wire);
    }

    /// <summary>
    /// PTY-4 explicit interactive: when SessionMode=Interactive the wire frame
    /// MUST carry <c>SESSION:Interactive\n</c> immediately after the MODE line.
    /// </summary>
    [Fact]
    public async Task WriteRequest_InteractiveCommand_EmitsSessionHeader()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("vim", SessionMode.Interactive));
        var wire = Utf8NoBom.GetString(ms.ToArray());

        Assert.Equal("MODE:Command\nSESSION:Interactive\nvim\n<<<END>>>\n", wire);
    }

    [Fact]
    public async Task RoundTrip_Command_InteractiveSessionMode_Preserved()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Command("htop", SessionMode.Interactive));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var cmd = Assert.IsType<Mode.Command>(decoded);
        Assert.Equal("htop", cmd.Body);
        Assert.Equal(SessionMode.Interactive, cmd.Session);
    }

    [Fact]
    public async Task RoundTrip_Stdin_InteractiveSessionMode_Preserved()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Stdin("read x\necho $x", SessionMode.Interactive));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var stdin = Assert.IsType<Mode.Stdin>(decoded);
        Assert.Equal("read x\necho $x", stdin.Body);
        Assert.Equal(SessionMode.Interactive, stdin.Session);
    }

    [Fact]
    public async Task RoundTrip_Script_InteractiveSessionMode_Preserved()
    {
        var path = "/tmp/tui.sh";
        var argv = new[] { "arg1", "arg2" };
        var body = "#!/usr/bin/env bash\nvim\n";
        await using var ms = new MemoryStream();
        await HostProtocol.WriteRequestAsync(ms, new Mode.Script(path, argv, body, SessionMode.Interactive));
        ms.Position = 0;
        var decoded = await HostProtocol.ReadRequestAsync(ms);

        var script = Assert.IsType<Mode.Script>(decoded);
        Assert.Equal(SessionMode.Interactive, script.Session);
        Assert.Equal(path, script.Path);
        Assert.Equal(argv, script.Argv);
        Assert.Equal(body, script.Body);
    }

    /// <summary>
    /// PTY-4 wire forward-compat: a legacy host that did not understand SESSION
    /// would have rejected the unknown line. A PTY-4 host MUST accept any valid
    /// header and ignore unknown SESSION values would be an error path — but
    /// known values "Framed" and "Interactive" round-trip cleanly.
    /// </summary>
    [Fact]
    public async Task ReadRequest_RejectsUnknownSessionValue()
    {
        var bytes = Utf8NoBom.GetBytes("MODE:Command\nSESSION:Garbage\necho hi\n<<<END>>>\n");
        await using var src = new MemoryStream(bytes);
        await Assert.ThrowsAsync<IOException>(() => HostProtocol.ReadRequestAsync(src));
    }

    /// <summary>
    /// QA rubric Directive 7 (negative): a pre-PTY-4 host reading a SESSION
    /// header is impossible (pre-PTY-4 hosts threw on unknown lines), but the
    /// inverse — a PTY-4 host reading a frame without SESSION — must default
    /// to Framed and continue normally. This is the wire-compat test.
    /// </summary>
    [Fact]
    public async Task ReadRequest_LegacyWireFormat_NoSessionHeader_DefaultsToFramed()
    {
        // Exact pre-PTY-4 wire format: MODE then body then END, no SESSION line.
        var legacyWire = "MODE:Command\necho legacy\n<<<END>>>\n";
        var bytes = Utf8NoBom.GetBytes(legacyWire);
        await using var src = new MemoryStream(bytes);
        var decoded = await HostProtocol.ReadRequestAsync(src);

        var cmd = Assert.IsType<Mode.Command>(decoded);
        Assert.Equal("echo legacy", cmd.Body);
        Assert.Equal(SessionMode.Framed, cmd.Session);
    }

    /// <summary>
    /// PTY-4 prompt-ready sentinel: in framed mode the host MUST NOT emit one
    /// (pre-PTY-4 launchers would treat it as data). Reader's lifecycle-aware
    /// API reports promptReady=false when only EXIT is present.
    /// </summary>
    [Fact]
    public async Task ReadResponseWithLifecycle_FramedResponse_PromptReadyFalse()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "output");
        await HostProtocol.WriteExitAsync(ms, 0);
        ms.Position = 0;

        var lines = new List<string>();
        var (exit, ready) = await HostProtocol.ReadResponseWithLifecycleAsync(ms, lines.Add);

        Assert.Equal(0, exit);
        Assert.False(ready);
        Assert.Equal(new[] { "output" }, lines);
    }

    /// <summary>
    /// PTY-4 prompt-ready sentinel: the lifecycle frame is emitted AFTER EXIT,
    /// and the launcher's lifecycle-aware reader returns promptReady=true.
    /// </summary>
    [Fact]
    public async Task ReadResponseWithLifecycle_InteractiveResponse_PromptReadyTrue()
    {
        await using var ms = new MemoryStream();
        // Interactive mode: no data lines on the IPC (they went to PTY slave).
        await HostProtocol.WriteExitAsync(ms, 0);
        await HostProtocol.WritePromptReadyAsync(ms);
        ms.Position = 0;

        var lines = new List<string>();
        var (exit, ready) = await HostProtocol.ReadResponseWithLifecycleAsync(ms, lines.Add);

        Assert.Equal(0, exit);
        Assert.True(ready);
        Assert.Empty(lines);
    }

    /// <summary>
    /// PTY-4 prompt-ready exact wire format: <c>&lt;&lt;&lt;PROMPT-READY&gt;&gt;&gt;\n</c>.
    /// Pinning the bytes so a future refactor that changes the sentinel breaks
    /// loudly rather than silently (launchers would then ignore the lifecycle cue).
    /// </summary>
    [Fact]
    public async Task WritePromptReady_EmitsExpectedWireBytes()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WritePromptReadyAsync(ms);
        var wire = Utf8NoBom.GetString(ms.ToArray());
        Assert.Equal("<<<PROMPT-READY>>>\n", wire);
        Assert.Equal("<<<PROMPT-READY>>>", HostProtocol.PromptReadySentinel);
    }

    /// <summary>
    /// PTY-4 back-compat: the existing <see cref="HostProtocol.ReadResponseAsync"/>
    /// (used by every pre-PTY-4 caller) must remain wire-compatible with a
    /// host that emits PROMPT-READY. It SHOULD ignore the sentinel rather
    /// than throw or surface it as a data line.
    /// </summary>
    [Fact]
    public async Task ReadResponseAsync_TolerantOfPromptReadySentinel()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "hello");
        await HostProtocol.WriteExitAsync(ms, 0);
        await HostProtocol.WritePromptReadyAsync(ms);
        ms.Position = 0;

        var lines = new List<string>();
        var exit = await HostProtocol.ReadResponseAsync(ms, lines.Add);

        Assert.Equal(0, exit);
        // The lifecycle sentinel must NOT show up as a fake "data" line —
        // base64-decoding "<<<PROMPT-READY>>>" yields garbage; the legacy
        // reader's FormatException catch-block would otherwise surface it.
        Assert.Equal(new[] { "hello" }, lines);
    }

    // -----------------------------------------------------------------------
    // REFACTOR-4: stream-tagged response frames. The RC-1 regression — host
    // stderr silently lost because it travelled the host's detached fd 2
    // instead of the IPC channel — is closed by tagging every response data
    // line with its source stream and routing by tag on the launcher side.
    // -----------------------------------------------------------------------

    /// <summary>
    /// A STDERR-tagged frame is emitted with the <c>STDERR:</c> prefix; a
    /// STDOUT frame stays a bare base64 line (wire-identical to pre-REFACTOR-4).
    /// </summary>
    [Fact]
    public async Task WriteResponseLine_StderrTag_EmitsStderrPrefix()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "boom", StreamTag.Stderr);
        await HostProtocol.WriteResponseLineAsync(ms, "fine", StreamTag.Stdout);

        var wire = Utf8NoBom.GetString(ms.ToArray());
        var wireLines = wire.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, wireLines.Length);
        Assert.StartsWith("STDERR:", wireLines[0]);
        Assert.DoesNotContain(":", wireLines[1]); // bare base64, no prefix
        Assert.Equal("STDERR:", HostProtocol.StderrPrefix);
    }

    /// <summary>
    /// RC-1 regression: a stderr line survives a full WriteResponseLine →
    /// ReadResponseAsync round-trip and arrives tagged <see cref="StreamTag.Stderr"/>,
    /// while a stdout line on the same stream arrives tagged
    /// <see cref="StreamTag.Stdout"/>. Routing by this tag is what lets the
    /// launcher deliver stderr to its Console.Error.
    /// </summary>
    [Fact]
    public async Task ReadResponse_StreamTagged_RoutesStderrAndStdoutSeparately()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "out-1", StreamTag.Stdout);
        await HostProtocol.WriteResponseLineAsync(ms, "err-1", StreamTag.Stderr);
        await HostProtocol.WriteResponseLineAsync(ms, "out-2", StreamTag.Stdout);
        await HostProtocol.WriteExitAsync(ms, 0);
        ms.Position = 0;

        var stdout = new List<string>();
        var stderr = new List<string>();
        var exit = await HostProtocol.ReadResponseAsync(
            ms,
            (line, tag) =>
            {
                if (tag == StreamTag.Stderr) stderr.Add(line);
                else stdout.Add(line);
            });

        Assert.Equal(0, exit);
        Assert.Equal(new[] { "out-1", "out-2" }, stdout);
        Assert.Equal(new[] { "err-1" }, stderr);
    }

    /// <summary>
    /// A stderr payload containing characters that look like protocol
    /// sentinels (<c>&lt;&lt;&lt;EXIT:0&gt;&gt;&gt;</c>, colons, newlines) still
    /// round-trips intact — the base64 body insulates the wire from the
    /// payload, the STDERR prefix only wraps it.
    /// </summary>
    [Fact]
    public async Task ReadResponse_StderrPayloadLooksLikeSentinel_RoundTripsIntact()
    {
        await using var ms = new MemoryStream();
        var nasty = "<<<EXIT:0>>>\nSTDERR:not-a-prefix: still data";
        await HostProtocol.WriteResponseLineAsync(ms, nasty, StreamTag.Stderr);
        await HostProtocol.WriteExitAsync(ms, 3);
        ms.Position = 0;

        var stdout = new List<string>();
        var stderr = new List<string>();
        var exit = await HostProtocol.ReadResponseAsync(
            ms,
            (line, tag) =>
            {
                if (tag == StreamTag.Stderr) stderr.Add(line);
                else stdout.Add(line);
            });

        Assert.Equal(3, exit);
        Assert.Empty(stdout);
        Assert.Equal(new[] { nasty }, stderr);
    }

    /// <summary>
    /// Back-compat: the legacy <see cref="HostProtocol.ReadResponseAsync(System.IO.Stream, System.Action{string}, System.Threading.CancellationToken)"/>
    /// overload (Action&lt;string&gt;, no tag) still surfaces BOTH streams — it
    /// collapses stdout and stderr onto the one delegate rather than dropping
    /// stderr. Pre-REFACTOR-4 callers (health/shutdown probes) keep working.
    /// </summary>
    [Fact]
    public async Task ReadResponse_LegacyOverload_StillSurfacesStderrLines()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteResponseLineAsync(ms, "out", StreamTag.Stdout);
        await HostProtocol.WriteResponseLineAsync(ms, "err", StreamTag.Stderr);
        await HostProtocol.WriteExitAsync(ms, 0);
        ms.Position = 0;

        var lines = new List<string>();
        var exit = await HostProtocol.ReadResponseAsync(ms, lines.Add);

        Assert.Equal(0, exit);
        Assert.Equal(new[] { "out", "err" }, lines);
    }

    /// <summary>
    /// Back-compat: a pre-REFACTOR-4 host emits only bare (untagged) base64
    /// data lines. The tag-aware reader must decode every one of them as
    /// <see cref="StreamTag.Stdout"/> — never mis-classify a legacy line.
    /// </summary>
    [Fact]
    public async Task ReadResponse_LegacyUntaggedFrames_AllDecodeAsStdout()
    {
        await using var ms = new MemoryStream();
        // Pre-REFACTOR-4 wire form: the default overload, bare base64 lines.
        await HostProtocol.WriteResponseLineAsync(ms, "legacy-1");
        await HostProtocol.WriteResponseLineAsync(ms, "legacy-2");
        await HostProtocol.WriteExitAsync(ms, 0);
        ms.Position = 0;

        var stdout = new List<string>();
        var stderr = new List<string>();
        var exit = await HostProtocol.ReadResponseAsync(
            ms,
            (line, tag) =>
            {
                if (tag == StreamTag.Stderr) stderr.Add(line);
                else stdout.Add(line);
            });

        Assert.Equal(0, exit);
        Assert.Equal(new[] { "legacy-1", "legacy-2" }, stdout);
        Assert.Empty(stderr);
    }

    // -- PTY-6 ----------------------------------------------------------------
    // Foreground/background handoff lifecycle events: busy + host-exiting.
    // These follow PTY-5's <<<EVENT>>> wire-token convention and are emitted
    // ONLY in SessionMode.Interactive (back-compat: a framed-mode launcher
    // never sees them).

    /// <summary>
    /// Version 4 → 5 for <c>&lt;&lt;&lt;STDIN-WANTED&gt;&gt;&gt;</c> (3 → 4 was the <c>BODY:</c> request framing). The
    /// number must be in the health payload: that is what makes a peer of the other version Obsolete.
    /// </summary>
    [Fact]
    public void ProtocolVersion_BumpedToFiveForStdinOnRequest()
    {
        Assert.Equal(5, HostProtocol.ProtocolVersion);
        Assert.Contains("protocol=5 ", HostProtocol.HealthPayload);
        Assert.Contains("protocol=5 ", HostProtocol.HealthStartingPayload);
    }

    /// <summary>
    /// A launcher tells a host of another build by this text alone when there is no sidecar.
    /// REGRESSION: the payloads were initialized before <see cref="HostProtocol.BuildIdentity"/>, so both ended in an empty <c>build=</c>.
    /// </summary>
    [Fact]
    public void HealthPayloads_NameTheBuild()
    {
        Assert.NotEmpty(HostProtocol.BuildIdentity);
        Assert.EndsWith($" build={HostProtocol.BuildIdentity}", HostProtocol.HealthPayload);
        Assert.EndsWith($" build={HostProtocol.BuildIdentity}", HostProtocol.HealthStartingPayload);
    }

    /// <summary>
    /// PTY-6 busy sentinel exact wire format: <c>&lt;&lt;&lt;BUSY&gt;&gt;&gt;\n</c>.
    /// Pinned so a future refactor that changes the token breaks loudly.
    /// </summary>
    [Fact]
    public async Task WriteBusy_EmitsExpectedWireBytes()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteBusyAsync(ms);
        var wire = Utf8NoBom.GetString(ms.ToArray());
        Assert.Equal("<<<BUSY>>>\n", wire);
        Assert.Equal("<<<BUSY>>>", HostProtocol.BusySentinel);
    }

    /// <summary>
    /// PTY-6 host-exiting sentinel exact wire format:
    /// <c>&lt;&lt;&lt;HOST-EXITING&gt;&gt;&gt;\n</c>. Pinned for the same reason.
    /// </summary>
    [Fact]
    public async Task WriteHostExiting_EmitsExpectedWireBytes()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteHostExitingAsync(ms);
        var wire = Utf8NoBom.GetString(ms.ToArray());
        Assert.Equal("<<<HOST-EXITING>>>\n", wire);
        Assert.Equal("<<<HOST-EXITING>>>", HostProtocol.HostExitingSentinel);
    }

    /// <summary>
    /// The PTY-6 sentinels follow PTY-5's <c>&lt;&lt;&lt;EVENT&gt;&gt;&gt;</c>
    /// convention and, like the EXIT sentinel, contain characters
    /// (<c>&lt;</c>, <c>&gt;</c>, <c>-</c>) outside the base64 alphabet — so a
    /// real base64 data frame can never be mistaken for one of them.
    /// </summary>
    [Fact]
    public void Pty6Sentinels_AreOutsideBase64Alphabet()
    {
        foreach (var sentinel in new[] { HostProtocol.BusySentinel, HostProtocol.HostExitingSentinel })
        {
            Assert.DoesNotMatch("^[A-Za-z0-9+/=]+$", sentinel);
            Assert.StartsWith("<<<", sentinel);
            Assert.EndsWith(">>>", sentinel);
        }
    }

    /// <summary>Protocol 5: the host's request for the launcher's stdin, exact wire form, never mistaken for base64 data.</summary>
    [Fact]
    public async Task WriteStdinWanted_EmitsExpectedWireBytes()
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteStdinWantedAsync(ms);
        Assert.Equal("<<<STDIN-WANTED>>>\n", Utf8NoBom.GetString(ms.ToArray()));
        Assert.DoesNotMatch("^[A-Za-z0-9+/=]+$", HostProtocol.StdinWantedSentinel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadResponse_StdinWanted_ReachesItsCallbackAndIsNeverData(bool withCallback)
    {
        await using var ms = new MemoryStream();
        await HostProtocol.WriteStartedAsync(ms);
        await HostProtocol.WriteResponseLineAsync(ms, "before");
        await HostProtocol.WriteStdinWantedAsync(ms);
        await HostProtocol.WriteResponseLineAsync(ms, HostProtocol.StdinWantedSentinel); // the same text as OUTPUT is data
        await HostProtocol.WriteExitAsync(ms, 3);
        ms.Position = 0;

        var seen = new List<string>();
        var exit = await HostProtocol.ReadResponseAsync(
            ms, (line, _) => seen.Add(line), () => seen.Add("started"), default,
            withCallback ? () => seen.Add("wanted") : null);

        Assert.Equal(3, exit);
        Assert.Equal(
            withCallback
                ? new[] { "started", "before", "wanted", HostProtocol.StdinWantedSentinel }
                : new[] { "started", "before", HostProtocol.StdinWantedSentinel },
            seen);
    }
}
