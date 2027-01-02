using PsBash.Core;
using System.Linq;
using System.Management.Automation;
using System.Text;
using System.Text.RegularExpressions;
using PsBash.Cmdlets.Args;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashSed</c> function
/// (REFACTOR-2 Phase 3). Stream-edits pipeline or file input, matching the bash
/// <c>sed</c> command.
///
/// Behavioral parity oracle: the original psm1 <c>Invoke-BashSed</c> together
/// with its pure helpers <c>ConvertFrom-SedExpression</c> and
/// <c>Test-SedAddress</c>. All three are reimplemented here in C#:
/// <list type="bullet">
/// <item><b>Expression parsing</b> (<see cref="ParseExpressionCore"/>) — reproduces
/// <c>ConvertFrom-SedExpression</c>: an optional address prefix
/// (<c>/regex/</c>, <c>/start/,/end/</c>, <c>N</c>, <c>N,M</c>, <c>N,$</c>)
/// followed by a command (<c>s</c>, <c>d</c>, <c>D</c>, <c>p</c>, <c>P</c>,
/// <c>N</c>, <c>q</c>, <c>a</c>, <c>i</c>, <c>c</c>, <c>y</c>). The <c>s</c>
/// command's replacement backreference translation (<c>\1</c>-<c>\9</c> →
/// <c>$1</c>-<c>$9</c>, <c>\&amp;</c> → <c>$0</c>) and the BRE→.NET
/// metacharacter escaping (when not in extended-regex mode) match the oracle
/// byte-for-byte.</item>
/// <item><b>Address matching + cycle engine</b> (<see cref="SedEngine"/>) — a push state machine
/// (one record in, output out as each cycle completes; range addresses tracked incrementally)
/// reproducing the
/// pattern-space loop with multi-line pattern space (<c>N</c>/<c>D</c>),
/// restart-cycle semantics, <c>p</c>/<c>P</c> printing, <c>a</c>/<c>i</c>/<c>c</c>
/// insert/append, <c>q</c> early-quit, and <c>y</c> transliteration.</item>
/// </list>
/// Records STREAM: pipeline input is fed to the engine per record and file operands are read through a streaming
/// reader (no whole-file read), so retained memory is the pattern space plus a one-record lookahead.
/// File mode resolves operands through <see cref="FileSystemHelpers.ResolveOperandPaths"/> (so a
/// diagnostic names the operand as typed), reads with CRLF normalization, and supports
/// <c>-i[SUFFIX]</c> in-place rewrite with a backup; without <c>-i</c>/<c>-s</c> the files are ONE
/// continuous stream like GNU (line numbers and <c>$</c> span them). Pipeline
/// mode preserves original typed objects where a one-to-one line mapping holds,
/// matching the oracle. File-read / file-write errors emit a bash-style error
/// through <see cref="FileSystemHelpers.WriteBashError"/> (one ErrorRecord);
/// <c>--help</c> delegates to <c>Show-BashHelp</c>.
///
/// Option parsing is the shared ORDERED parser (<see cref="ArgParser"/>, GNU sed 4.9 option table —
/// see <see cref="Plan"/>): repeated <c>-e</c>/<c>-f</c>, bundles (<c>-ne</c>, <c>-nE</c>, <c>-i.bak</c>),
/// unique-prefix long options, the first operand is the script only when no <c>-e</c>/<c>-f</c> was
/// given, usage errors exit 1. The transpiler single-quotes every flag
/// (<c>PsEmitter.OrderedArgCommands</c>), so the whole argv reaches <see cref="Arguments"/> verbatim and
/// in order. Typed directly at PowerShell the binder still intercepts <c>-e</c> (prefix of
/// <c>-ErrorAction</c>; case-insensitive, so <c>-E</c> too), <c>-r</c> and <c>-i</c>: they are declared
/// as <see cref="Expression"/> / <see cref="R"/> / <see cref="I"/> and re-injected as ordinary tokens
/// before parsing, and the psm1 <c>Invoke-BashSed</c> proxy hands every argument over as a literal string
/// so a repeated <c>-e</c> never meets the binder.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashSed")]
[OutputType(typeof(PSObject))]
[OutputType(typeof(string))]
public sealed partial class InvokeBashSedCommand : BashCmdlet
{
    /// <summary>
    /// The bash <c>-e</c> (script expression) value-bearing flag — declared
    /// explicitly because the bare token <c>-e</c> prefix-collides with
    /// <c>-ErrorAction</c> / <c>-ErrorVariable</c> common parameters. Repeatable
    /// (<c>sed -e ... -e ...</c>). See the class remarks.
    /// </summary>
    [Parameter]
    [Alias("e")]
    public string[]? Expression { get; set; }

    /// <summary>
    /// The bash <c>-r</c> (extended / ERE regex) switch — declared explicitly so
    /// the extended-regex bit survives even though <c>-E</c> collides with the
    /// <c>-e</c> expression parameter under case-insensitive binding.
    /// </summary>
    [Parameter]
    public SwitchParameter R { get; set; }

