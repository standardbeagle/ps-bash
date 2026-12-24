using PsBash.Core;
using System.Linq;
using System.Management.Automation;
using PsBash.Cmdlets.Args;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashSplit</c> function
/// (REFACTOR-2 follow-on). Partitions a file (or pipeline content) into pieces
/// of <c>-l N</c> lines each, naming them <c>{PREFIX}{suffix}</c> where the
/// suffix is alphabetic (<c>aa</c>, <c>ab</c>, …, <c>zz</c>, <c>aaa</c>, …) by
/// default, or zero-padded numeric with <c>-d</c>. PREFIX defaults to
/// <c>x</c>; suffix length defaults to <c>2</c>.
///
/// Behavioral parity oracle: the original psm1 function. This cmdlet
/// reproduces its exact behavior:
/// <list type="bullet">
/// <item><c>-l N</c> / <c>--lines=N</c> — lines per piece, default 1000.</item>
/// <item><c>-d</c> / <c>--numeric-suffixes</c> — numeric suffix instead of
/// alphabetic.</item>
/// <item><c>-a N</c> / <c>--suffix-length=N</c> — suffix length, default 2.</item>
/// <item>Positional operands: <c>FILE [PREFIX]</c>; <c>-</c> reads from
/// pipeline. With no operands and pipeline input, falls back to stdin mode
/// with the default <c>x</c> prefix. With no operands and no pipeline, the
/// (empty) standard input splits into nothing, status 0, as GNU.</item>
/// <item>Output files written via <see cref="File.WriteAllText(string,string)"/>
/// to the current working directory (resolved against <c>$PWD</c>) — exact
/// parity with the oracle's <c>Join-Path $PWD $outName</c> behavior.</item>
/// </list>
///
/// Common-parameter collisions:
/// <list type="bullet">
/// <item><c>-d</c> prefix-collides with <c>-Debug</c>; declared as the explicit
/// <see cref="D"/> <see cref="SwitchParameter"/>.</item>
/// <item><c>-a N</c>: the bare token <c>-a</c> prefix-matches the cmdlet's own
/// <see cref="Arguments"/> parameter; declared as the explicit
/// <see cref="A"/> int parameter so <c>-a 3</c> binds cleanly.</item>
/// <item><c>-l</c> has no PowerShell common-parameter prefix collision, so it
/// stays in <see cref="Arguments"/> and is parsed by the manual value-flag
/// scan below.</item>
/// </list>
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashSplit")]
[OutputType(typeof(string))]
public sealed class InvokeBashSplitCommand : BashCmdlet
{
    /// <summary>
    /// Valid GNU <c>split</c> options ps-bash does not implement, refused loudly (exit 2) instead of
    /// the misleading "No such file or directory". (A string[] on purpose:
    /// CommonParameterCollisionGuardTests enumerates static string sets.)
    /// </summary>
    private static readonly string[] SplitValidButUnsupported =
    {
        "-C", "--line-bytes",
        "-t", "--separator",
        "--filter",
        "--verbose",
        "-e", "--elide-empty-files",
        "-u", "--unbuffered",
    };

    private const string OptLines = "lines", OptBytes = "bytes", OptSuffixLen = "suffixlen",
        OptNumeric = "numeric", OptDecimalShort = "decimalshort", OptHex = "hex", OptAddSuffix = "addsuffix",
        OptNumber = "number";

