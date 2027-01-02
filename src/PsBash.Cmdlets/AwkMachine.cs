using System.Globalization;
using PsBash.Core;
using System.Text;
using System.Text.RegularExpressions;

namespace PsBash.Cmdlets;

/// <summary>
/// Executes a parsed <see cref="AwkProgram"/> against a record stream. Owns the
/// variable / array / field state, the special variables (NR, NF, FNR, FS, OFS,
/// ORS, SUBSEP, RSTART, RLENGTH, CONVFMT, OFMT, FILENAME), the builtin-function
/// library, and the output buffer (line-oriented, matching ps-bash's
/// BashObject-per-line model). The driving cmdlet feeds records via
/// <see cref="StartFile"/> / <see cref="ProcessRecord"/> and bookends with
/// <see cref="RunBegin"/> / <see cref="RunEnd"/> / <see cref="Flush"/>.
/// </summary>
internal sealed partial class AwkMachine
{
    private readonly AwkProgram _prog;
    private readonly AwkStdout _stdout;

    private readonly Dictionary<string, AwkValue> _vars = new();
    private readonly Dictionary<string, Dictionary<string, AwkValue>> _arrays = new();
    private readonly List<string> _fields = new() { "" }; // [0] = $0
    private int _nf;
    private double _nr, _fnr, _rstart, _rlength;
    private Random _rand = new(0);
    private double _prevSeed;
    // Per-machine (per awk invocation): caches compiled regexes across the
    // record loop without sharing mutable state between concurrently-pooled
    // host runspaces. Discarded with the machine after the run.
    private readonly Dictionary<string, Regex> _regexCache = new();

    // ── getline plumbing (wired by the cmdlet; all optional so the machine stays unit-testable) ──
    private readonly Dictionary<string, IAwkLineStream> _fileStreams = new();
    private readonly Dictionary<string, IAwkLineStream> _cmdStreams = new();

    /// <summary>Main input for plain <c>getline [var]</c>; null when the run is push-driven (no such getline in the program).</summary>
    public AwkMainInput? MainInput { get; set; }

    /// <summary>What <c>getline &lt; "-"</c> / <c>"/dev/stdin"</c> reads. In stdin mode this is <see cref="MainInput"/> itself.</summary>
    public IAwkRecordSource? StdinInput { get; set; }

    /// <summary>Maps a getline file name to a path (relative names resolve against the PowerShell location).</summary>
    public Func<string, string> ResolvePath { get; set; } = static p => p;

    /// <summary>Runs shell command lines for <c>cmd | getline</c> and <c>system()</c>.</summary>
    public AwkShell? Shell { get; set; }

    /// <summary>
    /// Where <c>"/dev/stderr"</c> and the stderr of <c>print | cmd</c>, <c>cmd | getline</c> and <c>system()</c> go.
    /// The cmdlet sets the error stream so <c>2&gt; f</c> / <c>2&gt;&amp;1</c> see it; called on the cmdlet thread only.
    /// </summary>
    public Action<string> WriteStderr { get; set; } = static s => Console.Error.Write(s);

    public bool Exited { get; private set; }
    public int ExitCode { get; private set; }

    /// <summary>
    /// gawk's <c>--sandbox</c> / <c>-S</c>: <c>system()</c> and every redirection (<c>&gt;</c>, <c>&gt;&gt;</c>,
    /// <c>| cmd</c>, <c>getline &lt; f</c>, <c>cmd | getline</c>; also to/from <c>/dev/stdout</c>, <c>-</c>) stop the
    /// program with gawk's fatal error, exit 2, WHEN THEY RUN — a sandboxed program that never reaches them runs
    /// normally (gawk 5.2.1). A file the program itself put in ARGV is refused too (<see cref="Operand"/>).
    /// </summary>
    public bool Sandbox { get; set; }

    private const string SandboxRedirection = "fatal: redirection not allowed in sandbox mode";

    public AwkMachine(AwkProgram program, Action<string> emitLine)
    {
        _prog = program;
        _stdout = new AwkStdout(emitLine);
        _vars["FS"] = AwkValue.Str(" ");
        _vars["OFS"] = AwkValue.Str(" ");
        _vars["ORS"] = AwkValue.Str("\n");
        _vars["RS"] = AwkValue.Str("\n");
        _vars["SUBSEP"] = AwkValue.Str("\x1c");
        _vars["CONVFMT"] = AwkValue.Str("%.6g");
        _vars["OFMT"] = AwkValue.Str("%.6g");
        _vars["FILENAME"] = AwkValue.Str("");
        _vars["RSTART"] = AwkValue.Number(0);
        _vars["RLENGTH"] = AwkValue.Number(-1);
    }

    // ── public driver API ────────────────────────────────────────────────────

    /// <summary><c>ARGV</c> and <c>ARGC</c> as the program starts: awk's name, then the operands after the program text.</summary>
    public void SetOperands(IReadOnlyList<string> operands)
    {
        var argv = new Dictionary<string, AwkValue> { ["0"] = AwkValue.Str("awk") };
        for (int i = 0; i < operands.Count; i++)
            argv[(i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)] = AwkValue.StrNum(operands[i]);
        _arrays["ARGV"] = argv;
        _vars["ARGC"] = AwkValue.Number(operands.Count + 1);
        _givenOperands = new HashSet<string>(operands, StringComparer.Ordinal);
    }