    /// <summary>
    /// The bash <c>-i</c> (in-place edit) switch — declared explicitly because
    /// the bare token <c>-i</c> prefix-collides with the PowerShell common
    /// parameters <c>-InformationAction</c> / <c>-InformationVariable</c>. An
    /// exact parameter-name match beats a common-parameter prefix match. A
    /// bundled short-flag form such as <c>-ni</c> still reaches
    /// <see cref="Arguments"/> and is recovered there.
    /// </summary>
    [Parameter]
    public SwitchParameter I { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    [Parameter(ValueFromPipeline = true)]
    public PSObject? InputObject { get; set; }

    /// <summary>Set by the psm1 proxy only (see InvokeBashGrepCommand.PsBashProxy): behind its steppable pipeline a quit
    /// ignores the rest of the input instead of raising the stop-upstream signal.</summary>
    [Parameter(DontShow = true)] public SwitchParameter PsBashProxy { get; set; }

    // Streaming state: pipeline records feed the engine as they arrive (BeginProcessing resolves the script).
    private bool _pipelineMode, _pDone, _pFinished, _sawRecord, _bufferStdin;
    private char _term = '\n';
    private SedEngine? _engine;
    private RecordSink? _sink;
    private Action? _fileRun;
    private readonly StringBuilder _nulTail = new();
    private List<PSObject>? _stdinBuffer;
    private SedRuntime? _rt;
    private RecordSink? _debugSink;
    private SedFiles? _files;

    protected override void StopProcessing()
    {
        _files?.Stop();
    }

    internal const string OptQuiet = "quiet", OptExpr = "expression", OptFile = "file",
        OptExtended = "extended", OptInPlace = "in-place", OptSeparate = "separate",
        OptNullData = "null-data", OptLineLen = "line-length", OptNoop = "noop", OptDebug = "debug", OptFollowSymlinks = "follow-symlinks",
        OptSandbox = "sandbox";

    /// <summary>GNU sed options ps-bash refuses (exit 2): none left — <c>--debug</c> is implemented.</summary>
    private static readonly string[] SedValidButUnsupported = Array.Empty<string>();

    /// <summary>
    /// sed's option surface (GNU sed 4.9). <c>-i[SUFFIX]</c> / <c>--in-place[=SUFFIX]</c> take an
    /// ATTACHED suffix only (<c>-i.bak</c>; <c>-i -e x</c> means no suffix). <c>-u -b --posix</c> are
    /// accepted no-ops; <c>--sandbox</c> refuses <c>e r R w W</c> and <c>s///e</c> / <c>s///w</c> at parse time
    /// (<see cref="SandboxMessage"/>). Usage errors exit 1. Ambiguity lists follow
    /// GNU's <c>longopts[]</c> table order (<c>--s</c> = silent, sandbox, separate).
    /// </summary>
    private static readonly OptSpecSet SedSpec = new(
        new[]
        {
            new OptSpec(OptQuiet, 'n', "quiet"),
            new OptSpec(OptQuiet, '\0', "silent"),
            new OptSpec(OptExpr, 'e', "expression", OptKind.Value),
            new OptSpec(OptFile, 'f', "file", OptKind.Value),
            new OptSpec(OptExtended, 'E', "regexp-extended"),
            new OptSpec(OptExtended, 'r', null),
            new OptSpec(OptInPlace, 'i', "in-place", OptKind.OptionalValue),
            new OptSpec(OptSeparate, 's', "separate"),
            new OptSpec(OptNullData, 'z', "null-data"),
            new OptSpec(OptNullData, '\0', "zero-terminated"),
            new OptSpec(OptLineLen, 'l', "line-length", OptKind.Value),
            new OptSpec(OptNoop, 'u', "unbuffered"),
            new OptSpec(OptNoop, 'b', "binary"),
            new OptSpec(OptNoop, '\0', "posix"),
            new OptSpec(OptSandbox, '\0', "sandbox"),
            new OptSpec(OptFollowSymlinks, '\0', "follow-symlinks"),
            new OptSpec(OptDebug, '\0', "debug"),
        },
        SedValidButUnsupported,
        allowAbbrev: true,
        gnuInfoOptions: true,
        usageExitCode: 1,
        longOptionOrder: new[]
        {
            "binary", "regexp-extended", "debug", "in-place", "expression", "file", "line-length",
            "null-data", "zero-terminated", "quiet", "posix", "silent", "sandbox", "separate",
            "unbuffered", "version", "help", "follow-symlinks",
        });

    /// <summary>Pure argv scan (unit-test seam).</summary>
    internal static ParsedArgs ScanArgs(string[] args) => ArgParser.Parse(args, SedSpec);

    internal sealed class SedArgs
    {
        public ParsedArgs Parsed = null!;
        public bool Quiet, Extended, Separate, NullData, InPlace, Debug, FollowSymlinks, Sandbox;

        /// <summary>The <c>-l N</c> wrap width of the <c>l</c> command (GNU default 70, 0 = never wrap).</summary>
        public int LineLength = 70;

        /// <summary>The <c>-i</c> backup suffix (null = edit without a backup).</summary>
        public string? Suffix;

        /// <summary>Every <c>-e SCRIPT</c> / <c>-f FILE</c> in command-line order.</summary>
        public List<(bool IsFile, string Value)> Sources = new();

        public List<string> Operands = new();

        public bool Declined =>
            Parsed.HasError || Parsed.Has(OptSpecSet.HelpId) || Parsed.Has(OptSpecSet.VersionId);
    }

    /// <summary>
    /// Scan + interpret. The first non-option operand is the script only when no <c>-e</c>/<c>-f</c>
    /// was given; <c>-s</c> and <c>-i</c> treat each file as its own stream (the EndProcessing caller
    /// reads <see cref="SedArgs.Sources"/>/<see cref="SedArgs.Operands"/>; the fused core reads the same).
    /// </summary>
    internal static SedArgs Plan(string[] args)
    {
        var s = new SedArgs { Parsed = ScanArgs(args) };
        s.Operands = s.Parsed.Operands();
        if (s.Parsed.HasError) return s;
        if (s.Parsed.Has(OptSpecSet.HelpId) || s.Parsed.Has(OptSpecSet.VersionId)) return s;

        foreach (var tok in s.Parsed.Tokens)
        {
            if (tok.Kind != ArgTokKind.Option) continue;
            switch (tok.OptId)
            {
                case OptQuiet: s.Quiet = true; break;
                case OptExpr: s.Sources.Add((false, tok.Value!)); break;
                case OptFile: s.Sources.Add((true, tok.Value!)); break;
                case OptExtended: s.Extended = true; break;
                case OptSeparate: s.Separate = true; break;
                case OptNullData: s.NullData = true; break;
                case OptInPlace:
                    s.InPlace = true;
                    s.Suffix = string.IsNullOrEmpty(tok.Value) ? null : tok.Value;
                    break;
                case OptDebug: s.Debug = true; break;
                case OptFollowSymlinks: s.FollowSymlinks = true; break;
                case OptSandbox: s.Sandbox = true; break;
                case OptLineLen:
                    if (int.TryParse(tok.Value, out int ll) && ll >= 0) s.LineLength = ll;
                    break;
                // OptNoop: accepted, no effect (nothing buffers).
            }
        }
        return s;
    }

    protected override void BeginProcessing()
    {
        base.BeginProcessing();
        FileSystemHelpers.SetLastExitCode(this, 0);

        // Direct PowerShell calls: -e (value-bearing decoy, also what `-E` binds case-insensitively),
        // -r and -i bind declared parameters instead of reaching Arguments. Re-inject them as the
        // ordinary tokens they stand for. Transpiled bash never gets here: the emitter single-quotes
        // every flag (OrderedArgCommands), so the whole argv arrives verbatim and in order.
        var args = BashRuntime.PrependDecoys(Arguments, (R.IsPresent, "-r"), (I.IsPresent, "-i"));
        if (Expression is { Length: > 0 })
        {
            var extra = new List<string>();
            foreach (var e in Expression) { extra.Add("-e"); extra.Add(e); }
            extra.AddRange(args);
            args = extra.ToArray();
        }

        var plan = Plan(args);
        if (FileSystemHelpers.TryWriteParseError(this, "sed", plan.Parsed)) return;
        if (FileSystemHelpers.TryHandleInfoOptions(this, "sed", plan.Parsed)) return;

        var operands = plan.Operands;
        bool suppressDefault = plan.Quiet;
        // Each script keeps where it came from (`-e` number, `-f` file and line), for GNU's error positions.
        var scripts = new List<SedScript>();
        bool anyScript = false;   // a script was read (an emptied `#n` one counts: it is no longer "first")
        int exprNo = 0;

        foreach (var (isFile, value) in plan.Sources)
        {
            if (!isFile)
            {
                exprNo++;
                string chunk = value;
                if (!anyScript && TryStripHashN(ref chunk))
                    suppressDefault = true;   // `#n` on the first line of the first script acts like -n
                anyScript = true;
                // GNU joins -e chunks with a newline, so `-e 'a\' -e text` is one multi-line command.
                if (scripts.Count > 0 && scripts[^1].File == null && scripts[^1].Text.EndsWith('\\'))
                    scripts[^1] = scripts[^1] with { Text = scripts[^1].Text + "\n" + chunk };
                else if (chunk.Length > 0 || scripts.Count > 0)
                    scripts.Add(new SedScript(chunk, ExprNo: exprNo));
                continue;
            }

            // -f script file: ONE sed script; newlines separate commands and a trailing backslash
            // continues onto the next line (the multi-line `a\`/`i\`/`c\` text form). The text is kept whole (its
            // newlines count GNU's `line N`).
            string? resolved = ResolveExistingPath(value);
            string? raw = null;
            if (resolved != null)
            {
                try { raw = BashFileSystem.ReadAllText(resolved); }
                catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex)) { raw = null; }
            }
            if (raw == null)
            {
                EmitError($"sed: couldn't open file {value}: No such file or directory");
                FileSystemHelpers.SetLastExitCode(this, 4);   // GNU: panic, exit 4
                return;
            }
            int fileFirstLine = 1;
            if (!anyScript && TryStripHashN(ref raw))
            {
                suppressDefault = true;
                fileFirstLine = 2;
            }
            anyScript = true;
            scripts.Add(new SedScript(raw, File: value, FirstLine: fileFirstLine));
        }