    /// <summary>
    /// split's option surface (GNU coreutils 9.4). Implemented: -l/--lines, -b/--bytes (GNU SIZE
    /// suffixes), -a/--suffix-length, -d and --numeric-suffixes[=FROM], --additional-suffix, and the
    /// obsolete <c>-NUM</c> (= <c>-l NUM</c>).
    /// </summary>
    private static readonly OptSpecSet SplitSpec = new(
        new[]
        {
            new OptSpec(OptLines, 'l', "lines", OptKind.Value),
            new OptSpec(OptBytes, 'b', "bytes", OptKind.Value),
            new OptSpec(OptSuffixLen, 'a', "suffix-length", OptKind.Value),
            new OptSpec(OptNumber, 'n', "number", OptKind.Value),
            new OptSpec(OptDecimalShort, 'd', null),
            new OptSpec(OptHex, 'x', "hex-suffixes", OptKind.OptionalValue),
            new OptSpec(OptNumeric, '\0', "numeric-suffixes", OptKind.OptionalValue),
            new OptSpec(OptAddSuffix, '\0', "additional-suffix", OptKind.Value),
        },
        validButUnsupported: SplitValidButUnsupported,
        allowAbbrev: true,
        numericShorthandId: OptLines,
        gnuInfoOptions: true,
        // GNU split's long_options order (oracle: `split --li=3` → '--lines' '--line-bytes').
        longOptionOrder: new[] { "bytes", "lines", "line-bytes", "number" });

    /// <summary>Pure argv scan (unit-test seam).</summary>
    internal static ParsedArgs ScanArgs(string[] args) => ArgParser.Parse(args, SplitSpec);

    internal sealed class SplitArgs
    {
        public ParsedArgs Parsed = null!;
        public int Lines = 1000;
        public long? Bytes;
        public int SuffixLength = 2;
        public bool Numeric;

        /// <summary><c>-n CHUNKS</c> (null = not given): N / K/N bytes, l/N, l/K/N, r/N, r/K/N.</summary>
        public SplitChunkSpec? Chunk;

        /// <summary>
        /// <c>-x</c> / <c>--hex-suffixes[=FROM]</c>: hexadecimal suffix. GNU 9.4 quirk (oracle): the SHORT <c>-d</c>
        /// wins over <c>-x</c> in either order, while the long <c>--numeric-suffixes</c> does not.
        /// </summary>
        public bool Hex;
        public int NumericStart;

        /// <summary>The <c>--numeric-suffixes=FROM</c> digits as typed (null = none given).</summary>
        public string? NumericFromText;

        /// <summary>
        /// GNU auto-extends the suffix (xyz -> xzaaa) only when neither a non-zero <c>-a N</c> nor a
        /// <c>--numeric-suffixes=FROM</c> fixed the length.
        /// </summary>
        public bool SuffixAuto = true;
        public string AdditionalSuffix = string.Empty;
        public List<string> Operands = new();
        public string? Error;
    }

