using System.Linq;
using System.Management.Automation;
using PsBash.Cmdlets.Args;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashCat</c> function
/// (REFACTOR-2 Phase 1c). Concatenates pipeline and/or file input, matching the
/// bash <c>cat</c> command.
///
/// Behavioral parity oracle: the original psm1 function. This cmdlet reproduces
/// its exact two-path structure:
/// <list type="bullet">
/// <item><b>Fast path</b> — bare <c>cat</c> with no flags. Pipeline items pass
/// through (a multi-line item is split into its lines; a single-line item is
/// re-emitted as-is, preserving its typed object); file operands are read with
/// CRLF normalization and emitted one <c>PsBash.TextOutput</c> object per line
/// via <see cref="BashRuntime.EmitBashLines"/>.</item>
/// <item><b>Flagged path</b> — <c>-n</c> (number all lines), <c>-b</c> (number
/// non-blank lines), <c>-s</c> (squeeze consecutive blank lines), <c>-E</c>
/// (append <c>$</c> at line end), <c>-T</c> (render tabs as <c>^I</c>). Each
/// line becomes a typed <c>PsBash.CatLine</c> PSObject with <c>LineNumber</c>,
/// <c>Content</c>, <c>FileName</c>, and the formatted <c>BashText</c>. The
/// numbering, squeeze, and tab/end transforms reproduce the psm1 oracle's
/// <c>$emitLine</c> closure exactly (numbering is 6-wide, tab-separated;
/// <c>-b</c> only numbers non-blank lines; <c>-s</c> drops a blank line that
/// follows a blank line).</item>
/// </list>
/// Stdin is consumed only when there are no file operands or an explicit
/// <c>-</c> operand is present — matching the oracle. Flags are parsed via
/// <see cref="BashRuntime.ConvertFromBashArgs"/>.
///
/// <b>Streaming:</b> stdin records are emitted from <see cref="ProcessRecord"/>
/// as they arrive instead of being buffered into a list and processed in
/// <see cref="EndProcessing"/> — a bare <c>cat</c> on a huge pipe must not
/// materialize the whole stream in memory. Flags / operands are parsed lazily on
/// the first record (or in <see cref="EndProcessing"/> when there is no pipeline
/// input); the flagged-path numbering counters live on the instance so stdin
/// lines and any trailing file lines number continuously. Only a pipeline read FIRST streams (no operand, or
/// <c>-</c> leads); when a file precedes <c>-</c> the records are kept until <c>-</c>'s turn, since GNU cat
/// writes its operands in order (<c>cat head.txt - tail.txt</c> printed the pipeline before head.txt). File
/// operands are read in <see cref="EndProcessing"/>.
///
/// psm1-only dependencies, and why a clean migration is still possible:
/// <c>Resolve-BashGlob</c> needs the <c>$PWD</c> path provider, reachable from a
/// <see cref="PSCmdlet"/> via <see cref="PSCmdlet.SessionState"/>; its glob
/// slice is reimplemented here in C#. A file-read error sets
/// <c>$global:LASTEXITCODE = 1</c> and emits a bash-style error through
/// <see cref="FileSystemHelpers.WriteBashError"/> (one ErrorRecord).
/// The <c>--help</c> path delegates to <c>Show-BashHelp</c>.
///
/// Common-parameter collision: the bash flag <c>-E</c> prefix-collides with the
/// PowerShell common parameters <c>-ErrorAction</c> / <c>-ErrorVariable</c> — an
/// unbound <c>-E</c> would be rejected as ambiguous before reaching
/// <see cref="Arguments"/>. It is therefore declared as an explicit
/// <see cref="SwitchParameter"/> (<see cref="E"/>): an exact parameter-name
/// match beats a common-parameter prefix match. <c>-n</c>, <c>-b</c>, <c>-s</c>,
/// and <c>-T</c> have no colliding prefix and stay in <see cref="Arguments"/>.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashCat")]
[OutputType(typeof(PSObject))]
[OutputType(typeof(string))]
public sealed class InvokeBashCatCommand : BashCmdlet
{
    /// <summary>
    /// The bash <c>-E</c> (show <c>$</c> at line end) switch — declared
    /// explicitly because the bare token <c>-E</c> prefix-collides with
    /// <c>-ErrorAction</c> / <c>-ErrorVariable</c> common parameters. See the
    /// class remarks.
    /// </summary>
    [Parameter]
    public SwitchParameter E { get; set; }

