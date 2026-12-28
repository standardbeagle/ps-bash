using System.Buffers;
using System.Text;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// Core file-system primitives for the <c>Invoke-Bash*</c> cmdlets. This is the
/// SINGLE place file content is read — no cmdlet opens a <see cref="FileStream"/>
/// / <see cref="StreamReader"/> or calls <see cref="File.ReadAllText(string)"/> /
/// <see cref="File.ReadAllBytes(string)"/> directly. Two reasons, both load-bearing
/// for "first-rate performance and reasonable output across the board":
/// <list type="number">
/// <item><b>STREAMING.</b> <see cref="ReadLines"/> yields line-by-line and
/// <see cref="OpenRead"/> hands back a stream, so <c>head -n 5</c> on a 2 GB file
/// reads ~5 lines, not 2 GB. Whole-file slurps (<c>File.ReadAllText</c> /
/// <c>ReadAllBytes</c>) materialize the entire file in memory and are a perf /
/// memory disaster on large inputs — they are deliberately NOT used here.
/// <see cref="ReadAllText"/> is the one exception, reserved for whole-document
/// parsers (jq/yq/sed-script) and named loudly so its cost is obvious.</item>
/// <item><b>BINARY AWARENESS.</b> A NUL byte in the first 8 KB marks a file binary
/// (the GNU grep / ripgrep heuristic, <see cref="IsBinary"/>). Each tool decides
/// what "binary" means FOR IT — grep/rg skip them, <c>cat</c>/<c>strings</c>/
/// checksums are binary-native — but the detection lives in exactly one place.</item>
/// </list>
/// </summary>
public static class BashFileSystem
{
    private const int BinaryProbeBytes = 8192;
    private const int DefaultWholeDocumentMaxChars = 16 * 1024 * 1024;
    private const int DefaultWholeDocumentMaxBytes = 16 * 1024 * 1024;

    public readonly record struct TextLine(string Text, bool HasTrailingNewline);

    // -- Streams ------------------------------------------------------------

    /// <summary>
    /// Open a file for shared reading. <see cref="FileShare.ReadWrite"/> so a
    /// concurrent writer (or another ps-bash process) is never locked out — the
    /// temp-files rule. The caller owns disposal.
    /// <para>
    /// A DEVICE NAME IS NEVER OPENED AS A FILE (<see cref="DevicePath"/>, docs/specs/paths.md "Device names"): every
    /// read method routes through here, so <c>/dev/null</c> reads empty, <c>/dev/zero</c> and <c>/dev/full</c> are
    /// endless NUL bytes, <c>/dev/urandom</c> endless random bytes, <c>/dev/tty</c> the console and <c>/dev/fd/N</c>
    /// what is left of descriptor N - in whatever spelling the path mappers left it (<c>C:\dev\null</c>).
    /// <c>/dev/stdin</c> throws <see cref="DeviceStreamException"/>: a cmdlet's stdin is its pipeline input, which the
    /// cmdlet reads itself (<see cref="FileSystemHelpers.IsStdinOperand"/>).
    /// </para>
    /// </summary>
    public static Stream OpenRead(string path) => OpenRead(path, listed: null);