    /// <summary>
    /// Scan + validate like GNU (exit 1): counts are positive (<c>-l 0</c>, <c>-l x</c>, <c>-b 1x</c>
    /// are errors — the old scan silently used 1000 lines), <c>-b</c> takes GNU SIZE suffixes
    /// (K M G ... KB MB ...; the old scan knew only K/M/G and read <c>1KB</c> as 1),
    /// <c>-l</c> together with <c>-b</c> is "cannot split in more than one way", and a third operand
    /// is "extra operand".
    /// </summary>
    internal static SplitArgs Plan(string[] args)
    {
        var s = new SplitArgs { Parsed = ScanArgs(args) };
        s.Operands = s.Parsed.Operands();
        if (s.Parsed.HasError) return s;

        bool suffixGiven = false;
        bool hexSeen = false, decimalShortSeen = false;
        foreach (var tok in s.Parsed.Tokens)
        {
            if (tok.Kind != ArgTokKind.Option) continue;
            string v = tok.Value ?? string.Empty;
            switch (tok.OptId)
            {
                case OptLines:
                    if (!TryPositive(v, out int lines)) { s.Error = $"split: invalid number of lines: '{v}'"; return s; }
                    s.Lines = lines;
                    break;
                case OptBytes:
                    if (!GnuNumber.TryParse(v, out int bytes, out char sign) || sign != '\0' || bytes < 1)
                    { s.Error = $"split: invalid number of bytes: '{v}'"; return s; }
                    s.Bytes = bytes;
                    break;
                case OptSuffixLen:
                    if (!TryDigits(v, out int len)) { s.Error = $"split: invalid suffix length: '{v}'"; return s; }
                    if (len < 1) { s.SuffixLength = 2; suffixGiven = false; }   // -a 0 = auto length
                    else { s.SuffixLength = len; suffixGiven = true; }
                    break;
                case OptNumber:
                    if (!SplitChunks.TryParse(v, out var chunk, out string chunkError)) { s.Error = $"split: {chunkError}"; return s; }
                    s.Chunk = chunk;
                    break;
                case OptDecimalShort:
                    s.Numeric = true;
                    decimalShortSeen = true;
                    break;
                case OptNumeric:
                case OptHex:
                {
                    bool isHex = tok.OptId == OptHex;
                    if (isHex) hexSeen = true; else s.Numeric = true;
                    if (tok.Value is { Length: > 0 } from)
                    {
                        // Hex digits are lowercase only (oracle: `--hex-suffixes=1F` is invalid).
                        if (isHex ? !TryHexDigits(from, out int hstart) : !TryDigits(from, out hstart))
                        {
                            s.Error = $"split: '{from}': invalid start value for {(isHex ? "hexadecimal" : "numerical")} suffix\nTry 'split --help' for more information.";
                            return s;
                        }
                        s.NumericStart = hstart;
                        s.NumericFromText = from;
                    }
                    break;
                }
                case OptAddSuffix:
                    s.AdditionalSuffix = v;
                    break;
            }
        }

        s.Hex = hexSeen && !decimalShortSeen;
        if (s.Hex) s.Numeric = true;

        if (s.Chunk is { } chunkSpec)
        {
            // GNU: one way to split only (a second -n counts too), and the suffix is sized for N files.
            if (s.Parsed.All(OptNumber).Count() > 1 || s.Parsed.Has(OptLines) || s.Parsed.Has(OptBytes))
            {
                s.Error = "split: cannot split in more than one way\nTry 'split --help' for more information.";
                return s;
            }
            int radix = s.Hex ? 16 : s.Numeric ? 10 : 26;
            int needed = SplitChunks.SuffixLengthNeeded(chunkSpec.N, radix);
            if (suffixGiven)
            {
                if (s.SuffixLength < needed)
                {
                    s.Error = $"split: the suffix length needs to be at least {needed}";
                    return s;
                }
            }
            else
            {
                s.SuffixLength = Math.Max(2, needed);
            }
            s.SuffixAuto = false;   // the length is fixed for N files: no xzaaa growth
        }

        if (s.NumericFromText is { } fromText)
        {
            s.SuffixAuto = false;   // FROM fixes the length (GNU: x05..x99, then exhausted)
            if (fromText.Length > s.SuffixLength)
            {
                s.Error = "split: numerical suffix start value is too large for the suffix length\nTry 'split --help' for more information.";
                return s;
            }
        }
        else if (suffixGiven) s.SuffixAuto = false;

        if (s.Parsed.Has(OptLines) && s.Parsed.Has(OptBytes))
        {
            s.Error = "split: cannot split in more than one way";
            return s;
        }
        if (s.Operands.Count > 2)
        {
            s.Error = FileSystemHelpers.ExtraOperandMessage("split", s.Operands[2]);
            return s;
        }
        return s;
    }

    private static bool TryDigits(string s, out int n)
    {
        n = 0;
        if (s.Length == 0) return false;
        long v = 0;
        foreach (char c in s)
        {
            if (c < '0' || c > '9') return false;
            v = Math.Min(v * 10 + (c - '0'), int.MaxValue);
        }
        n = (int)v;
        return true;
    }

    private static bool TryHexDigits(string s, out int n)
    {
        n = 0;
        if (s.Length == 0) return false;
        long v = 0;
        foreach (char c in s)
        {
            int d = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
            if (d < 0) return false;
            v = Math.Min(v * 16 + d, int.MaxValue);
        }
        n = (int)v;
        return true;
    }

    private static bool TryPositive(string s, out int n) => TryDigits(s, out n) && n >= 1;
    /// <summary>The bash <c>-d</c> (numeric suffixes) switch.</summary>
    [Parameter]
    public SwitchParameter D { get; set; }