    private HashSet<string> _givenOperands = new();

    /// <summary>
    /// <c>ARGV[<paramref name="index"/>]</c> as it is now: "" when it is empty or deleted, null from <c>ARGC</c> on.
    /// Under <c>--sandbox</c> a name the program put there itself is refused, as gawk does.
    /// </summary>
    public string? Operand(int index)
    {
        if (index >= _vars["ARGC"].ToNumber()) return null;
        if (!_arrays["ARGV"].TryGetValue(index.ToString(System.Globalization.CultureInfo.InvariantCulture), out var v)) return "";
        string name = v.ToStr(Convfmt);
        if (Sandbox && name.Length > 0 && !_givenOperands.Contains(name))
            throw new AwkInterpreter.AwkRuntimeException("fatal: cannot add a new file (" + name + ") to ARGV in sandbox mode");
        return name;
    }

    /// <summary>Performs a <c>var=value</c> operand (a name, <c>=</c>, a value with escapes); false when it is a file name.</summary>
    public bool TryAssignOperand(string operand)
    {
        if (!IsAssignment(operand)) return false;
        int eq = operand.IndexOf('=');
        string name = operand.Substring(0, eq);
        if (_prog.Functions.ContainsKey(name))
            throw new AwkInterpreter.AwkRuntimeException($"fatal: cannot use function `{name}' as variable name");
        SetVar(name, AwkValue.StrNum(InvokeBashAwkCommand.ProcessEscapes(operand.Substring(eq + 1))));
        return true;
    }

    /// <summary>True for an operand that is <c>var=value</c>, not a file name.</summary>
    public static bool IsAssignment(string operand)
    {
        int eq = operand.IndexOf('=');
        if (eq <= 0 || char.IsAsciiDigit(operand[0])) return false;
        for (int i = 0; i < eq; i++)
            if (operand[i] != '_' && !char.IsAsciiLetterOrDigit(operand[i])) return false;
        return true;
    }

    private string? _rsText;
    private AwkRs _rs = AwkRs.Newline;

    /// <summary>The record separator now in force (the value of <c>RS</c>).</summary>
    public AwkRs RecordSeparator
    {
        get
        {
            string text = _vars["RS"].ToStr(Convfmt);
            if (text == _rsText) return _rs;
            _rsText = text;
            // An input line has lost the CR of its CRLF ending (docs/specs/runtime-functions.md), so RS="\r\n" is a newline.
            return _rs = text.Replace("\r\n", "\n") switch
            {
                "\n" => AwkRs.Newline,
                "" => new AwkRs(AwkRsKind.Paragraph),
                { Length: 1 } => new AwkRs(AwkRsKind.Char, text[0]),
                var regex => new AwkRs(AwkRsKind.Regex, Regex: GetRegex(regex)),
            };
        }
    }

    /// <summary>The next record of the main input, or null at its end.</summary>
    public string? NextRecord() => MainInput!.Next(RecordSeparator, out _rt);

    private string _rt = "";

    /// <summary>The program asked for <c>nextfile</c>: the driver that pushes stdin records drops the rest of them.</summary>
    public bool SkipsInput { get; private set; }

    private void SkipFile()
    {
        if (MainInput is not null) MainInput.SkipFile();
        else SkipsInput = true;
    }

    public void SetVarInitial(string name, AwkValue value) => SetVar(name, value);

    public void SetFieldSeparator(string fs) => _vars["FS"] = AwkValue.Str(fs);

    public void StartFile(string filename)
    {
        _vars["FILENAME"] = AwkValue.Str(filename);
        _fnr = 0;
    }

    public void RunBegin()
    {
        foreach (var rule in _prog.Begin)
        {
            try { ExecStmt(rule.Action!); }
            catch (ExitSignal) { Exited = true; return; }
        }
    }

    /// <param name="record">The record.</param>
    /// <param name="separator">The separator after it, when the driver cut it (stdin as it arrives).</param>
    public void ProcessRecord(string record, string separator)
    {
        _rt = separator;
        ProcessRecord(record);
    }

    public void ProcessRecord(string record)
    {
        _nr++;
        _fnr++;
        SetRecord(record);
        foreach (var rule in _prog.Main)
        {
            bool match;
            switch (rule.Kind)
            {
                case RuleKind.Always: match = true; break;
                case RuleKind.Regex: match = Eval(rule.Pattern!).ToBool(); break;
                case RuleKind.Range: match = MatchRange(rule); break;
                default: match = Eval(rule.Pattern!).ToBool(); break;
            }
            if (!match) continue;
            try
            {
                if (rule.Action == null) Output(GetField(0).ToStr(Ofmt) + Ors);
                else ExecStmt(rule.Action);
            }
            catch (NextSignal) { return; }
            catch (NextFileSignal) { SkipFile(); return; }
            catch (ExitSignal) { Exited = true; return; }
        }
    }