    /// <summary>
    /// Decoy for the valid-but-unsupported <c>-A</c> (show-all). Bare <c>-A</c>
    /// prefix-matches the cmdlet's own <c>-Arguments</c> (the only param starting with
    /// 'a'), silently swallowing the next operand. Re-injected so the classifier fires.
    /// </summary>
    [Parameter]
    public SwitchParameter A { get; set; }

    /// <summary>
    /// Decoy for the valid-but-unsupported <c>-v</c> (show-nonprinting). Bare <c>-v</c>
    /// silently bound <c>-Verbose</c>, so cat produced wrong output with exit 0.
    /// </summary>
    [Parameter]
    public SwitchParameter V { get; set; }

    /// <summary>
    /// Emitter-only: the file is a command's STDIN (<c>cmd &lt; file</c>), a byte stream, so read it exactly —
    /// no CRLF or BOM rewriting — where a file OPERAND of <c>cat</c> keeps the line tools' "CRLF / BOM are
    /// transparent" policy. Named so that no prefix of it is a cat flag (<c>-s</c>, <c>-n</c>, <c>-b</c>, …).
    /// </summary>
    [Parameter(DontShow = true)]
    public SwitchParameter RawStdinBytes { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    /// <summary>
    /// Valid GNU <c>cat</c> options ps-bash does not implement, refused loudly (exit 2) by the
    /// shared parser: -A / -e / -t / -v (and --show-all / --show-nonprinting) all need the
    /// <c>-v</c> caret/M- notation for non-printing characters, which is not implemented.
    /// (A string[] on purpose: CommonParameterCollisionGuardTests enumerates static string sets.)
    /// </summary>
    private static readonly string[] CatValidButUnsupported = Array.Empty<string>();

    private const string OptNumber = "number", OptNonBlank = "nonblank", OptSqueeze = "squeeze",
        OptEnds = "ends", OptTabs = "tabs", OptIgnored = "ignored",
        OptShowAll = "showall", OptEndsNonprint = "e", OptTabsNonprint = "t", OptNonprint = "nonprint";

    /// <summary>GNU cat long_options[] order; getopt_long lists ambiguous-prefix candidates in it.</summary>
    private static readonly string[] CatLongOptionOrder = { "number-nonblank", "number", "squeeze-blank", "show-nonprinting", "show-ends", "show-tabs", "show-all" };

    /// <summary>
    /// cat's option surface (GNU coreutils 9.4: -A -b -e -E -n -s -t -T -u -v + --show-all
    /// --number-nonblank --show-ends --number --squeeze-blank --show-tabs --show-nonprinting).
    /// <c>-u</c> is "(ignored)" in GNU and is accepted as a no-op here too. Built once for the
    /// shared ordered parser.
    /// </summary>
    private static readonly OptSpecSet CatSpec = new(
        new[]
        {
            new OptSpec(OptNumber, 'n', "number"),
            new OptSpec(OptNonBlank, 'b', "number-nonblank"),
            new OptSpec(OptSqueeze, 's', "squeeze-blank"),
            new OptSpec(OptEnds, 'E', "show-ends"),
            new OptSpec(OptTabs, 'T', "show-tabs"),
            new OptSpec(OptIgnored, 'u', null),
            new OptSpec(OptShowAll, 'A', "show-all"),
            new OptSpec(OptEndsNonprint, 'e', null),
            new OptSpec(OptTabsNonprint, 't', null),
            new OptSpec(OptNonprint, 'v', "show-nonprinting"),
        },
        validButUnsupported: CatValidButUnsupported,
        allowAbbrev: true,
        gnuInfoOptions: true,
        longOptionOrder: CatLongOptionOrder);

    /// <summary>Pure argv scan (unit-test seam): options, operands and the first error.</summary>
    internal static ParsedArgs ScanArgs(string[] args) => ArgParser.Parse(args, CatSpec);

    /// <summary>The resolved meaning of a cat argv (shared by the cmdlet and the fused core).</summary>
    internal sealed class CatArgs
    {
        public ParsedArgs Parsed = null!;
        public bool NumberAll, NumberNonBlank, Squeeze, ShowEnds, ShowTabs;
        /// <summary>-v / -A / -e / -t: control bytes as ^X, high bytes as M-X (GNU cat -v).</summary>
        public bool ShowNonprinting;
        public List<string> Operands = new();

        /// <summary>True when nothing further should execute: scan error or --help/--version.</summary>
        public bool Declined =>
            Parsed.HasError || Parsed.Has(OptSpecSet.HelpId) || Parsed.Has(OptSpecSet.VersionId);

        public bool HasFlags => NumberAll || NumberNonBlank || Squeeze || ShowEnds || ShowTabs || ShowNonprinting;
    }

    /// <summary>
    /// GNU <c>cat -v</c> rendering of one line: every BYTE of the line (escaped-byte markers are their
    /// original byte, valid UTF-8 is its UTF-8 bytes) is shown as itself when printable ASCII, ^X for
    /// control bytes (DEL = ^?), and M-X for bytes >= 128 (M-^X for 128..159, M-^? for 255). TAB is left
    /// alone here (-T owns it; newline never occurs inside a line).
    /// </summary>
    internal static string ShowNonprintingBytes(string line)
    {
        if (line.Length == 0) return line;
        bool plain = true;
        foreach (var ch in line)
            if (ch > 126 || (ch < 32 && ch != '\t')) { plain = false; break; }
        if (plain) return line;

        var bytes = RawBytes.GetBytes(line);
        var sb = new System.Text.StringBuilder(bytes.Length + 8);
        foreach (var b0 in bytes)
        {
            int b = b0;
            if (b >= 128)
            {
                sb.Append("M-");
                b -= 128;
            }
            if (b == 9 && b0 < 128) sb.Append('\t');
            else if (b < 32) sb.Append('^').Append((char)(b + 64));
            else if (b == 127) sb.Append("^?");
            else sb.Append((char)b);
        }
        return sb.ToString();
    }

    /// <summary>Scan + resolve (any order, any bundling; repeats are harmless).</summary>
    internal static CatArgs Plan(string[] args)
    {
        var p = ScanArgs(args);
        return new CatArgs
        {
            Parsed = p,
            NumberAll = p.Has(OptNumber),
            NumberNonBlank = p.Has(OptNonBlank),
            Squeeze = p.Has(OptSqueeze),
            ShowEnds = p.Has(OptEnds) || p.Has(OptShowAll) || p.Has(OptEndsNonprint),
            ShowTabs = p.Has(OptTabs) || p.Has(OptShowAll) || p.Has(OptTabsNonprint),
            ShowNonprinting = p.Has(OptNonprint) || p.Has(OptShowAll) || p.Has(OptEndsNonprint) || p.Has(OptTabsNonprint),
            Operands = p.Operands(),
        };
    }

    /// <summary>Arguments with the decoy-bound flags put back as typed (bare -A binds -Arguments, -v binds -Verbose, -E
    /// binds the E switch, and each decoy takes both cases: -e is not -E): <see cref="BashRuntime.TypedArguments"/>.</summary>
    private string[] ArgsWithDecoys() => BashRuntime.TypedArguments(this, Arguments);

    private CatArgs? _plan;
    // Parsed-once flag / operand state.
    private bool _parsed;
    private bool _numberAll, _numberNonBlank, _squeezeBlanks, _showEnds, _showTabs, _showNonprinting, _hasFlags;
    private List<string> _operands = new();
    private bool _readStdin;
    // True when stdin must NOT be streamed: a file-only invocation, or a
    // --help / --version / unknown-option request whose output EndProcessing
    // produces instead. In every such case the buffered oracle ignored stdin.
    private bool _suppressStdin;

    // Flagged-path numbering counters — shared across the stdin stream and the
    // trailing file reads so numbering is continuous (stdin first, then files).
    private int _lineNum;
    private int _nonBlankNum;
    private bool _lastWasBlank;
    // The last line written had no newline: the next piece, from whichever input, continues it.
    private bool _midLine;

    private bool _hadError;
    // The first stdin record was looked at for the shell's own output file; it was (the rest are dropped).
    private bool _stdinChecked, _stdinRefused;

    // The pipeline waits for its operand's turn: a file operand comes before the first `-`.
    private bool _bufferStdin;
    private readonly List<object> _stdinBuffer = new();

    private void ParseOnce()
    {
        if (_parsed) return;
        _parsed = true;

        var args = ArgsWithDecoys();

        // Shared ordered parser: bundles (-nE, -Es), long forms (--number), unique-prefix
        // abbreviations (--squeeze), `--`, and the unsupported/unknown classifier in ONE scan.
        // A scan error is reported from EndProcessing; stdin is not streamed for it.
        var plan = Plan(args);
        _plan = plan;
        _numberAll = plan.NumberAll;
        _numberNonBlank = plan.NumberNonBlank;
        _squeezeBlanks = plan.Squeeze;
        _showEnds = plan.ShowEnds;
        _showTabs = plan.ShowTabs;
        _showNonprinting = plan.ShowNonprinting;
        _hasFlags = plan.HasFlags;
        _operands = plan.Operands;
        _readStdin = _operands.Count == 0 || _operands.Any(IsStdin);

        // Help / version / a scan error all make EndProcessing emit something other than the
        // catenation and return early; the oracle ignored stdin in those cases. A file-only
        // invocation likewise never reads stdin. In all of these we must not stream the pipeline.
        bool helpOrVersion = Array.IndexOf(args, "--help") >= 0
            || Array.IndexOf(args, "--version") >= 0;
        _suppressStdin = !_readStdin || helpOrVersion || plan.Declined;
        _bufferStdin = _readStdin && _operands.Count > 0 && !IsStdin(_operands[0]);
    }

    /// <summary><c>-</c>, <c>/dev/stdin</c> or <c>/dev/fd/0</c>: this cat's own pipeline input or, with no pipeline (a name
    /// the emitter could not see: <c>cat "$f"</c>, <c>cmd &lt; "$f"</c>), the stdin of the scope it runs in
    /// (<see cref="EmitSharedStdin"/>).</summary>
    private static bool IsStdin(string operand) => FileSystemHelpers.IsStdinOperand(operand);

    protected override void ProcessRecord()
    {
        if (InputObject == null) return;

        ParseOnce();
        if (_suppressStdin || !AcceptsStdin(InputObject)) return;
        if (_bufferStdin) { _stdinBuffer.Add(InputObject); return; }
        EmitStdinRecord(InputObject);
    }

    /// <summary>The rest of the shared stdin (<see cref="SharedStdin"/>), one record at a time; nothing without one.</summary>
    private void EmitSharedStdin()
    {
        var stdin = SharedStdin.Get(SessionState);
        while (SharedStdin.TryTake(stdin, out var record) && AcceptsStdin(record!))
            EmitStdinRecord(record!);
    }

    /// <summary>False when stdin is the shell's own output file (reported once, status 1): the rest is not read.</summary>
    private bool AcceptsStdin(object input)
    {
        if (_stdinRefused) return false;
        // `cat < log` (or `cat -`) after `exec >log`: stdin is the shell's own output file. GNU cat refuses it
        // ("cat: -: input file is output file", status 1) instead of reading what it writes, for ever.
        if (!_stdinChecked)
        {
            _stdinChecked = true;
            if (RegularStdin.TryClaim(input, out _, out string? file) && file is not null
                && ReadsTheShellsOutput(file, unreadOnly: true))
            {
                FileSystemHelpers.WriteBashError(this, "cat: -: input file is output file");
                _hadError = true;
                _stdinRefused = true;
                return false;
            }
        }
        return true;
    }

    private void EmitStdinRecord(object input)
    {
        if (!_hasFlags)
        {
            // Fast path: pass items through, splitting a multi-line item.
            var pieces = BashRuntime.SplitRecordExact(input, out bool unterminated);
            if (pieces.Length == 1)
            {
                WriteObject(input);
            }
            else
            {
                // Multi-line record: split into text lines, last keeps the missing newline.
                for (int p = 0; p < pieces.Length; p++)
                    WriteObject(BashRuntime.TextRecord(pieces[p], unterminated && p == pieces.Length - 1));
            }
            return;
        }

        // Flagged path (-n/-b/-E/-T/-s) TRANSFORMS the line, so it emits fresh CatLine
        // text records, never the upstream object. A multi-line record (printf 'b\na') is
        // numbered line by line; the last line keeps the source's missing newline.
        var lines = BashRuntime.SplitRecordExact(input, out bool lastOpen);
        for (int p = 0; p < lines.Length; p++)
            EmitLine(lines[p], string.Empty, lastOpen && p == lines.Length - 1);
    }

    protected override void EndProcessing()
    {
        ParseOnce();

        var args = ArgsWithDecoys();

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "cat", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "cat"))
            {
                WriteObject(line);
            }
            return;
        }

        if (_plan is { } plan)
        {
            if (FileSystemHelpers.TryWriteParseError(this, "cat", plan.Parsed)) return;
            if (FileSystemHelpers.TryHandleInfoOptions(this, "cat", plan.Parsed)) return;
        }
        // Operands in argv order. A streamed pipeline was already written (it led); the first `-` writes a kept
        // one; a later `-` finds stdin exhausted and adds nothing, as in GNU.
        bool piped = MyInvocation.ExpectingInput;
        bool stdinDone = piped && !_bufferStdin;
        // `f() { cat "$@"; }` called without arguments: no operand is stdin too, which the emitter could not see.
        if (_operands.Count == 0 && !piped) EmitSharedStdin();
        foreach (var operand in _operands)
        {
            if (IsStdin(operand))
            {
                if (stdinDone) continue;
                if (!piped) EmitSharedStdin();
                foreach (var rec in _stdinBuffer) EmitStdinRecord(rec);
                _stdinBuffer.Clear();
                stdinDone = true;
                continue;
            }
            foreach (var filePath in FileSystemHelpers.ClaimedReaderPaths(this, new[] { operand }))
            {
                if (ReadsTheShellsOutput(filePath, unreadOnly: true))
                {
                    FileSystemHelpers.WriteBashError(this, $"cat: {operand}: input file is output file");
                    _hadError = true;
                    continue;
                }
                EmitFile(filePath);
            }
        }
        if (_hadError)
        {
            FileSystemHelpers.SetLastExitCode(this, 1);
        }
    }

    /// <summary>One file operand: one text record per line (fast path), or numbered / marked lines (flagged path,
    /// numbering continuing from the stdin lines before it).</summary>
    private void EmitFile(string filePath)
    {
        try
        {
            if (!_hasFlags)
            {
                // `cmd < f`: the reader may ask whether its stdin is a regular file (wc's column width, RegularStdin).
                bool first = true;
                bool offer = RawStdinBytes && File.Exists(filePath) && !FileSystemHelpers.IsNullDevice(filePath);
                foreach (var line in BashFileSystem.ReadTextLines(filePath, exact: RawStdinBytes, exactIfBinary: true, keepCr: true, keepMark: true))
                {
                    // `cat f`: a mark and a CR go beside the text (StdoutRecord.BesideProperty); `< f` is the file's bytes.
                    string text = line.Text;
                    int beside = RawStdinBytes ? 0 : BashRuntime.TakeBeside(ref text, first, line.HasTrailingNewline);
                    first = false;
                    var record = BashRuntime.WithBeside(BashRuntime.NewBashObject(text, noTrailingNewline: !line.HasTrailingNewline), beside);
                    if (offer)
                    {
                        offer = false;
                        RegularStdin.Offer(record, new FileInfo(filePath).Length, filePath);
                    }
                    WriteObject(record);
                }
            }
            else
            {
                // -v shows control bytes (a CR before the LF is ^M), so the read must be exact.
                foreach (var line in BashFileSystem.ReadTextLines(filePath, exact: _showNonprinting, exactIfBinary: true, keepCr: true, keepMark: true))
                    EmitLine(line.Text, filePath, !line.HasTrailingNewline, ofFile: !RawStdinBytes);
            }
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            EmitReadError(filePath, "cat", ex);
            _hadError = true;
        }
    }

    /// <summary>
    /// Flagged-path line emitter. Reproduces the psm1 oracle's <c>$emitLine</c>
    /// closure exactly: squeeze-blank drop, 6-wide tab-separated numbering
    /// (<c>-b</c> numbers non-blank only), <c>-T</c> tab rendering, <c>-E</c>
    /// end marker. Counters are instance state so a stdin stream and trailing
    /// file reads number continuously.
    /// </summary>
    private void EmitLine(string content, string fileName, bool unterminated = false, bool ofFile = false)
    {
        bool isBlank = content.Length == 0;
        // A piece that continues an unterminated line (the input before it ended without a newline:
        // `printf q | cat -n - f`, `cat -n u f`) is the SAME output line. GNU numbers a line where it starts, so
        // the piece gets no number and counts nothing (it printed `1 q` then `2 a` on one line, where GNU has `1 qa`).
        bool continues = _midLine;
        _midLine = unterminated;

        if (!continues)
        {
            if (_squeezeBlanks && isBlank && _lastWasBlank)
            {
                return;
            }
            _lastWasBlank = isBlank;

            _lineNum++;
            if (!isBlank)
            {
                _nonBlankNum++;
            }
        }

        string text = content;
        if (_showNonprinting)
        {
            text = ShowNonprintingBytes(text);
        }
        if (_showTabs)
        {
            text = text.Replace("\t", "^I");
        }
        if (_showEnds && !unterminated)
        {
            // GNU prints the `$` just before the newline, so a last line without one gets none.
            text += "$";
        }

        if (continues)
        {
            // the line's number was printed where it started
        }
        else if (_numberNonBlank)
        {
            if (!isBlank)
            {
                text = _nonBlankNum.ToString().PadLeft(6) + "\t" + text;
            }
        }
        else if (_numberAll)
        {
            text = _lineNum.ToString().PadLeft(6) + "\t" + text;
        }

        // The CR of a named file's CRLF line, where nothing was put behind it (-E), goes beside the text (StdoutRecord.BesideProperty).
        int beside = ofFile ? BashRuntime.TakeBeside(ref text, first: false, terminated: !unterminated) : 0;
        var obj = new PSObject();
        obj.TypeNames.Insert(0, "PsBash.CatLine");
        obj.Properties.Add(new PSNoteProperty("LineNumber", _lineNum));
        obj.Properties.Add(new PSNoteProperty("Content", content));
        obj.Properties.Add(new PSNoteProperty("FileName", fileName));
        obj.Properties.Add(new PSNoteProperty(
            "BashText", BashRuntime.NormalizeBashText(text + "\n")));
        if (unterminated) obj.Properties.Add(new PSNoteProperty("NoTrailingNewline", true));
        WriteObject(BashRuntime.WithBeside(obj, beside));
    }

    private void EmitReadError(string path, string command, Exception ex)
    {
        FileSystemHelpers.WriteBashError(this,
            $"{command}: {BashPath.ToShell(path)}: {FileSystemHelpers.ReadErrorMessage(ex, path)}");
    }
}