    /// <summary>The bash <c>-a N</c> (suffix length) value flag.</summary>
    [Parameter]
    public int? A { get; set; }

    /// <summary>Decoy for the unsupported <c>-e</c> (--elide-empty-files). Bare
    /// <c>-e</c> prefix-collides with <c>-ErrorAction</c>/<c>-ErrorVariable</c> and
    /// crashed the binder; re-injected below so the classifier fires exit 2.</summary>
    [Parameter] public SwitchParameter E { get; set; }

    /// <summary>Decoy for the unsupported <c>-C N</c> (--line-bytes). Bare <c>-C</c>
    /// silently bound <c>-Confirm</c>; re-injected below so the classifier fires.</summary>
    [Parameter] public SwitchParameter C { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    private readonly List<PSObject> _pipeline = new();
    private SplitSuffixSequence _suffixes = null!;

    // Records become LINES first: a piece without its newline (`printf a`) waits for the rest (LineAssembler).
    private readonly LineAssembler _lines = new();

    protected override void ProcessRecord()
    {
        if (_lines.Feed(InputObject) is { } record) { InputObject = record; ProcessInputRecord(); }
    }

    private void ProcessInputRecord()
    {
        if (InputObject != null)
        {
            _pipeline.Add(InputObject);
        }
    }

    protected override void EndProcessing()
    {
        if (_lines.Flush() is { } last) { InputObject = last; ProcessInputRecord(); }
        // Re-inject the decoy-bound flags (bare -d/-a/-e/-C never reach Arguments: the binder
        // eats or crashes them) so the shared parser sees the whole argv.
        var raw = Arguments ?? Array.Empty<string>();
        var pre = new List<string>();
        if (D.IsPresent) pre.Add("-d");
        if (A.HasValue) { pre.Add("-a"); pre.Add(A.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (E.IsPresent) pre.Add("-e");
        if (C.IsPresent) pre.Add("-C");
        var args = pre.Count == 0 ? raw : pre.Concat(raw).ToArray();

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "split", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "split"))
            {
                WriteObject(line);
            }
            return;
        }

        var plan = Plan(args);
        if (FileSystemHelpers.TryWriteParseError(this, "split", plan.Parsed)) return;
        if (FileSystemHelpers.TryHandleInfoOptions(this, "split", plan.Parsed)) return;
        if (plan.Error is { } planError)
        {
            FileSystemHelpers.WriteBashError(this, planError);
            return;
        }

        int? lineCount = plan.Lines;
        long? byteSize = plan.Bytes;
        string additionalSuffix = plan.AdditionalSuffix;
        bool numericSuffix = plan.Numeric;
        _suffixes = new SplitSuffixSequence(numericSuffix, plan.SuffixLength, plan.SuffixAuto, plan.NumericFromText, plan.Hex);
        int suffixLength = plan.SuffixLength;
        var operands = plan.Operands;
        IEnumerable<string> lines;
        string? fileReadPath = null;
        string prefix = "x";

        if (operands.Count >= 1)
        {
            string filePath = operands[0];
            if (filePath != "-")
            {
                filePath = FileSystemHelpers.ProviderPath(this, filePath);
            }
            if (filePath == "-")
            {
                var pipelineLines = new List<string>();
                CollectPipelineLines(pipelineLines);
                lines = pipelineLines;
            }
            else
            {
                lines = ReadLinesTrackingTerminator(filePath);
                fileReadPath = filePath;
            }
            if (operands.Count >= 2)
            {
                prefix = operands[1];
            }
        }
        else if (_pipeline.Count > 0)
        {
            var pipelineLines = new List<string>();
            CollectPipelineLines(pipelineLines);
            lines = pipelineLines;
        }
        else
        {
            // No FILE is `-` (GNU): standard input, which is empty here — nothing to split, status 0.
            lines = new List<string>();
        }

        // Resolve working directory exactly as the oracle did: Join-Path $PWD ...
        string cwd = SessionState.Path.CurrentLocation.Path;

        if (plan.Chunk is { } chunkSpec)
        {
            WriteChunked(lines, cwd, prefix, chunkSpec, additionalSuffix, fileReadPath);
            return;
        }

        // -b: byte-size mode. Reconstruct the (CRLF-normalized) content bytes and
        // chunk them by size, rather than by line count.
        if (byteSize is > 0)
        {
            WriteByteePieces(lines, cwd, prefix, byteSize.Value, suffixLength, numericSuffix, additionalSuffix);
            return;
        }

        WritePieces(lines, cwd, prefix, lineCount.Value, suffixLength, numericSuffix, fileReadPath, additionalSuffix);
        TrimLastPieceTerminator();
    }