    // Open `start, end` ranges. Kept here, not on the rule, so a program reused across runs starts closed.
    private HashSet<AwkRule>? _openRanges;

    // POSIX: a range matches from a record matching start through the next record matching end, inclusive;
    // the end pattern is tested on the start record too, so `/x/,/x/` matches single records.
    private bool MatchRange(AwkRule rule)
    {
        _openRanges ??= new HashSet<AwkRule>();
        if (!_openRanges.Contains(rule))
        {
            if (!Eval(rule.Pattern!).ToBool()) return false;
            _openRanges.Add(rule);
        }
        if (Eval(rule.EndPattern!).ToBool()) _openRanges.Remove(rule);
        return true;
    }

    public void RunEnd()
    {
        foreach (var rule in _prog.End)
        {
            try { ExecStmt(rule.Action!); }
            catch (ExitSignal) { Exited = true; return; }
            catch (NextSignal) { /* next in END is a no-op */ }
            catch (NextFileSignal) { }
        }
    }

    /// <summary>
    /// End of program (gawk's close_io): close every output redirection — most recently opened first, so
    /// an output pipe's command runs and emits its output — then release the held stdout lines, then
    /// close the getline files and commands. Idempotent. A faulting close (a command that cannot be
    /// started) still lets every later stream close before the first fault is rethrown.
    /// </summary>
    public void CloseAll()
    {
        Exception? fault = null;
        for (int i = _outputOrder.Count - 1; i >= 0; i--)
        {
            string name = _outputOrder[i];
            if (!_outputs.Remove(name, out var sink)) continue;
            try { sink.CloseAtExit(); }
            catch (AwkInterpreter.AwkRuntimeException ex) { fault ??= ex; }
        }
        _outputOrder.Clear();
        _stdout.FlushHeld();

        foreach (var s in _fileStreams.Values) s.Close();
        foreach (var s in _cmdStreams.Values) s.Close();
        _fileStreams.Clear();
        _cmdStreams.Clear();
        if (fault is not null) throw fault;
    }

    /// <summary>Host stop: release every output stream without running its command and delete temp data.</summary>
    public void AbortOutputs()
    {
        foreach (var sink in _outputs.Values.ToArray())
        {
            try { sink.Abort(); } catch { /* best effort */ }
        }
        _outputs.Clear();
        _outputOrder.Clear();
    }

    /// <summary>The unterminated last output line, if any (printf without a final newline).</summary>
    public void Flush() => _stdout.FlushPartial();

    // ── output ───────────────────────────────────────────────────────────────

    private void Output(string s) => _stdout.Write(s);

    private readonly Dictionary<string, AwkOutSink> _outputs = new();
    private readonly List<string> _outputOrder = new(); // open order; CloseAll walks it backwards

    /// <summary>
    /// The open output stream called <paramref name="name"/>, opening it on first use: <c>&gt;</c> truncates
    /// and <c>&gt;&gt;</c> appends, but only when the name is opened — a name that is already open keeps
    /// its stream whichever operator names it, until close(). Special names: <c>-</c> and the device names
    /// (<see cref="DevicePath"/>): stdout and stderr are awk's own, the null device discards, and any other device
    /// is resolved by <see cref="RedirectFileWriter"/> (never a file).
    /// </summary>
    private AwkOutSink GetOutput(string name, RedirKind kind)
    {
        if (Sandbox) throw new AwkInterpreter.AwkRuntimeException(SandboxRedirection);
        if (_outputs.TryGetValue(name, out var open)) return open;
        if (name.Length == 0)
        {
            string op = kind switch { RedirKind.Append => ">>", RedirKind.Pipe => "|", _ => ">" };
            throw new AwkInterpreter.AwkRuntimeException($"fatal: expression for `{op}' redirection has null string value");
        }

        AwkOutSink sink;
        if (kind == RedirKind.Pipe)
        {
            FlushAllOutputs(); // gawk flushes everything before it starts a command
            sink = new AwkPipeSink(name, Shell, _stdout, WriteStderr);
        }
        else if (name == "-" || DevicePath.Classify(name) == DeviceKind.Stdout) sink = new AwkStdoutSink(_stdout);
        else if (DevicePath.Classify(name) == DeviceKind.Stderr) sink = new AwkStderrSink(WriteStderr);
        else if (DevicePath.IsNull(name)) sink = new AwkNullSink();
        else sink = AwkFileSink.Open(name, ResolvePath(name), append: kind == RedirKind.Append);

        _outputs[name] = sink;
        _outputOrder.Add(name);
        return sink;
    }

    /// <summary>gawk's flush_io: held stdout, every output file and every pipe's pending data.</summary>
    private void FlushAllOutputs()
    {
        _stdout.FlushHeld();
        foreach (var s in _outputs.Values) s.Flush();
    }

    /// <summary>Send <paramref name="text"/> where a print/printf says: stdout, or the named file / pipe.</summary>
    private void WriteOutput(OutputStmt stmt, string text)
    {
        if (stmt.Redir == RedirKind.None) { Output(text); return; }
        string name = Eval(stmt.Target!).ToStr(Convfmt);
        GetOutput(name, stmt.Redir).Write(text);
    }