        // First operand is the script when no -e / -f was given.
        if (plan.Sources.Count == 0 && operands.Count > 0)
        {
            scripts.Add(new SedScript(operands[0]));
            operands.RemoveAt(0);
        }

        if (scripts.Count == 0 && !anyScript)
        {
            EmitError("Usage: sed [OPTION]... {script-only-if-no-other-script} [input-file]...");
            FileSystemHelpers.SetLastExitCode(this, 1);
            return;
        }

        if (!BuildProgram(scripts, plan.Extended, out var commands, out string? buildError, out int buildCode, plan.Sandbox))
        {
            EmitError(buildError!);
            FileSystemHelpers.SetLastExitCode(this, buildCode);
            return;
        }

        _hideCr = !SedLineEnds.WorksOnExactBytes(scripts.Select(s => s.Text), commands, plan.NullData);

        if (plan.InPlace && operands.Count == 0)
        {
            EmitError("sed: no input files");
            FileSystemHelpers.SetLastExitCode(this, 4);
            return;
        }

        // The external world of the new commands (hold space, r/R/w/W/e, --debug). A script of the original
        // command set needs none of it, and then no runtime exists (the engine keeps its historical output order).
        if (plan.Debug || SedEngine.UsesRuntimeFeatures(commands))
        {
            _rt = new SedRuntime { LineLength = plan.LineLength };
            _files = new SedFiles(this);
            _files.Wire(_rt, commands);
            if (plan.Debug)
            {
                // The program listing precedes every record, so it can be written directly. The per-cycle
                // annotations go through the record sink (they interleave with the data it delays by one
                // record) — except under -i, where the data goes to the edited file and the debug text to stdout.
                void Direct(string line) => WriteObject(BashRuntime.NewBashObject(line + "\n"));
                _rt.Debug = Direct;
                SedDebugFormat.PrintProgram(commands, _rt);
                _rt.Debug = line => { if (_debugSink != null) _debugSink.Add(line); else Direct(line); };
            }
        }