    // split copies its input byte-for-byte into the pieces, so an input whose last line has
    // no newline leaves its LAST piece without one (GNU: `printf 'a\nb' | split -l1` -> "b").
    // Every piece is written terminated; this undoes that for the final one.
    private bool _inputUnterminated;
    private string? _lastPiecePath;

    private IEnumerable<string> ReadLinesTrackingTerminator(string path)
    {
        foreach (var line in BashFileSystem.ReadTextLines(path, exact: true))
        {
            _inputUnterminated = !line.HasTrailingNewline;
            yield return line.Text;
        }
    }

    private void TrimLastPieceTerminator()
    {
        if (!_inputUnterminated || _lastPiecePath is null) return;
        try
        {
            using var fs = new FileStream(_lastPiecePath, FileMode.Open, FileAccess.ReadWrite);
            if (fs.Length > 0) fs.SetLength(fs.Length - 1);
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            FileSystemHelpers.WriteBashError(this, $"split: {BashPath.ToShell(_lastPiecePath)}: {ex.Message}");
        }
    }

    /// <summary>
    /// <c>-n CHUNKS</c>: the whole input is divided into N chunks by <see cref="SplitChunks"/>. With a
    /// K the chunk goes to stdout (exact bytes) and no file is made; otherwise every one of the N
    /// files is created, empty ones included.
    /// </summary>
    private void WriteChunked(
        IEnumerable<string> lines, string cwd, string prefix, SplitChunkSpec spec, string additionalSuffix,
        string? fileReadPath)
    {
        byte[] bytes;
        try
        {
            var list = lines as IList<string> ?? lines.ToList();
            bytes = list.Count == 0
                ? Array.Empty<byte>()
                : RawBytes.GetBytes(string.Join("\n", list) + (_inputUnterminated ? string.Empty : "\n"));
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            string name = fileReadPath is null ? "-" : BashPath.ToShell(fileReadPath);
            FileSystemHelpers.WriteBashError(this,
                $"split: cannot open '{name}' for reading: {FileSystemHelpers.ReadErrorMessage(ex)}");
            return;
        }

        byte[][] chunks = SplitChunks.Partition(bytes, spec.Kind, spec.N);
        if (spec.K > 0)
        {
            var emitter = new ByteRecordEmitter(o => WriteObject(o));
            emitter.Append(chunks[spec.K - 1]);
            emitter.Finish();
            return;
        }

        foreach (var chunk in chunks)
        {
            string? suffix = _suffixes.Next();
            if (suffix is null) { SuffixesExhausted(); return; }
            string outName = prefix + suffix + additionalSuffix;
            string outPath = Path.IsPathRooted(outName) ? outName : Path.Combine(cwd, outName);
            try
            {
                FileSystemHelpers.ThrowIfNotWritableName(outPath);
                File.WriteAllBytes(outPath, chunk);
                WorkspaceCache.NotifyWrite(outPath);
            }
            catch (Exception ex)
            {
                if (FileSystemHelpers.IsPipelineStop(ex)) throw;
                FileSystemHelpers.WriteBashError(this, $"split: {BashPath.ToShell(outPath)}: {FileSystemHelpers.ReadErrorMessage(ex)}");
                return;
            }
        }
    }