    // ── fields ─────────────────────────────────────────────────────────────

    private string Ofs => _vars["OFS"].ToStr(Convfmt);
    private string Ors => _vars["ORS"].ToStr(Convfmt);
    private string Ofmt => _vars["OFMT"].ToStr("%.6g");
    private string Convfmt => _vars.TryGetValue("CONVFMT", out var v) ? v.ToStr("%.6g") : "%.6g";
    private string Subsep => _vars["SUBSEP"].ToStr(Convfmt);

    private void SetRecord(string record)
    {
        _fields.Clear();
        _fields.Add(record);
        // RS="": a newline ends a field too, unless FS is a regular expression (gawk).
        string fs = _vars["FS"].ToStr(Convfmt);
        var parts = SplitWithFS(record, fs, false, newlineSplits: fs.Length == 1 && RecordSeparator.Kind == AwkRsKind.Paragraph);
        _fields.AddRange(parts);
        _nf = parts.Count;
    }

    private AwkValue GetField(int i)
    {
        if (i == 0) return AwkValue.StrNum(_fields[0]);
        if (i < 0) return AwkValue.Str("");
        if (i <= _nf) return AwkValue.StrNum(_fields[i]);
        return AwkValue.Uninitialized;
    }

    // Ceiling on how many fields a single record may hold. A field index comes
    // from `(int)Eval(...).ToNumber()`, so an expression like `$(1e30) = "x"` or
    // `NF = 1e30` would otherwise saturate the cast to int.MaxValue and try to
    // append ~2.1 billion empty strings — instant OOM that wedges the host. Real
    // awk would also exhaust memory here; we fail with a bounded awk error.
    private const int MaxFields = 10_000_000;

    private void SetField(int i, string value)
    {
        if (i == 0) { SetRecord(value); return; }
        if (i < 0) return;
        if (i > MaxFields)
            throw new AwkInterpreter.AwkRuntimeException($"field index {i} exceeds the maximum of {MaxFields}");
        if (i > _nf)
        {
            while (_fields.Count <= i) _fields.Add("");
            _nf = i;
        }
        _fields[i] = value;
        RebuildRecord();
    }

    private void SetNF(int newNf)
    {
        if (newNf < 0) newNf = 0;
        if (newNf > MaxFields)
            throw new AwkInterpreter.AwkRuntimeException($"NF value {newNf} exceeds the maximum of {MaxFields}");
        if (newNf < _nf)
        {
            _fields.RemoveRange(newNf + 1, _fields.Count - (newNf + 1));
        }
        else
        {
            while (_fields.Count <= newNf) _fields.Add("");
        }
        _nf = newNf;
        RebuildRecord();
    }

    private void RebuildRecord()
    {
        var sb = new StringBuilder();
        string ofs = Ofs;
        for (int i = 1; i <= _nf; i++)
        {
            if (i > 1) sb.Append(ofs);
            sb.Append(_fields[i]);
        }
        _fields[0] = sb.ToString();
    }

    private List<string> SplitWithFS(string s, string fs, bool fsIsRegexLiteral, bool newlineSplits = false)
    {
        if (s.Length == 0) return new List<string>();
        // An empty separator — whether the literal regex // or the empty string —
        // splits into individual characters in gawk. .NET's Regex.Split("") instead
        // matches at every boundary including the ends, yielding spurious leading
        // and trailing empty fields (split("ab",a,//) → ["","a","b",""], n=4 vs
        // gawk's 2). Route both empty forms to the character split.
        if (fs.Length == 0)
        {
            var chars = new List<string>(s.Length);
            foreach (char c in s) chars.Add(c.ToString());
            return chars;
        }
        if (fsIsRegexLiteral)
            return SplitAt(GetRegex(fs), s);
        if (fs == " ")
            return SplitWhitespace(s);
        // RS="": a newline separates fields too, whatever FS is (POSIX).
        if (newlineSplits && fs != "\n")
            return fs.Length == 1 ? new List<string>(s.Split(fs[0], '\n')) : SplitAt(GetRegex("(" + fs + ")|\n"), s);
        if (fs.Length == 1)
            return new List<string>(s.Split(fs[0]));
        return SplitAt(GetRegex(fs), s);
    }

    /// <summary>
    /// The text between the matches of <paramref name="separator"/>. Not <see cref="Regex.Split(string)"/>: that puts the
    /// text of a group among the fields (<c>-F'(a|b)'</c>), and splits at an empty match, which awk does not.
    /// </summary>
    private static List<string> SplitAt(Regex separator, string s)
    {
        var parts = new List<string>();
        int from = 0;
        for (var m = separator.Match(s); m.Success; m = m.NextMatch())
        {
            if (m.Length == 0) continue;
            parts.Add(s.Substring(from, m.Index - from));
            from = m.Index + m.Length;
        }
        parts.Add(s.Substring(from));
        return parts;
    }