        // No operand, or a lone `-` (the pipeline itself): stream records through the engine as they arrive.
        if (operands.Count == 0 || (operands.Count == 1 && operands[0] == "-" && !plan.InPlace))
        {
            StartPipeline(plan, commands, suppressDefault);
            return;
        }

        // File operands run in EndProcessing; pipeline input is ignored unless a `-` operand names it.
        _bufferStdin = operands.Contains("-");
        _fileRun = () => RunFiles(plan, operands, commands, suppressDefault);
    }

    /// <summary>
    /// GNU: when the first two characters of the first script are <c>#n</c> followed by a newline (or the
    /// script ends there), the script acts as if <c>-n</c> was given. Removes that line; true when it was there.
    /// </summary>
    internal static bool TryStripHashN(ref string script)
    {
        if (script == "#n") { script = ""; return true; }
        if (!script.StartsWith("#n\n", StringComparison.Ordinal)) return false;
        script = script.Substring(3);
        return true;
    }

    /// <summary>
    /// One-record delay between the engine and the writer, applying GNU's missing-newline rule (<see cref="SedEnd"/>):
    /// a record that OWES its newline gets it when another record follows (<c>output_missing_newline</c>) and not at
    /// the end; a <see cref="SedEnd.Bare"/> one never gets one; every other record ends in its newline even when it
    /// is the last (<c>printf 'a\nb' | sed -n '$='</c> = <c>2\n</c>).
    /// </summary>
    private sealed class RecordSink
    {
        private readonly Action<string, bool> _write;
        private SedOut? _pending;
        public RecordSink(Action<string, bool> write) { _write = write; }
        public void Add(string text, SedEnd end)
        {
            if (_pending is { } p && !IsNothing(p)) _write(p.Text, p.End != SedEnd.Bare);
            _pending = new SedOut(text, end);
        }
        /// <summary>A <c>--debug</c> annotation line: always newline-terminated.</summary>
        public void Add(string line) => Add(line, SedEnd.Newline);
        public void Complete()
        {
            if (_pending is { } p && !IsNothing(p)) _write(p.Text, p.End == SedEnd.Newline);
            _pending = null;
        }
        // An empty Bare write (q supplying an owed newline) only settles what is owed; it is no record of its own.
        private static bool IsNothing(SedOut o) => o.End == SedEnd.Bare && o.Text.Length == 0;
    }

    /// <summary>Write one output record to stdout; a final unterminated record carries exact bytes.</summary>
    private void WriteStdoutRecord(string record, bool terminated)
    {
        if (_term == '\n')
        {
            // A CR (and a named file's mark) the script did not see: a reader of sed's output does not see it either.
            int beside = _hideCr ? BashRuntime.TakeBeside(ref record, first: !_pipelineMode || _sawMark, terminated) : 0;
            WriteObject(BashRuntime.WithBeside(BashRuntime.BytesRecord(terminated ? record + "\n" : record), beside));
        }
        else
        {
            // -z: the record terminator is NUL; a NoTrailingNewline record carries exact bytes.
            WriteObject(BashRuntime.NewBashObject(
                terminated ? record + _term : record, "PsBash.TextOutput", noTrailingNewline: true));
        }
    }

    /// <summary>The script does not see the CR of a CRLF, and each line is written with the end it had (<see cref="SedLineEnds"/>).</summary>
    private bool _hideCr = true;

    /// <summary>The pipeline brought the first line of a named file with a byte-order mark.</summary>
    private bool _sawMark;

    // ---- pipeline mode: records stream through the engine as they arrive -------------------------------

    private void StartPipeline(SedArgs plan, List<SedCommand> commands, bool suppressDefault)
    {
        _pipelineMode = true;
        _term = plan.NullData ? '\0' : '\n';
        _lines.Terminator = _term;
        _sink = new RecordSink(WriteStdoutRecord);
        _debugSink = _sink;
        _engine = new SedEngine(commands, suppressDefault, _sink.Add, _rt, _hideCr);
    }

    // Records become LINES first: a piece without its newline (`printf a`) waits for the rest (LineAssembler).
    private readonly LineAssembler _lines = new();

    protected override void ProcessRecord()
    {
        if (_stoppedEarly) return;
        try
        {
            if (_lines.Feed(InputObject) is { } record) { InputObject = record; ProcessInputRecord(); }
        }
        catch (Exception ex) when (RegexTimeout.Is(ex)) { RegexTimedOut(); }
        catch (SessionDirectory.FolderGoneException ex) { Refused(ex); }
    }

    // sed stops there: its status and its one message are given.
    private bool _stoppedEarly;
    private int _stoppedStatus;

    // A match ran out of its time budget: GNU sed's runtime-error status (4).
    private void RegexTimedOut()
    {
        _stoppedEarly = true;
        RegexTimeout.Report(this, "sed", _stoppedStatus = 4);
    }

    // `e` has no folder to run its command in. Without the command's output what sed would write is not what was asked for.
    private void Refused(SessionDirectory.FolderGoneException ex)
    {
        _stoppedEarly = true;
        _debugSink?.Complete();   // the lines before this one were already sed's output
        FileSystemHelpers.WriteBashError(this, "sed: " + ex.Message);
        FileSystemHelpers.SetLastExitCode(this, _stoppedStatus = SessionDirectory.FolderGoneException.Status);
    }

    private void ProcessInputRecord()
    {
        if (InputObject == null) return;
        if (_bufferStdin)
        {
            // A `-` operand among file operands (rare): the pipeline is one unit among several, so it is
            // buffered until its turn. A lone `-` / no operand streams below.
            (_stdinBuffer ??= new List<PSObject>()).Add(InputObject);
            return;
        }
        if (!_pipelineMode) return;
        if (_pDone)
        {
            if (!PsBashProxy) UpstreamStop.Throw(this);
            return;
        }

        if (_term == '\n')
        {
            var parts = BashRuntime.SplitRecordExact(InputObject, out bool unterminated);
            if (parts.Length == 0) return; // `printf ''`: no bytes, so no line
            _sawRecord = true;
            // `cat f | sed`: the first line of a file with a byte-order mark, as if sed had read the file.
            int beside = BashRuntime.Beside(InputObject);
            bool marked = (beside & StdoutRecord.Mark) != 0;
            if (marked) { parts[0] = "\uFEFF" + parts[0]; _sawMark = true; }
            if ((beside & StdoutRecord.Cr) != 0) parts[^1] += "\r";
            for (int i = 0; i < parts.Length; i++)
            {
                // Only the unterminated tail of the input is a line without its newline.
                _engine!.Feed(parts[i], terminated: !(unterminated && i == parts.Length - 1), fileStart: marked && i == 0);
                if (_engine.Done) break;
            }
        }
        else
        {
            _sawRecord = true;
            FeedNulText(BashRuntime.RecordBytes(InputObject));
        }

        if (_engine!.Done)
        {
            _pDone = true;
            FinishPipeline();
            if (!PsBashProxy) UpstreamStop.Throw(this);
        }
    }

    /// <summary>-z: the byte stream is cut into NUL-terminated records; only the partial tail is retained.</summary>
    private void FeedNulText(string chunk)
    {
        if (chunk.IndexOf('\0') < 0) { _nulTail.Append(chunk); return; }
        string all = _nulTail.Length == 0 ? chunk : _nulTail.Append(chunk).ToString();
        _nulTail.Clear();
        int start = 0;
        while (true)
        {
            int z = all.IndexOf('\0', start);
            if (z < 0) break;
            _engine!.Feed(all.Substring(start, z - start));
            start = z + 1;
            if (_engine.Done) return;
        }
        _nulTail.Append(all, start, all.Length - start);
    }

    protected override void EndProcessing()
    {
        try
        {
            if (!_stoppedEarly)
            {
                if (_lines.Flush() is { } last) { InputObject = last; ProcessInputRecord(); }
                if (_pipelineMode) FinishPipeline();
                else _fileRun?.Invoke();
            }
            // Again: the stage before (`echo x | sed ...`) set its own status after the record sed stopped at.
            else FileSystemHelpers.SetLastExitCode(this, _stoppedStatus);
        }
        catch (Exception ex) when (RegexTimeout.Is(ex)) { RegexTimedOut(); }
        catch (SessionDirectory.FolderGoneException ex) { Refused(ex); }
        finally { _files?.Close(); }
    }

    private void FinishPipeline()
    {
        if (_pFinished) return;
        _pFinished = true;
        FinishPipelineCore();
        // The pipeline's status is sed's own. The 0 set in BeginProcessing ran before any upstream stage did, so a
        // stage that failed afterwards (`printf %d x 2>&1 | sed …`) would otherwise leak its status through.
        FileSystemHelpers.SetLastExitCode(this, _rt?.ExitCode ?? 0);
    }

    private void FinishPipelineCore()
    {
        if (!_sawRecord)
        {
            // No input at all: the cycle machinery never ran, but a script can still have files to flush.
            _engine?.Finish();
            _sink?.Complete();
            return;
        }

        // -z: a tail after the last NUL is a record without its terminator.
        if (_term == '\0' && !_engine!.Done && _nulTail.Length > 0)
        {
            _engine.Feed(_nulTail.ToString(), terminated: false);
            _nulTail.Clear();
        }
        _engine!.Finish();
        _sink!.Complete();
    }

    // ---- file operands ----------------------------------------------------------------------------------

    /// <summary>The records of a text: split on <paramref name="term"/>, the terminator after the last record
    /// removed (and remembered), an empty text having no records at all. Used for the buffered `-` operand.</summary>
    private static List<string> SplitRecords(string text, char term, out bool trailingTerminator)
    {
        trailingTerminator = true;
        if (text.Length == 0) return new List<string>();
        trailingTerminator = text[^1] == term;
        if (trailingTerminator) text = text.Substring(0, text.Length - 1);
        return new List<string>(text.Split(term));
    }

    /// <summary>
    /// Lazily stream a file's records, split on <paramref name="term"/>, with their CR and byte-order mark (the engine
    /// decides what the script sees of them); a UTF-16 file is decoded. Opens the file eagerly so an unreadable operand throws at the call, not mid-stream.
    /// </summary>
    private static IEnumerable<BashFileSystem.TextLine> OpenRecords(string path, char term)
    {
        if (term == '\n') return BashFileSystem.ReadTextLines(path, keepCr: true, keepMark: true);
        return NulRecords(BashFileSystem.OpenRead(path));
    }

    private static IEnumerable<BashFileSystem.TextLine> NulRecords(Stream fs)
    {
        using (fs)
        using (var reader = BashFileSystem.OpenDocumentReader(fs))
        {
            var sb = new StringBuilder(256);
            var buf = new char[16384];
            int read;
            while ((read = reader.Read(buf, 0, buf.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    char c = buf[i];
                    if (c == '\0')
                    {
                        yield return new BashFileSystem.TextLine(sb.ToString(), HasTrailingNewline: true);
                        sb.Clear();
                        continue;
                    }
                    sb.Append(c);
                }
            }
            if (sb.Length > 0) yield return new BashFileSystem.TextLine(sb.ToString(), HasTrailingNewline: false);
        }
    }

    private static IEnumerable<BashFileSystem.TextLine> BufferedRecords(string text, char term)
    {
        var records = SplitRecords(text, term, out bool trailing);
        for (int i = 0; i < records.Count; i++)
            yield return new BashFileSystem.TextLine(records[i], i < records.Count - 1 || trailing);
    }

    /// <summary>
    /// File operands. GNU treats the files as ONE continuous stream (line numbers and <c>$</c> span
    /// them; a missing final newline is supplied between files) unless <c>-s</c> / <c>-i</c> makes each
    /// file its own. A <c>-</c> operand is the pipeline input. An unreadable operand is reported and
    /// skipped and the status becomes 2 once everything else ran. Files are read through a streaming reader
    /// (no whole-file read, so no size cap), and <c>-i</c> streams into a temp file that replaces the original.
    /// </summary>
    private void RunFiles(SedArgs plan, List<string> operands, List<SedCommand> commands, bool suppressDefault)
    {
        _term = plan.NullData ? '\0' : '\n';
        _lines.Terminator = _term;
        char term = _term;
        bool separate = plan.Separate || plan.InPlace;
        bool readError = false;

        // One continuous stream: a single engine/sink for all units.
        RecordSink? oneSink = null;
        SedEngine? oneEngine = null;
        bool any = false;
        bool quitAll = false;
        bool directory = false; // GNU gives up at a directory: no file after it is read, and the status is 4

        // Feed one unit's records. A file's last line without a newline is fed as such even mid-stream: GNU writes
        // it without one, and the next write supplies it (so `sed p f f` still has every newline, `sed -n 2p f f`
        // of a two-line `f` with no final newline does not).
        // Only READING the file is a "can't read" error. The engine runs outside the catch: a failure there is not
        // the file's (a bad regex once surfaced here as `can't read f: Invalid pattern`, printed twice).
        void Pump(IEnumerable<BashFileSystem.TextLine> lines, SedEngine engine, string? path)
        {
            using var en = lines.GetEnumerator();
            for (bool first = path is not null; ; first = false)
            {
                if (!TryReadNext(en, path, out var line)) return;
                engine.Feed(line.Text, line.HasTrailingNewline, fileStart: first);
                if (engine.Done) return;
            }
        }

        bool TryReadNext(IEnumerator<BashFileSystem.TextLine> en, string? path, out BashFileSystem.TextLine line)
        {
            line = default!;
            try
            {
                if (!en.MoveNext()) return false;
                line = en.Current;
                return true;
            }
            catch (Exception ex)
            {
                if (FileSystemHelpers.IsPipelineStop(ex)) throw;
                EmitError(ReadError(path, ex));
                readError = true;
                if (ex is BashFileSystem.IsDirectoryException) directory = quitAll = true;
                return false;
            }
        }

        foreach (var operand in operands)
        {
            if (quitAll) break;

            var sources = new List<(string? Path, Func<IEnumerable<BashFileSystem.TextLine>> Open)>();
            if (operand == "-")
            {
                if (plan.InPlace)
                {
                    EmitError("sed: couldn't edit -: not a regular file");
                    FileSystemHelpers.SetLastExitCode(this, 4);
                    return;
                }
                string text = BashRuntime.RecordStreamText((_stdinBuffer ?? new List<PSObject>()).Cast<object>());
                sources.Add((null, () => BufferedRecords(text, term)));
            }
            else
            {
                foreach (var filePath in FileSystemHelpers.ResolveOperandPaths(this, operand))
                {
                    string p = filePath;
                    sources.Add((p, () => OpenRecords(p, term)));
                }
            }

            foreach (var (path, open) in sources)
            {
                if (quitAll) break;
                IEnumerable<BashFileSystem.TextLine> lines;
                try
                {
                    lines = open();
                }
                catch (Exception ex)
                {
                    if (FileSystemHelpers.IsPipelineStop(ex)) throw;
                    // GNU: sed: can't read x: No such file or directory
                    EmitError(ReadError(path, ex));
                    readError = true;
                    if (ex is BashFileSystem.IsDirectoryException) directory = quitAll = true;
                    continue;
                }

                any = true;
                if (_rt != null) _rt.FileName = operand == "-" ? "-" : (sources.Count == 1 ? operand : path!);
                if (!separate)
                {
                    oneSink ??= new RecordSink(WriteStdoutRecord);
                    _debugSink = oneSink;
                    oneEngine ??= new SedEngine(commands, suppressDefault, oneSink.Add, _rt, _hideCr);
                    Pump(lines, oneEngine, path);
                    if (oneEngine.Done) quitAll = true;
                    continue;
                }

                // Files on their own (-s, -i) share no hold space: GNU 4.9 starts each with an empty one.
                if (_rt != null) { _rt.Hold = string.Empty; _rt.HoldTerminated = true; }
                if (plan.InPlace && path != null)
                {
                    _debugSink = null;
                    if (!EditInPlace(path, lines, term, commands, suppressDefault, plan, ref readError)) return;
                    continue;
                }

                var sink = new RecordSink(WriteStdoutRecord);
                _debugSink = sink;
                var engine = new SedEngine(commands, suppressDefault, sink.Add, _rt, _hideCr);
                Pump(lines, engine, path);
                engine.Finish();
                sink.Complete();
                if (engine.Quit) quitAll = true;   // q/Q under -s ends the whole run, as GNU
            }
        }

        if (!separate && any && oneEngine != null)
        {
            oneEngine.Finish();
            oneSink!.Complete();
        }

        if (directory) FileSystemHelpers.SetLastExitCode(this, 4);
        else if (_rt is { ExitCode: not 0 }) FileSystemHelpers.SetLastExitCode(this, _rt.ExitCode);
        else if (readError) FileSystemHelpers.SetLastExitCode(this, 2);
    }

    /// <summary>
    /// <c>-i</c>: stream the edited records into a temp file beside the original and replace it (GNU's own
    /// strategy), keeping the original's mode. A symlink is REPLACED by the edited regular file unless <c>--follow-symlinks</c> asks to edit its target (GNU). False aborts the run
    /// (the write failed, reported GNU-style). The backup is made last, just before the original is replaced (GNU): an edit
    /// that stops leaves none, and no earlier backup is lost to it.
    /// </summary>
    private bool EditInPlace(string path, IEnumerable<BashFileSystem.TextLine> lines, char term,
        List<SedCommand> commands, bool suppressDefault, SedArgs plan, ref bool readError)
    {
        string target = path;
        try
        {
            if (plan.FollowSymlinks && File.ResolveLinkTarget(path, returnFinalTarget: true) is { } link) target = link.FullName;
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex)) { target = path; }

        string dir = Path.GetDirectoryName(target) is { Length: > 0 } d ? d : ".";
        string tmp = Path.Combine(dir, "sed" + Guid.NewGuid().ToString("N").Substring(0, 8));
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
            using (var writer = new StreamWriter(fs, RawBytes.Encoding, 65536))
            {
                var sink = new RecordSink((record, terminated) =>
                {
                    writer.Write(record);
                    if (terminated) writer.Write(term);
                });
                var engine = new SedEngine(commands, suppressDefault, sink.Add, _rt, _hideCr);
                using (var en = lines.GetEnumerator())
                {
                    for (bool first = true; ; first = false)
                    {
                        // Only reading the file is a "can't read" error; the engine runs outside the catch.
                        BashFileSystem.TextLine line;
                        try
                        {
                            if (!en.MoveNext()) break;
                            line = en.Current;
                        }
                        catch (Exception ex)
                        {
                            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
                            EmitError($"sed: can't read {BashPath.ToShell(path)}: {FileSystemHelpers.ReadErrorMessage(ex)}");
                            readError = true;
                            writer.Dispose();
                            File.Delete(tmp);
                            return true;
                        }
                        engine.Feed(line.Text, line.HasTrailingNewline, fileStart: first);
                        if (engine.Done) break;
                    }
                }
                engine.Finish();
                sink.Complete();
            }

            if (plan.Suffix != null && !BackUp(path, plan.Suffix)) { TryDelete(tmp); readError = true; return true; }
            CopyFileMode(target, tmp);
            File.Move(tmp, target, overwrite: true);
            WorkspaceCache.NotifyWrite(target);
            return true;
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex) || RegexTimeout.Is(ex) || ex is SessionDirectory.FolderGoneException) { TryDelete(tmp); throw; }
            TryDelete(tmp);
            EmitError($"sed: {BashPath.ToShell(target)}: {ex.Message}");
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* best effort */ }
    }

    /// <summary>The replacement keeps the original's permissions (Unix mode bits / Windows attributes).</summary>
    private static void CopyFileMode(string from, string to)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                File.SetAttributes(to, File.GetAttributes(from) & ~FileAttributes.ReadOnly);
            else
                File.SetUnixFileMode(to, File.GetUnixFileMode(from));
        }
        catch { /* best effort */ }
    }

    /// <summary>
    /// GNU <c>-i SUFFIX</c> backup: the copy is <c>NAME+SUFFIX</c>, or, when SUFFIX contains
    /// <c>*</c>, SUFFIX with every <c>*</c> replaced by the file's base name; a result containing
    /// a directory part is relative to the edited file's directory.
    /// </summary>
    private bool BackUp(string path, string suffix)
    {
        try
        {
            string baseName = Path.GetFileName(path);
            string name = suffix.Contains('*') ? suffix.Replace("*", baseName) : baseName + suffix;
            string dir = Path.GetDirectoryName(path) ?? "";
            string target = Path.IsPathRooted(name) ? name : Path.Combine(dir, name);
            File.Copy(path, target, overwrite: true);
            WorkspaceCache.NotifyWrite(target, createdOrDeleted: true);
            return true;
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            EmitError($"sed: cannot rename {BashPath.ToShell(path)}: {ex.Message}");
            return false;
        }
    }

    // A directory opens and only its read fails.
    private static string ReadError(string? path, Exception ex) =>
        (ex is BashFileSystem.IsDirectoryException ? "sed: read error on " : "sed: can't read ")
        + BashPath.ToShell(path ?? "-") + ": " + FileSystemHelpers.ReadErrorMessage(ex);

    private void EmitError(string message)
    {
        FileSystemHelpers.WriteBashError(this, message);
    }

    private string? ResolveExistingPath(string path)
    {
        try
        {
            string resolved = FileSystemHelpers.ProviderPath(this, path);
            return File.Exists(resolved) ? resolved : null;
        }
        catch
        {
            return null;
        }
    }
}