    private void WriteByteePieces(
        IEnumerable<string> lines, string cwd, string prefix, long byteSize,
        int suffixLength, bool numericSuffix, string additionalSuffix)
    {
        byte[] bytes;
        try
        {
            var content = string.Join("\n", lines);
            if (!_inputUnterminated) content += "\n";
            bytes = RawBytes.GetBytes(content);
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            FileSystemHelpers.WriteBashError(this, $"split: {ex.Message}");
            return;
        }

        int chunkIndex = 0;
        for (long offset = 0; offset < bytes.Length; offset += byteSize)
        {
            int len = (int)Math.Min(byteSize, bytes.Length - offset);
            string? suffix = _suffixes.Next();
            if (suffix is null) { SuffixesExhausted(); return; }
            string outName = prefix + suffix + additionalSuffix;
            string outPath = Path.IsPathRooted(outName) ? outName : Path.Combine(cwd, outName);
            try
            {
                using var fs = File.Create(outPath);
                fs.Write(bytes, (int)offset, len);
                WorkspaceCache.NotifyWrite(outPath);
            }
            catch (Exception ex)
            {
                if (FileSystemHelpers.IsPipelineStop(ex)) throw;
                FileSystemHelpers.WriteBashError(this, $"split: {BashPath.ToShell(outPath)}: {FileSystemHelpers.ReadErrorMessage(ex)}");
                return;
            }
            chunkIndex++;
        }
    }

    private void WritePieces(
        IEnumerable<string> lines,
        string cwd,
        string prefix,
        int lineCount,
        int suffixLength,
        bool numericSuffix,
        string? fileReadPath,
        string additionalSuffix)
    {
        int chunkIndex = 0;
        var chunk = new List<string>(Math.Min(lineCount, 4096));

        try
        {
            foreach (var line in lines)
            {
                chunk.Add(line);
                if (chunk.Count >= lineCount)
                {
                    if (!WriteChunk(chunk, cwd, prefix, chunkIndex, suffixLength, numericSuffix, additionalSuffix))
                    {
                        return;
                    }
                    chunkIndex++;
                    chunk.Clear();
                }
            }

            if (chunk.Count > 0)
            {
                WriteChunk(chunk, cwd, prefix, chunkIndex, suffixLength, numericSuffix, additionalSuffix);
            }
        }
        catch (Exception ex) when (fileReadPath is not null)
        {
            // GNU: split: cannot open 'x' for reading: No such file or directory
            FileSystemHelpers.WriteBashError(this,
                $"split: cannot open '{BashPath.ToShell(fileReadPath)}' for reading: {FileSystemHelpers.ReadErrorMessage(ex)}");
        }
    }

    private bool WriteChunk(
        List<string> chunk,
        string cwd,
        string prefix,
        int chunkIndex,
        int suffixLength,
        bool numericSuffix,
        string additionalSuffix)
    {
        string? suffix = _suffixes.Next();
        if (suffix is null) { SuffixesExhausted(); return false; }

        string outName = prefix + suffix + additionalSuffix;
        string outPath = Path.IsPathRooted(outName)
            ? outName
            : Path.Combine(cwd, outName);

        string content = string.Join("\n", chunk) + "\n";
        try
        {
            FileSystemHelpers.ThrowIfNotWritableName(outPath);
            File.WriteAllBytes(outPath, RawBytes.GetBytes(content));
            WorkspaceCache.NotifyWrite(outPath);
            _lastPiecePath = outPath;
            return true;
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            string normalized = BashPath.ToShell(outPath);
            FileSystemHelpers.WriteBashError(
                this, $"split: {normalized}: {FileSystemHelpers.ReadErrorMessage(ex)}");
            return false;
        }
    }

    private void SuffixesExhausted() =>
        FileSystemHelpers.WriteBashError(this, "split: output file suffixes exhausted");

    private void CollectPipelineLines(List<string> lines)
    {
        foreach (var item in _pipeline)
        {
            foreach (var (text, unterminated) in BashRuntime.RecordLines(item))
            {
                lines.Add(text);
                _inputUnterminated = unterminated;
            }
        }
    }

}