    /// <summary>
    /// Default field split (FS == " "): split on runs of spaces/tabs/newlines,
    /// ignoring leading/trailing whitespace. A manual scan on the per-record hot
    /// path — avoids a <see cref="Regex"/> match and the trimmed-string + array
    /// allocations the regex route required.
    /// </summary>
    private static List<string> SplitWhitespace(string s)
    {
        var result = new List<string>();
        int i = 0, n = s.Length;
        while (i < n)
        {
            while (i < n && (s[i] == ' ' || s[i] == '\t' || s[i] == '\n')) i++;
            if (i >= n) break;
            int start = i;
            while (i < n && s[i] != ' ' && s[i] != '\t' && s[i] != '\n') i++;
            result.Add(s.Substring(start, i - start));
        }
        return result;
    }

    // ── variables / arrays ───────────────────────────────────────────────────

    private AwkValue GetVar(string name)
    {
        if (_frame is not null && _frame.Locals.TryGetValue(name, out var cell))
        {
            if (cell.Array is not null) throw ArrayAsScalar(name);
            return cell.HasScalar ? cell.Scalar : AwkValue.Uninitialized;
        }
        if (_arrays.Count > 0 && _arrays.ContainsKey(name)) throw ArrayAsScalar(name);
        return name switch
        {
            "RT" => AwkValue.Str(_rt),
            "NF" => AwkValue.Number(_nf),
            "NR" => AwkValue.Number(_nr),
            "FNR" => AwkValue.Number(_fnr),
            "RSTART" => AwkValue.Number(_rstart),
            "RLENGTH" => AwkValue.Number(_rlength),
            _ => _vars.TryGetValue(name, out var v) ? v : AwkValue.Uninitialized,
        };
    }

    private static AwkInterpreter.AwkRuntimeException ArrayAsScalar(string name) =>
        new($"fatal: attempt to use array `{name}' in a scalar context");

    private void SetVar(string name, AwkValue value)
    {
        if (_frame is not null && _frame.Locals.TryGetValue(name, out var cell))
        {
            if (cell.Array is not null) throw ArrayAsScalar(name);
            cell.Scalar = value;
            cell.HasScalar = true;
            return;
        }
        if (_arrays.Count > 0 && _arrays.ContainsKey(name)) throw ArrayAsScalar(name);
        switch (name)
        {
            case "NF": SetNF((int)value.ToNumber()); return;
            case "NR": _nr = value.ToNumber(); return;
            case "FNR": _fnr = value.ToNumber(); return;
            case "RSTART": _rstart = value.ToNumber(); _vars["RSTART"] = value; return;
            case "RLENGTH": _rlength = value.ToNumber(); _vars["RLENGTH"] = value; return;
            default: _vars[name] = value; return;
        }
    }

    private Dictionary<string, AwkValue> GetArray(string name)
    {
        if (_frame is not null && _frame.Locals.TryGetValue(name, out var cell)) return CellArray(cell, name);
        if (!_arrays.TryGetValue(name, out var arr))
        {
            arr = new Dictionary<string, AwkValue>();
            _arrays[name] = arr;
        }
        return arr;
    }

    /// <summary>True when <paramref name="name"/> currently denotes an array (a local that holds one, or a global array).</summary>
    private bool IsArrayName(string name) =>
        _frame is not null && _frame.Locals.TryGetValue(name, out var cell)
            ? cell.Array is not null
            : _arrays.ContainsKey(name);

    private string SubscriptKey(IReadOnlyList<AwkExpr> subs)
    {
        if (subs.Count == 1) return Eval(subs[0]).ToStr(Convfmt);
        var parts = new string[subs.Count];
        for (int i = 0; i < subs.Count; i++) parts[i] = Eval(subs[i]).ToStr(Convfmt);
        return string.Join(Subsep, parts);
    }

    // ── statement execution ──────────────────────────────────────────────────

    private void ExecStmt(AwkStmt stmt)
    {
        switch (stmt)
        {
            case BlockStmt b:
                foreach (var s in b.Statements)
                {
                    ExecStmt(s);
                    if (_returning) return;
                }
                break;
            case ReturnStmt ret:
                _retVal = ret.Value is null ? AwkValue.Uninitialized : Eval(ret.Value);
                _returning = true;
                return;
            case PrintStmt p: ExecPrint(p); break;
            case PrintfStmt pf: ExecPrintf(pf); break;
            case ExprStmt e: Eval(e.Expr); break;
            case IfStmt iff:
                if (Eval(iff.Cond).ToBool()) ExecStmt(iff.Then);
                else if (iff.Else != null) ExecStmt(iff.Else);
                break;
            case WhileStmt w:
                while (Eval(w.Cond).ToBool())
                {
                    try { ExecStmt(w.Body); }
                    catch (BreakSignal) { break; }
                    catch (ContinueSignal) { }
                    if (_returning) return;
                }
                break;
            case DoWhileStmt dw:
                do
                {
                    try { ExecStmt(dw.Body); }
                    catch (BreakSignal) { break; }
                    catch (ContinueSignal) { }
                    if (_returning) return;
                } while (Eval(dw.Cond).ToBool());
                break;
            case ForStmt f:
                if (f.Init != null) ExecStmt(f.Init);
                while (f.Cond == null || Eval(f.Cond).ToBool())
                {
                    try { ExecStmt(f.Body); }
                    catch (BreakSignal) { break; }
                    catch (ContinueSignal) { }
                    if (_returning) return;
                    if (f.Post != null) ExecStmt(f.Post);
                }
                break;
            case ForInStmt fi:
            {
                var arr = GetArray(fi.ArrayName);
                foreach (var key in new List<string>(arr.Keys))
                {
                    SetVar(fi.Var, AwkValue.StrNum(key));
                    try { ExecStmt(fi.Body); }
                    catch (BreakSignal) { break; }
                    catch (ContinueSignal) { }
                    if (_returning) return;
                }
                break;
            }
            case BreakStmt: throw new BreakSignal();
            case ContinueStmt: throw new ContinueSignal();
            case NextStmt: throw new NextSignal();
            case NextFileStmt: throw new NextFileSignal();
            case ExitStmt ex:
                if (ex.Code != null) ExitCode = (int)Eval(ex.Code).ToNumber();
                throw new ExitSignal();
            case DeleteStmt del: ExecDelete(del); break;
        }
    }