    /// <summary><see cref="OpenRead(string)"/> for a file a tree walk found: <paramref name="listed"/> is what the
    /// directory listing said about it, which lets a cached copy be used without asking the file.</summary>
    internal static Stream OpenRead(string path, ListedStamp? listed)
    {
        var device = DevicePath.Classify(path, out int deviceFd);
        if (device != DeviceKind.None) return DeviceStreams.OpenRead(device, deviceFd, path);
        // A `> f` redirect still running may hold f's latest output in its buffer: bash would already have written it
        // (`{ echo a; echo b; cat f; } > f`). One volatile read when nothing is buffered.
        RedirectFileWriter.FlushPending();
        if (ReadsShellsOutput(path))
        {
            var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BinaryProbeBytes,
                FileOptions.SequentialScan);
            return new SnapshotLengthStream(fs, fs.Length);
        }
        // Workspace content cache: small regular files are served from a bounded in-memory LRU (each
        // hit is checked against a fresh stat or the directory listing; links, large and zero-length files bypass it). A miss falls through to the
        // ordinary FileStream so error types, streaming and memory bounds stay unchanged.
        if (path.Length == 0) throw new FileNotFoundException(); // open(2) of "" is ENOENT; .NET says ArgumentException
        if (WorkspaceCache.TryOpenRead(path, listed) is { } cached) return cached;
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, BinaryProbeBytes,
                FileOptions.SequentialScan);
        }
        catch (UnauthorizedAccessException ex) when (IsReadableDirectory(path))
        {
            throw new IsDirectoryException(ex); // .NET opens no directory and calls that "access denied"
        }
    }

    /// <summary>Whether open(2) would succeed on the directory <paramref name="path"/>, so that only the read says EISDIR.</summary>
    internal static bool IsReadableDirectory(string path)
    {
        if (!Directory.Exists(path)) return false;
        try { using var entries = Directory.EnumerateFileSystemEntries(path).GetEnumerator(); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A file or directory that open(2) refuses (no permission) gets no header from <c>head</c> and <c>tail</c>.</summary>
    internal static bool Opens(string path)
    {
        if (Directory.Exists(path)) return IsReadableDirectory(path);
        if (!File.Exists(path)) return false;
        // Opening a pipe to look would take it from its writer.
        if (!IsPlainFile(path)) return true;
        try { using var file = OpenRead(path); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>A directory was opened as a file (EISDIR); the message is the system's own text for it.</summary>
    internal sealed class IsDirectoryException(Exception inner) : IOException("Is a directory", inner);

    /// <summary>
    /// <paramref name="path"/> is the regular file the shell's fd 1 names (<c>exec &gt;log; sed p log</c>): what the reader
    /// writes lands at the end of what it reads. A GNU reader reads what was there (its output stays in its buffer until
    /// it ends); here each line is written as it is made, so an unbounded read never reached the end. cat and grep refuse
    /// such an input before opening it (<see cref="BashCmdlet"/>); every other reader reads the file as it was when opened.
    /// </summary>
    private static bool ReadsShellsOutput(string path)
    {
        if (BashFdTable.StdoutFilePath() is not { } outPath) return false;
        try { return FileIdentity.SameFileFollowingLinks(path, outPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>A read-only view of a file that ends at the length it had when opened (<see cref="ReadsShellsOutput"/>).</summary>
    private sealed class SnapshotLengthStream(FileStream inner, long length) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long left = length - inner.Position;
            if (left <= 0) return 0;
            if (buffer.Length > left) buffer = buffer[..(int)left];
            return inner.Read(buffer);
        }

        public override long Seek(long offset, SeekOrigin origin) => origin == SeekOrigin.End
            ? inner.Seek(length + offset, SeekOrigin.Begin)
            : inner.Seek(offset, origin);

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>One entry of a directory, as the tree walkers need it.</summary>
    internal readonly record struct DirEntry(string Name, string FullName, bool IsDirectory, bool IsSymlink, ListedStamp? Listed = null);

    /// <summary>
    /// A directory's entries for the tree walkers (<c>grep -r</c>, <c>rg</c>), from one enumeration. Never cached: no
    /// check is cheaper than listing again and certain to notice another process's new file. Sorting is the caller's job.
    /// </summary>
    internal static List<DirEntry> GetDirectoryEntries(string dir)
    {
        var entries = new List<DirEntry>();
        foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
        {
            bool isLink = false;
            try { isLink = (info.Attributes & FileAttributes.ReparsePoint) != 0 && info.LinkTarget is not null; }
            catch { /* unreadable link: treat as a plain entry */ }
            // Free on Windows, where the listing carries them; elsewhere each would be a stat.
            ListedStamp? listed = OperatingSystem.IsWindows() && info is FileInfo file && (info.Attributes & FileAttributes.ReparsePoint) == 0
                ? new ListedStamp(file.Length, file.LastWriteTimeUtc.Ticks, file.Attributes)
                : null;
            entries.Add(new DirEntry(info.Name, info.FullName, info is DirectoryInfo, isLink, listed));
        }
        return entries;
    }

    // -- Binary detection ---------------------------------------------------

    /// <summary>True when the file has a NUL byte in its first 8 KB.</summary>
    public static bool IsBinary(string path)
    {
        using var fs = OpenRead(path);
        return ProbeBinary(fs);
    }

    /// <summary>
    /// Probe an OPEN stream for binary content (NUL in first 8 KB) and rewind it.
    /// Reads at most 8 KB regardless of file size — the whole point is to avoid
    /// touching a multi-gigabyte binary.
    /// </summary>
    internal static bool ProbeBinary(Stream fs)
    {
        if (fs is MemoryStream { Position: 0 } ms && ms.TryGetBuffer(out var buffer))
            return buffer.AsSpan(0, Math.Min(buffer.Count, BinaryProbeBytes)).Contains((byte)0);
        var probe = new byte[BinaryProbeBytes];
        int total = 0;
        int n;
        // One Read may return short; fill up to the probe window so a NUL just
        // past the first read is still seen.
        while (total < probe.Length && (n = fs.Read(probe, total, probe.Length - total)) > 0)
        {
            total += n;
        }
        bool binary = Array.IndexOf(probe, (byte)0, 0, total) >= 0;
        if (fs.CanSeek) fs.Seek(0, SeekOrigin.Begin);
        return binary;
    }

    // -- Text line streaming ------------------------------------------------

    /// <summary>
    /// Lazily stream a text file's lines — CRLF normalized to LF, BOM-aware UTF-8,
    /// no trailing empty line. Splits ONLY on <c>\n</c> (a <c>\r</c> immediately
    /// before <c>\n</c> is dropped; a lone <c>\r</c> stays in the line), matching
    /// the old <c>File.ReadAllText(p).Replace("\r\n","\n").Split('\n')</c> path
    /// byte-for-byte — but without ever holding the whole file in memory.
    /// <para>
    /// <paramref name="exact"/> reads byte-faithfully (no BOM sniffing, no CRLF rewrite);
    /// <paramref name="exactIfBinary"/> does so only when the file is binary (NUL in the first 8 KB) —
    /// what <c>cat</c> uses so a binary file copies byte for byte while a text file keeps the
    /// long-standing "CRLF / BOM are transparent" policy of the line tools.
    /// When <paramref name="skipBinary"/> is true and the file is binary (NUL in
    /// first 8 KB), yields nothing. The file is opened (and any IO error thrown)
    /// only when enumeration starts; iterate inside the caller's try/catch.
    /// </para>
    /// </summary>
    public static IEnumerable<string> ReadLines(string path, bool skipBinary = false, bool exact = false, bool exactIfBinary = false)
    {
        foreach (var line in ReadTextLines(path, skipBinary, exact, exactIfBinary))
        {
            yield return line.Text;
        }
    }

    /// <summary>
    /// Lazily stream text lines while preserving whether the source line ended
    /// in <c>\n</c>. This is for commands like <c>cat</c> where the final
    /// no-newline marker affects downstream serialization. CRLF is normalized
    /// the same way <see cref="ReadLines"/> normalizes it, unless <paramref name="keepCr"/>: a command that passes lines
    /// through (<c>cat f</c>, <c>head f</c>) writes them with the line ends they have, and the line reader behind it drops
    /// the CR for itself (<see cref="PsBash.Core.CrLf"/>). <paramref name="keepMark"/> keeps a UTF-8 byte-order mark as the first
    /// line's first character (U+FEFF), for a command that writes the file's lines back.
    /// </summary>
    public static IEnumerable<TextLine> ReadTextLines(string path, bool skipBinary = false, bool exact = false, bool exactIfBinary = false, bool keepCr = false, bool keepMark = false)
    {
        // /dev/zero never ends and has no newline, so it is served as unterminated NUL records (the consumer stops it,
        // `cat /dev/zero | head -c 5`); Windows has no such device, and a line reader would buffer it forever.
        // The same for /dev/full (reads as NUL bytes) and, as raw records, /dev/urandom.
        switch (DevicePath.Classify(path))
        {
            case DeviceKind.Zero or DeviceKind.Full: return skipBinary ? [] : ZeroDeviceLines();
            case DeviceKind.Random: return skipBinary ? [] : RandomDeviceLines();
        }
        var fs = OpenRead(path);
        return ReadTextLinesIterator(fs, skipBinary, exact, exactIfBinary, keepCr, keepMark);
    }

    /// <summary><see cref="ReadTextLines(string, bool, bool, bool)"/> over an open stream, which it disposes.</summary>
    internal static IEnumerable<TextLine> ReadTextLines(Stream fs, bool exact, bool keepCr = false)
        => ReadTextLinesIterator(fs, skipBinary: false, exact, exactIfBinary: false, keepCr);

    /// <summary>The largest file a tree search reads ahead of its turn; a bigger one waits, so memory stays bounded.</summary>
    internal const int ReadAheadMaxBytes = 256 * 1024;

    /// <summary>
    /// The whole of a small regular file in memory, or null when its turn should come first (large, not seekable, a device).
    /// </summary>
    internal static Stream? TryReadAhead(string path, ListedStamp? listed)
    {
        if (listed is { Length: > ReadAheadMaxBytes } || DevicePath.IsDevice(path)) return null;
        // A link can lead to a fifo, whose open would block; the search itself decides what to do with it.
        if (listed is null && !IsPlainFile(path)) return null;
        var fs = OpenRead(path, listed);
        if (fs is MemoryStream) return fs;
        using (fs)
        {
            if (!fs.CanSeek || fs.Length > ReadAheadMaxBytes) return null;
            var copy = new MemoryStream();
            fs.CopyTo(copy);
            copy.Position = 0;
            return copy;
        }
    }

    /// <summary>False for a pipe, a socket or a device, whose open can block; a tree search passes over them.</summary>
    internal static bool IsPlainFile(string path)
    {
        if (OperatingSystem.IsWindows()) return true;
        return !PsBash.Core.Platform.PosixStat.TryStat(path, out var st) || st.IsRegularFile;
    }

    /// <summary>
    /// Decoder for byte-faithful text: <see cref="RawBytes"/> (valid UTF-8 normally, every invalid byte an
    /// escaped-byte marker) with NO BOM sniffing — a UTF-8 BOM stays a U+FEFF character and a UTF-16 BOM
    /// stays two (marker) bytes, exactly as bash's <c>cat</c> would copy them. <c>cat</c> (and anything
    /// else whose output must equal its input byte for byte) reads through this; line tools use
    /// <see cref="OpenDocumentReader"/>, which keeps the long-standing "BOM is transparent" policy.
    /// </summary>
    public static StreamReader OpenRawReader(Stream stream, bool leaveOpen = false)
        => new(stream, RawBytes.Encoding, detectEncodingFromByteOrderMarks: false, bufferSize: 16384, leaveOpen: leaveOpen);

    private static IEnumerable<TextLine> ZeroDeviceLines()
    {
        string block = new('\0', 16384);
        while (true) yield return new TextLine(block, HasTrailingNewline: false);
    }

    private static IEnumerable<TextLine> RandomDeviceLines()
    {
        var block = new byte[4096];
        while (true)
        {
            System.Security.Cryptography.RandomNumberGenerator.Fill(block);
            yield return new TextLine(RawBytes.GetString(block), HasTrailingNewline: false);
        }
    }

    /// <summary>A small in-memory file decoded into a pooled array (the caller returns it); false for anything else.</summary>
    private static bool TryDecodeWhole(Stream fs, bool exact, bool keepMark, out char[] chars, out int length)
    {
        chars = [];
        length = 0;
        if (fs is not MemoryStream ms || ms.Length > ReadAheadMaxBytes || !ms.TryGetBuffer(out var buffer)) return false;
        ReadOnlySpan<byte> bytes = buffer.AsSpan((int)ms.Position);
        if (!exact)
        {
            if (HasUtf16Bom(bytes)) return false;
            if (!keepMark && bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        }
        chars = ArrayPool<char>.Shared.Rent(bytes.Length + 1);
        length = RawBytes.Encoding.GetChars(bytes, chars);
        return true;
    }

    internal static bool HasUtf16Bom(ReadOnlySpan<byte> b) => b is [0xFF, 0xFE, ..] or [0xFE, 0xFF, ..];

    private static IEnumerable<TextLine> ReadTextLinesIterator(Stream fs, bool skipBinary, bool exact, bool exactIfBinary, bool keepCr = false, bool keepMark = false)
    {
        using (fs)
        {
            // One probe serves both: skip a binary file (grep/rg) or read it byte-exactly (cat).
            if (skipBinary || exactIfBinary)
            {
                bool binary = ProbeBinary(fs);
                if (binary && skipBinary) yield break;
                if (binary && exactIfBinary) exact = true;
            }

            if (TryDecodeWhole(fs, exact, keepMark, out var chars, out int length))
            {
                // Already in memory: one pooled buffer, and no reader, StringBuilder or 16K buffers per file.
                try
                {
                    for (int at = 0; at < length;)
                    {
                        int nl = Array.IndexOf(chars, '\n', at, length - at);
                        int end = nl < 0 ? length : nl;
                        if (!exact && !keepCr && nl > at && chars[end - 1] == '\r') end--;
                        yield return new TextLine(new string(chars, at, end - at), HasTrailingNewline: nl >= 0);
                        at = nl < 0 ? length : nl + 1;
                    }
                }
                finally { ArrayPool<char>.Shared.Return(chars); }
                yield break;
            }

            using var reader = exact ? OpenRawReader(fs, leaveOpen: true) : OpenDocumentReader(fs, keepMark);
            bool normalizeCrLf = !exact && !keepCr;

            // Scan each buffer chunk for '\n' and BULK-append the segment between
            // newlines (one Append per line, not per char — the per-char version
            // was 6× slower than ReadAllText+Split on a 95 MB file). A '\r'
            // immediately before '\n' is dropped (CRLF→LF); a lone '\r' stays in
            // the line. CRLF straddling a chunk boundary is handled: the '\r' is
            // carried in `sb` and stripped when the next chunk's leading '\n' lands.
            var sb = new StringBuilder(256);
            var buf = new char[16384];
            int read;
            while ((read = reader.Read(buf, 0, buf.Length)) > 0)
            {
                int start = 0;
                for (int i = 0; i < read; i++)
                {
                    if (buf[i] != '\n') continue;
                    sb.Append(buf, start, i - start);
                    if (normalizeCrLf && sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--;
                    yield return new TextLine(sb.ToString(), HasTrailingNewline: true);
                    sb.Clear();
                    start = i + 1;
                }
                if (start < read) sb.Append(buf, start, read - start);
            }
            // Trailing content with no final newline is the last line. A file that
            // ends in '\n' leaves sb empty here → no spurious trailing "" (parity).
            if (sb.Length > 0) yield return new TextLine(sb.ToString(), HasTrailingNewline: false);
        }
    }

    /// <summary>
    /// Read an ENTIRE file as text (CRLF normalized to LF, BOM-aware UTF-8).
    /// WHOLE-FILE READ — reserved for whole-document consumers that genuinely need
    /// the full content (a JSON/YAML parser, a sed script). Do NOT use for
    /// line-oriented tools; use <see cref="ReadLines"/> so large inputs stream.
    /// </summary>
    public static string ReadAllText(string path)
    {
        using var fs = OpenRead(path);
        return ReadAllText(fs);
    }

    /// <summary>
    /// Read an ENTIRE stream as text (CRLF normalized to LF, BOM-aware UTF-8).
    /// The caller owns the stream lifetime. Reserved for whole-document
    /// consumers that already opened or received a stream.
    /// </summary>
    public static string ReadAllText(Stream stream)
    {
        return ReadAllTextBounded(stream, normalizeCrLf: true);
    }

    /// <summary>
    /// Read an ENTIRE file as bytes. WHOLE-FILE READ — reserved for the few
    /// operations whose output is a transform of every byte (base64 of a file
    /// produces one blob ~1.33× its size, so streaming the input buys nothing).
    /// For "take/scan a prefix" or "hash" use <see cref="OpenRead"/> and consume
    /// the stream incrementally instead — never load a file you don't fully need.
    /// </summary>
    public static byte[] ReadAllBytes(string path)
    {
        using var fs = OpenRead(path);
        using var ms = new MemoryStream();
        var maxBytes = WholeDocumentMaxBytes();
        var buffer = new byte[8192];
        int read;
        while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (ms.Length + read > maxBytes)
                throw new IOException($"Whole-document binary read exceeds {maxBytes} bytes.");
            ms.Write(buffer, 0, read);
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Like <see cref="ReadAllText"/> but WITHOUT CRLF normalization — the raw
    /// decoded text. For the few whole-document consumers that must see bytes as
    /// written (a JSON/YAML parser, a sed script). Same whole-file caveat.
    /// </summary>
    public static string ReadAllTextRaw(string path)
    {
        using var fs = OpenRead(path);
        return ReadAllTextRaw(fs);
    }

    /// <summary>
    /// Like <see cref="ReadAllText(Stream)"/> but WITHOUT CRLF normalization.
    /// The caller owns the stream lifetime.
    /// </summary>
    public static string ReadAllTextRaw(Stream stream)
    {
        return ReadAllTextBounded(stream, normalizeCrLf: false);
    }

    private static string ReadAllTextBounded(Stream stream, bool normalizeCrLf)
    {
        using var reader = OpenDocumentReader(stream);
        var maxChars = WholeDocumentMaxChars();
        var sb = new StringBuilder();
        var buffer = new char[4096];
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (sb.Length + read > maxChars)
                throw new IOException($"Whole-document text read exceeds {maxChars} characters.");
            sb.Append(buffer, 0, read);
        }

        var text = sb.ToString();
        return normalizeCrLf ? text.Replace("\r\n", "\n") : text;
    }

    /// <summary>
    /// Reader for WHOLE-DOCUMENT consumers (jq/yq/sed scripts/source): tolerant of a leading BOM — UTF-8
    /// BOM skipped, UTF-16 BOM honoured (both are common in Windows-authored documents and a parser must not
    /// see U+FEFF) — but everything else decodes through <see cref="RawBytes"/>, so invalid bytes survive as
    /// escaped-byte markers instead of U+FFFD. Line tools use <see cref="OpenRawReader"/> (no sniffing).
    /// </summary>
    public static StreamReader OpenDocumentReader(Stream stream, bool keepMark = false)
    {
        if (!stream.CanSeek)
            return new StreamReader(stream, RawBytes.Encoding, detectEncodingFromByteOrderMarks: true, leaveOpen: true);

        long start = stream.Position;
        Span<byte> head = stackalloc byte[3];
        int n = 0, r;
        while (n < head.Length && (r = stream.Read(head.Slice(n))) > 0) n += r;
        if (!keepMark && n >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF)
            return OpenRawReader(stream, leaveOpen: true); // BOM consumed
        stream.Position = start;
        if (n >= 2 && ((head[0] == 0xFF && head[1] == 0xFE) || (head[0] == 0xFE && head[1] == 0xFF)))
            return new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return OpenRawReader(stream, leaveOpen: true);
    }

    private static int WholeDocumentMaxChars()
    {
        var raw = Environment.GetEnvironmentVariable("PSBASH_WHOLE_DOCUMENT_MAX_CHARS");
        return int.TryParse(raw, out var value) && value > 0
            ? Math.Max(value, 1024)
            : DefaultWholeDocumentMaxChars;
    }

    private static int WholeDocumentMaxBytes()
    {
        var raw = Environment.GetEnvironmentVariable("PSBASH_WHOLE_DOCUMENT_MAX_BYTES");
        return int.TryParse(raw, out var value) && value > 0
            ? Math.Max(value, 1024)
            : DefaultWholeDocumentMaxBytes;
    }

    // -- Recursive search enumeration (pruned, streaming) -------------------

    /// <summary>
    /// Directory names pruned by default from recursive <c>grep -r</c> / <c>rg</c>
    /// search: version-control metadata and build / dependency output trees. Two
    /// reasons they are pruned: users almost never want hits inside them, and
    /// walking into them is what tripped the host idle-timeout watchdog. Pruning
    /// happens BEFORE descent, so their contents are never enumerated. Diverges
    /// from GNU <c>grep -r</c> (which prunes nothing); <see cref="NoIgnoreEnvVar"/>
    /// restores the unfiltered walk.
    /// </summary>
    public static readonly IReadOnlyCollection<string> DefaultPrunedDirectories =
        new[] { ".git", ".hg", ".svn", ".vs", "node_modules", "bin", "obj" };

    private static readonly HashSet<string> PrunedDirLookup =
        new(DefaultPrunedDirectories, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Environment variable that, when truthy (<c>1</c>/<c>true</c>/<c>yes</c>/
    /// <c>on</c>), turns off BOTH default directory pruning and binary-file
    /// skipping for <c>grep</c>/<c>rg</c> — the single "search everything" knob.
    /// </summary>
    public const string NoIgnoreEnvVar = "PSBASH_SEARCH_NO_IGNORE";

    /// <summary>True when <see cref="NoIgnoreEnvVar"/> is set to a truthy value.</summary>
    public static bool DefaultFilteringDisabled() => BashRuntime.IsHostConfigTruthy(NoIgnoreEnvVar);

    /// <summary>
    /// Lazily enumerate files under <paramref name="root"/> for recursive search,
    /// pruning <see cref="DefaultPrunedDirectories"/> (unless
    /// <paramref name="includeIgnored"/>) and dot-entries (unless
    /// <paramref name="includeHidden"/>) BEFORE descending. Deterministic
    /// pre-order DFS, ordinal-sorted, streaming — so callers emit matches as the
    /// tree is walked. Unreadable directories are skipped best-effort.
    /// </summary>
    public static IEnumerable<string> EnumerateSearchFiles(
        string root, bool includeIgnored, bool includeHidden)
        => EnumerateSearchEntries(root, includeIgnored, includeHidden).Select(e => e.FullName);

    /// <summary>
    /// <see cref="EnumerateSearchFiles"/> with what the listing said about each file. Links found on the way, to files and
    /// to directories, are passed over (<c>grep -r</c>) unless <paramref name="followLinks"/> (<c>grep -R</c>); the root
    /// itself is always entered. A followed link that leads back to a directory being walked is reported to
    /// <paramref name="onLoop"/> and not entered.
    /// </summary>
    internal static IEnumerable<DirEntry> EnumerateSearchEntries(
        string root, bool includeIgnored, bool includeHidden, bool followLinks = false, Action<string>? onLoop = null)
    {
        var listings = new DirLookahead<List<DirEntry>>(GetDirectoryEntries);
        var stack = new Stack<(string Dir, RealDir? Real)>();
        stack.Push((root, followLinks ? new RealDir(RealDir.Resolve(root), null) : null));

        while (stack.Count > 0)
        {
            var (dir, real) = stack.Pop();

            List<DirEntry> entries;
            try { entries = listings.Take(dir); }
            catch { entries = []; }
            entries.Sort((a, b) => string.CompareOrdinal(a.FullName, b.FullName));

            for (int i = entries.Count - 1; i >= 0; i--)
            {
                var e = entries[i];
                if (!e.IsDirectory) continue;
                if (!includeHidden && IsHiddenName(e.Name)) continue;
                if (!includeIgnored && PrunedDirLookup.Contains(e.Name)) continue;
                if (e.IsSymlink && !followLinks) continue;
                RealDir? child = null;
                if (real is not null)
                {
                    string target = Path.Combine(real.Path, e.Name);
                    if (e.IsSymlink) target = RealDir.Resolve(target);
                    if (real.IsBelow(target)) { onLoop?.Invoke(e.FullName); continue; }
                    child = new RealDir(target, real);
                }
                stack.Push((e.FullName, child));
            }
            listings.Start(stack.Select(s => s.Dir));

            foreach (var e in entries)
            {
                if (e.IsDirectory || (!includeHidden && IsHiddenName(e.Name))) continue;
                if (e.IsSymlink && !followLinks) continue;
                yield return e;
            }
        }
    }

    /// <summary>A directory a link-following walk is in, by the path its links lead to, and the ones it was reached through.</summary>
    private sealed record RealDir(string Path, RealDir? Parent)
    {
        internal static string Resolve(string dir)
        {
            try { return Directory.ResolveLinkTarget(dir, returnFinalTarget: true)?.FullName ?? dir; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return dir; }
        }

        /// <summary>True when <paramref name="dir"/> is this directory or one the walk came through.</summary>
        internal bool IsBelow(string dir)
        {
            for (var d = this; d is not null; d = d.Parent)
                if (TransferValidation.IsSamePath(d.Path, dir)) return true;
            return false;
        }
    }

    private static bool IsHiddenName(string name)
        => name.Length > 0 && name[0] == '.';
}