    private void ExecPrint(PrintStmt p)
    {
        if (p.Args.Count == 0)
        {
            WriteOutput(p, GetField(0).ToStr(Ofmt) + Ors);
            return;
        }
        string ofs = Ofs;
        var sb = new StringBuilder();
        for (int i = 0; i < p.Args.Count; i++)
        {
            if (i > 0) sb.Append(ofs);
            sb.Append(Eval(p.Args[i]).ToStr(Ofmt));
        }
        sb.Append(Ors);
        WriteOutput(p, sb.ToString());
    }

    private void ExecPrintf(PrintfStmt pf)
    {
        if (pf.Args.Count == 0) return;
        string fmt = Eval(pf.Args[0]).ToStr(Convfmt);
        var vals = new List<AwkValue>(pf.Args.Count - 1);
        for (int i = 1; i < pf.Args.Count; i++) vals.Add(Eval(pf.Args[i]));
        WriteOutput(pf, AwkPrintf.Format(fmt, vals, Convfmt));
    }

    private void ExecDelete(DeleteStmt del)
    {
        var arr = GetArray(del.ArrayName);
        if (del.Subscripts == null) { arr.Clear(); return; }
        string key = SubscriptKey(del.Subscripts);
        arr.Remove(key);
    }

    // ── expression evaluation ────────────────────────────────────────────────

    private AwkValue Eval(AwkExpr expr)
    {
        switch (expr)
        {
            case NumLit n: return AwkValue.Number(n.Value);
            case StrLit s: return AwkValue.Str(s.Value);
            case RegexLit r: return AwkValue.Bool(GetRegex(r.Pattern).IsMatch(_fields[0]));
            case Grouping g: return Eval(g.Inner);
            case VarRef v: return GetVar(v.Name);
            case FieldRef fr: return GetField((int)Eval(fr.Index).ToNumber());
            case ArrayRef ar:
            {
                var arr = GetArray(ar.Name);
                string key = SubscriptKey(ar.Subscripts);
                if (!arr.TryGetValue(key, out var val)) { val = AwkValue.Uninitialized; arr[key] = val; }
                return val;
            }
            case Assign a: return EvalAssign(a);
            case Ternary t: return Eval(t.Cond).ToBool() ? Eval(t.Then) : Eval(t.Else);
            case Logical l:
                if (l.Op == "&&") return AwkValue.Bool(Eval(l.Left).ToBool() && Eval(l.Right).ToBool());
                return AwkValue.Bool(Eval(l.Left).ToBool() || Eval(l.Right).ToBool());
            case MatchExpr m:
            {
                string subject = Eval(m.Left).ToStr(Convfmt);
                string pattern = m.Right is RegexLit rl ? rl.Pattern : Eval(m.Right).ToStr(Convfmt);
                bool matched = GetRegex(pattern).IsMatch(subject);
                return AwkValue.Bool(m.Negated ? !matched : matched);
            }
            case InExpr ine:
            {
                var arr = GetArray(ine.ArrayName);
                string key = SubscriptKey(ine.Keys);
                return AwkValue.Bool(arr.ContainsKey(key));
            }
            case Compare c: return EvalCompare(c);
            case Concat cc: return AwkValue.Str(Eval(cc.Left).ToStr(Convfmt) + Eval(cc.Right).ToStr(Convfmt));
            case Arith ar2: return EvalArith(ar2);
            case Power pw: return AwkValue.Number(Math.Pow(Eval(pw.Left).ToNumber(), Eval(pw.Right).ToNumber()));
            case Unary u: return EvalUnary(u);
            case IncDec id: return EvalIncDec(id);
            case Call call: return EvalCall(call);
            case GetlineExpr gl: return EvalGetline(gl);
            default: throw new InvalidOperationException("unknown expr node");
        }
    }

    private AwkValue EvalAssign(Assign a)
    {
        AwkValue result;
        if (a.Op == "=")
        {
            result = Eval(a.Value);
        }
        else
        {
            double cur = GetLvalue(a.Target).ToNumber();
            double rhs = Eval(a.Value).ToNumber();
            if (rhs == 0 && a.Op is "/=" or "%=")
                throw new AwkInterpreter.AwkRuntimeException($"fatal: division by zero attempted in `{a.Op}'");
            double n = a.Op switch
            {
                "+=" => cur + rhs,
                "-=" => cur - rhs,
                "*=" => cur * rhs,
                "/=" => cur / rhs,
                "%=" => Fmod(cur, rhs),
                "^=" => Math.Pow(cur, rhs),
                _ => rhs,
            };
            result = AwkValue.Number(n);
        }
        SetLvalue(a.Target, result);
        return result;
    }

    private AwkValue EvalCompare(Compare c)
    {
        var a = Eval(c.Left);
        var b = Eval(c.Right);
        int cmp;
        if (a.IsNumericContext && b.IsNumericContext)
            cmp = a.ToNumber().CompareTo(b.ToNumber());
        else
            cmp = string.CompareOrdinal(a.ToStr(Convfmt), b.ToStr(Convfmt));
        bool res = c.Op switch
        {
            "<" => cmp < 0,
            "<=" => cmp <= 0,
            ">" => cmp > 0,
            ">=" => cmp >= 0,
            "==" => cmp == 0,
            "!=" => cmp != 0,
            _ => false,
        };
        return AwkValue.Bool(res);
    }

    private AwkValue EvalArith(Arith a)
    {
        double l = Eval(a.Left).ToNumber();
        double r = Eval(a.Right).ToNumber();
        if (r == 0 && a.Op is '/' or '%')
            throw new AwkInterpreter.AwkRuntimeException(
                a.Op == '%' ? "fatal: division by zero attempted in `%'" : "fatal: division by zero attempted");
        return AwkValue.Number(a.Op switch
        {
            '+' => l + r,
            '-' => l - r,
            '*' => l * r,
            '/' => l / r,
            '%' => Fmod(l, r),
            _ => 0,
        });
    }

    private static double Fmod(double a, double b) => b == 0 ? double.NaN : a - b * Math.Truncate(a / b);

    private AwkValue EvalUnary(Unary u)
    {
        if (u.Op == '!') return AwkValue.Bool(!Eval(u.Operand).ToBool());
        double v = Eval(u.Operand).ToNumber();
        return AwkValue.Number(u.Op == '-' ? -v : v);
    }

    private AwkValue EvalIncDec(IncDec id)
    {
        double old = GetLvalue(id.Target).ToNumber();
        double updated = id.Increment ? old + 1 : old - 1;
        SetLvalue(id.Target, AwkValue.Number(updated));
        return AwkValue.Number(id.Prefix ? updated : old);
    }

    private AwkValue GetLvalue(AwkExpr target) => target switch
    {
        VarRef v => GetVar(v.Name),
        FieldRef f => GetField((int)Eval(f.Index).ToNumber()),
        ArrayRef a => EvalArrayRead(a),
        Grouping g => GetLvalue(g.Inner),
        _ => AwkValue.Uninitialized,
    };

    private AwkValue EvalArrayRead(ArrayRef a)
    {
        var arr = GetArray(a.Name);
        string key = SubscriptKey(a.Subscripts);
        return arr.TryGetValue(key, out var v) ? v : AwkValue.Uninitialized;
    }

    private void SetLvalue(AwkExpr target, AwkValue value)
    {
        switch (target)
        {
            case VarRef v: SetVar(v.Name, value); break;
            case FieldRef f: SetField((int)Eval(f.Index).ToNumber(), value.ToStr(Convfmt)); break;
            case ArrayRef a: GetArray(a.Name)[SubscriptKey(a.Subscripts)] = value; break;
            case Grouping g: SetLvalue(g.Inner, value); break;
        }
    }

    // ── user-defined functions ───────────────────────────────────────────────

    /// <summary>
    /// A function-local variable: a scalar, an array, or (while neither has been used) untyped. An
    /// untyped parameter that was given a bare caller variable remembers where it came from: if the
    /// callee uses it as an array, the array is also bound to that caller variable, so
    /// <c>function mk(a){a[1]=1} BEGIN{mk(x); print x[1]}</c> works exactly as in gawk.
    /// </summary>
    private sealed class Cell
    {
        public AwkValue Scalar;
        public bool HasScalar;
        public Dictionary<string, AwkValue>? Array;
        public Cell? Origin;                                   // caller's local this untyped cell stands for
        public Action<Dictionary<string, AwkValue>>? BindGlobal; // caller's global this untyped cell stands for

        public void AdoptArray(Dictionary<string, AwkValue> d)
        {
            if (Array is not null || HasScalar) return;
            Array = d;
            Origin?.AdoptArray(d);
            BindGlobal?.Invoke(d);
        }
    }

    private sealed class Frame
    {
        public readonly Dictionary<string, Cell> Locals;
        public Frame(Dictionary<string, Cell> locals) { Locals = locals; }
    }

    private Frame? _frame;
    private bool _returning;
    private AwkValue _retVal;

    private Dictionary<string, AwkValue> CellArray(Cell cell, string name)
    {
        if (cell.Array is not null) return cell.Array;
        if (cell.HasScalar)
            throw new AwkInterpreter.AwkRuntimeException($"fatal: attempt to use scalar parameter `{name}' as an array");
        var d = new Dictionary<string, AwkValue>();
        cell.AdoptArray(d);
        return d;
    }

    /// <summary>
    /// The cell a call argument becomes: a bare variable passes an array by reference (and an untyped
    /// variable as a link that can turn into one), anything else — including a scalar variable — by value.
    /// </summary>
    private Cell ArgumentCell(AwkExpr arg)
    {
        if (arg is VarRef v && v.Name is not ("NF" or "NR" or "FNR" or "RSTART" or "RLENGTH"))
        {
            if (_frame is not null && _frame.Locals.TryGetValue(v.Name, out var src))
            {
                if (src.Array is not null) return new Cell { Array = src.Array };
                if (src.HasScalar) return new Cell { Scalar = src.Scalar, HasScalar = true };
                return new Cell { Origin = src };
            }
            if (_arrays.TryGetValue(v.Name, out var garr)) return new Cell { Array = garr };
            if (_vars.TryGetValue(v.Name, out var gv)) return new Cell { Scalar = gv, HasScalar = true };
            string gname = v.Name;
            return new Cell { BindGlobal = d => _arrays[gname] = d };
        }
        return new Cell { Scalar = Eval(arg), HasScalar = true };
    }

    /// <summary>Non-fatal diagnostics (gawk's <c>warning:</c> lines) go to the command's stderr through this.</summary>
    public Action<string>? Warn { get; set; }

    /// <summary><c>@var(args)</c>: the function NAMED by the value of <c>var</c> (user functions only).</summary>
    private AwkValue CallIndirect(Call call)
    {
        string target = Eval(new VarRef { Name = call.Name }).ToStr(Convfmt);
        if (_prog.Functions.TryGetValue(target, out var fn)) return CallUser(fn, call.Args);
        throw new AwkInterpreter.AwkRuntimeException(
            $"fatal: `{target}' is not a function, so it cannot be called indirectly");
    }

    private AwkValue CallUser(AwkFunction fn, List<AwkExpr> args)
    {
        // The recursion is on the managed stack: report a clean awk error instead of letting a
        // runaway function overflow it (which would kill the shared host process).
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new AwkInterpreter.AwkRuntimeException("fatal: function call nesting too deep");

        if (args.Count > fn.Params.Count)
            Warn?.Invoke($"awk: warning: function `{fn.Name}' called with more arguments than declared");

        var locals = new Dictionary<string, Cell>(fn.Params.Count);
        for (int i = 0; i < args.Count; i++)
        {
            if (i < fn.Params.Count) locals[fn.Params[i]] = ArgumentCell(args[i]);
            else Eval(args[i]); // more arguments than parameters: evaluated for effect, then ignored
        }
        for (int i = args.Count; i < fn.Params.Count; i++) locals[fn.Params[i]] = new Cell();

        var saved = _frame;
        _frame = new Frame(locals);
        try
        {
            ExecStmt(fn.Body);
            return _returning ? _retVal : AwkValue.Uninitialized;
        }
        finally
        {
            _frame = saved;
            _returning = false;
            _retVal = default;
        }
    }

    // Bound on how long any single regex operation may run. .NET's backtracking
    // engine is vulnerable to catastrophic backtracking (e.g. /^(a+)+b/ against a
    // long run of 'a's); without a timeout one pathological match hangs the
    // single-threaded host indefinitely. On expiry the engine throws
    // RegexMatchTimeoutException, which GetRegex's callers see surfaced as an awk
    // runtime error rather than a hang.
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(5);

    private Regex GetRegex(string pattern)
    {
        if (!_regexCache.TryGetValue(pattern, out var rx))
        {
            try
            {
                // awk's ERE has POSIX bracket classes; .NET does not, and would read
                // `[[:digit:]]` as the set `[:digt` — matching nothing, with no error.
                rx = new Regex(
                    BashRuntime.TranslatePosixClasses(pattern),
                    RegexOptions.None, RegexTimeout);
            }
            catch (ArgumentException ex)
            {
                // Malformed pattern (unbalanced paren/class, bad quantifier). Real
                // awk reports a fatal regex error; surface it the same way instead
                // of letting RegexParseException escape and crash the runspace.
                throw new AwkInterpreter.AwkRuntimeException($"invalid regular expression: /{pattern}/: {ex.Message}");
            }
            _regexCache[pattern] = rx;
        }
        return rx;
    }

    // ── control-flow signals ─────────────────────────────────────────────────

    private sealed class BreakSignal : Exception { }
    private sealed class ContinueSignal : Exception { }
    private sealed class NextSignal : Exception { }
    private sealed class NextFileSignal : Exception { }
    private sealed class ExitSignal : Exception { }
}
