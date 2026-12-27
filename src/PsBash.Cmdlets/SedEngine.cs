using System.Text;
using System.Text.RegularExpressions;
using PsBash.Core;
using static PsBash.Cmdlets.InvokeBashSedCommand;

namespace PsBash.Cmdlets;

/// <summary>
/// How one sed output record ends — GNU's rule for an input whose last line has no newline. The missing newline
/// belongs to the BUFFER that holds that line (GNU's <c>line.chomped</c>), not to "the last output record": only a
/// write of the pattern/hold space (<c>p P w W s///p s///w</c>, the autoprint) leaves it out, and the next write to
/// the same output supplies it first. Everything else sed writes ends in its own newline (<c>= l F i a c</c>), and
/// <c>r R e</c> copy bytes verbatim. REGRESSION: the writer gave the final record the input's terminator state
/// whatever it was, so <c>printf 'a\nb' | sed -n '$='</c> printed <c>2</c> with no newline (GNU <c>2\n</c>), and
/// <c>$a\ X</c>, <c>$c\ X</c>, <c>$l</c>, <c>1p</c>, <c>$r f</c> on such input lost or gained a newline too
/// (spec <c>runtime-functions.md</c> §Partial lines).
/// </summary>
internal enum SedEnd
{
    /// <summary>Ends in a newline.</summary>
    Newline,
    /// <summary>A buffer holding an input line that had no newline: written without one, and OWED — the next write to
    /// the same output first supplies it (GNU <c>output_missing_newline</c>).</summary>
    Owed,
    /// <summary>Raw bytes that do not end in a newline (<c>r</c>/<c>R</c>/<c>e</c> output): nothing is owed after them.</summary>
    Bare,
}

/// <summary>One record of sed output: its text (no terminator) and how it ends.</summary>
internal readonly record struct SedOut(string Text, SedEnd End);

/// <summary>
/// The sed cycle engine as a PUSH state machine: <see cref="Feed"/> hands it one input record at a time and it
/// emits output records as soon as a cycle completes, so retained memory is the pattern space plus a one-record
/// lookahead — never the stream. It is a line-for-line port of the whole-input <c>ProcessLines</c> it replaces
/// (same command semantics; a <c>c</c> over a range prints once at the range's last line; as GNU, <c>N</c> advances the
/// line number, a regex range end is looked for from the line after its start, and a <c>D</c> restart writes the
/// aborted pass's inserts and printed lines and keeps its appends for the cycle's end), proven equal over
/// random scripts and inputs by <c>SedEngineEquivalenceTests</c>.
///
/// <para>Whole-input lookups became state. <c>$</c> needs "is there another record": the engine answers from its
/// lookahead queue, and when it cannot yet know (record not arrived, input not ended) the cycle PAUSES at that
/// command and resumes on the next <see cref="Feed"/> / <see cref="Finish"/> (every pause point is idempotent: it
/// re-evaluates the same command). <c>N</c> pauses the same way. The regex / numeric-to-regex ranges the old code
/// recomputed by rescanning <c>allLines</c> for every line are GNU's state machine per command
/// (<see cref="SedRange"/>), which moves only when the command is reached.</para>
///
/// <para><b>The rest of GNU's command set</b> (blocks <c>{ }</c>, <c>: b t T</c>, hold space <c>h H g G x</c>,
/// <c>n</c>, <c>z</c>, <c>F</c>, <c>l</c>, <c>r R w W</c>, <c>e</c>, <c>s///w</c>/<c>s///e</c>, and <c>--debug</c>) runs in
/// the same loop through a <see cref="SedRuntime"/>. The output of <c>p = i l F e c</c> appears at the moment the
/// command runs, as in GNU; the autoprint and then the appends end the cycle.</para>
/// </summary>
internal sealed class SedEngine
{
    private readonly List<SedCommand> _cmds;
    private readonly bool _suppress;
    private readonly Action<string, SedEnd> _emit;
    private readonly SedRuntime? _rt;

    // ---- input side ----
    private readonly Queue<SedLine> _in = new();
    private bool _eof;

    // ---- per-command range state (null where the address is no range) ----
    private readonly SedRange?[] _range;
    private bool? _selected;      // the current command's address test, kept while the command waits for input: a range moves once

    // ---- cycle state ----
    private enum Stage { Start, Commands, Done }
    private Stage _stage = Stage.Start;
    private string _ps = "";
    private bool _psTerm = true;  // GNU line.chomped: the pattern space prints with its newline (see SedEnd)
    private string _psMark = "", _psCr = "";  // what the current line had around the text the script sees (SedLine)
    private int _lineNum;         // GNU's line number: the last record read (a cycle start, n or N)
    private bool _quit;
    private Regex? _lastRx;       // the last regex used: what the empty regex (`//`, `s//x/`) stands for
    private bool _panic;          // the empty regex ran with no regex used before it: the run ends (status 1)
    private int _ci;
    private List<SedOut> _append = new();
    private bool _deleted, _restart, _paused;
    private bool _tflag;          // a substitution succeeded since the last input line / taken `t`
    private bool _announced;      // --debug: the COMMAND: line of command _ci is already out (a paused command re-runs)
    private bool _noBanner;       // --debug: this cycle ends without END-OF-CYCLE: (q, Q, D with no newline)
    private bool _stdoutOwed;     // the last write to stdout owes its newline (SedEnd.Owed)
    private bool _quitWithNewline; // `q` ran: GNU settles stdout's owed newline and autoprints WITH a newline

    public SedEngine(List<SedCommand> commands, bool suppressDefault, Action<string, SedEnd> emit, SedRuntime? runtime = null, bool hideCr = false)
    {
        _hideCr = hideCr;
        _cmds = commands;
        _suppress = suppressDefault;
        _emit = (text, end) =>
        {
            _stdoutOwed = end == SedEnd.Owed;
            emit(text, end);
        };
        _rt = runtime ?? (UsesNewCommands(commands) ? new SedRuntime() : null);
        _range = new SedRange?[commands.Count];
        for (int i = 0; i < commands.Count; i++)
        {
            if (commands[i].Address is { End: not null } range) _range[i] = new SedRange(range);
        }
    }

    /// <summary>The commands the engine ran before blocks, labels and the hold space existed.</summary>
    private static bool IsLegacyType(char t) =>
        t is 's' or 'd' or 'D' or 'p' or 'P' or 'N' or '=' or 'q' or 'Q' or 'a' or 'i' or 'c' or 'y';

    /// <summary>True when the script uses a command (or an <c>s</c> flag) beyond the original set.</summary>
    internal static bool UsesNewCommands(List<SedCommand> commands)
    {
        foreach (var c in commands)
        {
            if (!IsLegacyType(c.Type)) return true;
            if (c.Type == 's' && (c.FileName != null || c.Eval)) return true;
        }
        return false;
    }

    /// <summary>
    /// True when the script needs a <see cref="SedRuntime"/>: a new command, a <c>q</c>/<c>Q</c> exit status, or an
    /// empty regex (it can end the run with an error and status 1 when no regex was used before it).
    /// </summary>
    internal static bool UsesRuntimeFeatures(List<SedCommand> commands)
    {
        if (UsesNewCommands(commands)) return true;
        foreach (var c in commands)
        {
            if (c.Type is 'q' or 'Q' && c.ExitCode != 0) return true;
            if (c.EmptyRegexError != null) return true;
        }
        return false;
    }

    /// <summary>True once the script quit (<c>q</c>/<c>Q</c>, or the input ended): nothing more will be emitted.</summary>
    public bool Done => _stage == Stage.Done;

    /// <summary>True when the script quit before the input ended (so input remains unread).</summary>
    public bool QuitEarly { get; private set; }

    /// <summary>True when a <c>q</c>/<c>Q</c> ended the script.</summary>
    public bool Quit { get; private set; }

    /// <summary>An input line: its text as the script sees it, and what a write of the pattern space puts back around it:
    /// a byte-order mark before it, the CR of a CRLF after it (<see cref="SedLineEnds"/>).</summary>
    private readonly record struct SedLine(string Text, bool Terminated, string Mark, string Cr);

    private readonly bool _hideCr;

    /// <summary>One input record; <paramref name="terminated"/> = false for a last line that had no newline.
    /// <paramref name="fileStart"/>: the first line of a file, whose byte-order mark the script does not see.</summary>
    public void Feed(string line, bool terminated = true, bool fileStart = false)
    {
        if (_stage == Stage.Done) return;
        string mark = "", cr = "";
        if (fileStart && line.Length > 0 && line[0] == '\uFEFF') { mark = "\uFEFF"; line = line[1..]; }
        if (_hideCr && terminated && line.Length > 0 && line[^1] == '\r') { cr = "\r"; line = line[..^1]; }
        _in.Enqueue(new SedLine(line, terminated, mark, cr));
        Pump();
    }

    /// <summary>The next input line becomes the pattern space.</summary>
    private void Take() => (_ps, _psTerm, _psMark, _psCr) = _in.Dequeue();

    /// <summary>The pattern space as it is written: with the mark and the CR its line had.</summary>
    private string PsText => _psMark.Length + _psCr.Length == 0 ? _ps : _psMark + _ps + _psCr;

    public void Finish()
    {
        _eof = true;
        Pump();
    }

    private bool Dbg => _rt?.Debug != null;

    private void Pump()
    {
        while (true)
        {
            if (_stage == Stage.Done) return;
            if (_stage == Stage.Start)
            {
                if (_in.Count == 0)
                {
                    if (_eof) _stage = Stage.Done;
                    return;
                }
                Take();
                _lineNum++;
                _quit = false;
                _tflag = false;
                if (Dbg)
                {
                    _rt!.Debug!($"INPUT:   '{(_rt.FileName == "-" ? "STDIN" : _rt.FileName)}' line {_lineNum}");
                    DbgPattern();
                }
                BeginPass();
                _stage = Stage.Commands;
            }

            if (!RunCommands()) return; // paused: wait for more input

            if (_restart)
            {
                // GNU dumps the append queue only when a cycle really ends: a D restart keeps it.
                var appends = _append;
                BeginPass();
                _append = appends;
                continue;
            }
            FlushPass();
            if (_quit)
            {
                QuitEarly = _in.Count > 0 || !_eof;
                _stage = Stage.Done;
                return;
            }
            _stage = Stage.Start;
        }
    }

    private void BeginPass()
    {
        _ci = 0;
        _selected = null;
        _announced = false;
        _append = new List<SedOut>();
        _deleted = false;
        _restart = false;
        _noBanner = false;
    }

    private void FlushPass()
    {
        if (Dbg && !_noBanner) _rt!.Debug!("END-OF-CYCLE:");
        FlushOutput();
    }

    /// <summary>The end of a cycle: the autoprint, then the appends.</summary>
    private void FlushOutput()
    {
        if (_quitWithNewline)
        {
            // GNU `q`: output_missing_newline, then the pattern space with its newline even when the input line had
            // none (`printf 'a\nb' | sed '$q'` is a b + newline; `sed -n '$p;$q'` is b + newline). `Q` does neither.
            if (!_deleted && !_suppress) { _psTerm = true; EmitPatternLines(); }
            else if (_stdoutOwed) _emit(string.Empty, SedEnd.Bare);
        }
        else if (!_deleted && !_suppress) EmitPatternLines();
        foreach (var a in _append) _emit(a.Text, a.End);
    }

    // ---- output helpers: each write appears when its command runs, as in GNU ----

    /// <summary>How a write of the pattern space ends: with its newline, or owing it (an unterminated last line).</summary>
    private SedEnd PsEnd => _psTerm ? SedEnd.Newline : SedEnd.Owed;

    /// <summary>The autoprint: the pattern space one line per record, only its last line inheriting <see cref="PsEnd"/>.</summary>
    private void EmitPatternLines()
    {
        string ps = PsText;
        int start = 0;
        for (int nl = ps.IndexOf('\n'); nl >= 0; nl = ps.IndexOf('\n', start))
        {
            _emit(ps.Substring(start, nl - start), SedEnd.Newline);
            start = nl + 1;
        }
        _emit(start == 0 ? ps : ps.Substring(start), PsEnd);
    }

    /// <summary>Output of <c>l</c>: possibly several lines, each ending in a newline, always written at once.</summary>
    private void OutLines(string text)
    {
        foreach (var l in text.Split('\n')) _emit(l, SedEnd.Newline);
    }

    /// <summary>The first line of the pattern space, as <c>P</c>/<c>W</c> write it: up to and with the first newline,
    /// or the whole pattern space ending like it (<see cref="PsEnd"/>) when it has none.</summary>
    private SedOut FirstLine()
    {
        string ps = PsText;
        int nlIdx = ps.IndexOf('\n');
        return nlIdx >= 0 ? new SedOut(ps.Substring(0, nlIdx), SedEnd.Newline) : new SedOut(ps, PsEnd);
    }

    private void Next() { _ci++; _announced = false; _selected = null; }

    private void GoTo(int index) { _ci = index; _announced = false; _selected = null; }

    // ---- --debug ----

    private void DbgPattern() => _rt!.Debug!("PATTERN: " + SedDebugFormat.EscapeText(_ps));

    private void DbgHold() => _rt!.Debug!("HOLD:    " + SedDebugFormat.EscapeText(_rt.Hold));

    private void DbgRegisters(Match m)
    {
        _rt!.Debug!("MATCHED REGEX REGISTERS");
        for (int g = 0; g < m.Groups.Count; g++)
        {
            var grp = m.Groups[g];
            if (!grp.Success) break;
            int start = RawBytes.GetByteCount(_psBeforeSubst.AsSpan(0, grp.Index).ToString());
            int end = start + RawBytes.GetByteCount(grp.Value);
            _rt.Debug($"  regex[{g}] = {start}-{end} '{SedDebugFormat.EscapeText(grp.Value)}'");
        }
    }

    private string _psBeforeSubst = "";

    // ---- commands ----

    /// <summary>Runs the commands from <see cref="_ci"/>; false = paused for input (state kept for the retry).</summary>
    private bool RunCommands()
    {
        while (_ci < _cmds.Count)
        {
            if (_panic) break;
            var cmd = _cmds[_ci];
            if (_deleted) break;
            if (_quit) break; // q, Q, and n or N without a next line end the script there

            if (Dbg && !_announced)
            {
                SedDebugFormat.PrintCommandLine(cmd, _rt!);
                _announced = true;
            }

            // A regex address matches the WHOLE pattern space (after N/G it holds several lines), as GNU does;
            // testing only its first line hid `N;/b/p` and made the M flag meaningless.
            bool matched = _selected ?? TestAddress(_ci, cmd);
            if (_paused) { _paused = false; return false; }
            if (_panic) break; // the address itself failed (`2,//p` with no earlier regex): its command does not run
            _selected = matched;
            if (cmd.Negate) matched = !matched;
            if (!matched)
            {
                // An unmatched `{` skips to its `}` (which still runs, as a no-op).
                if (cmd.Type == '{') GoTo(cmd.Jump); else Next();
                continue;
            }

            switch (cmd.Type)
            {
                case 's':
                {
                    int target = cmd.Nth > 0 ? cmd.Nth : 1;
                    int count = 0;
                    bool subbed = false;
                    Match? first = null;
                    if (Dbg) _psBeforeSubst = _ps;
                    // A byte regex (`s/\xce//`) matches the pattern space one char per byte, then it is text again.
                    string subject = cmd.Bytes ? PsBash.Core.RawBytes.ToByteChars(_ps) : _ps;
                    _ps = Use(cmd.Regex!, cmd).Replace(subject, m =>
                    {
                        count++;
                        first ??= m;
                        bool hit = cmd.Global ? count >= target : count == target;
                        if (hit) subbed = true;
                        return hit ? m.Result(cmd.Replacement!) : m.Value;
                    });
                    if (cmd.Bytes) _ps = PsBash.Core.RawBytes.FromByteChars(_ps);
                    if (Dbg && first != null) DbgRegisters(first);
                    if (subbed)
                    {
                        _tflag = true;
                        if (cmd.Eval && _rt?.RunCommand != null) _ps = TrimNewline(_rt.RunCommand(_ps));
                    }
                    if (cmd.PrintOnSub && subbed) _emit(PsText, PsEnd);
                    if (subbed && cmd.FileName != null) WriteTo(cmd.FileName, new SedOut(PsText, PsEnd));
                    if (Dbg) DbgPattern();
                    break;
                }
                case 'd':
                    _deleted = true;
                    break;
                case 'D':
                {
                    int nlIdx = _ps.IndexOf('\n');
                    if (nlIdx >= 0)
                    {
                        _ps = _ps.Substring(nlIdx + 1);
                    }
                    else
                    {
                        _deleted = true;
                        _ps = string.Empty;
                        _noBanner = true;
                    }
                    if (!_deleted) // also with nothing left: the cycle starts again on an empty pattern space
                    {
                        _restart = true;
                        if (Dbg) DbgPattern();
                    }
                    break;
                }
                case 'p':
                    _emit(PsText, PsEnd);
                    break;
                case 'P':
                {
                    var first = FirstLine();
                    _emit(first.Text, first.End);
                    break;
                }
                case 'N':
                    if (_in.Count > 0)
                    {
                        // Reading a line writes the queued a/r text and clears the t flag, as at the start of a cycle.
                        foreach (var a in _append) _emit(a.Text, a.End);
                        _append = new List<SedOut>();
                        _tflag = false;
                        var (next, nextTerm, _, _) = _in.Dequeue();
                        _lineNum++;
                        // GNU's line number follows the input: after N it is the pulled line (`1~2N;1p` prints nothing).
                        _ps += "\n" + next;
                        _psTerm = nextTerm;
                        if (Dbg) DbgPattern();
                    }
                    else if (_eof)
                    {
                        // No next line: GNU ends the run here without executing later commands; auto-print
                        // still applies (suppressed by -n). Later commands are skipped via quit.
                        _quit = true;
                    }
                    else
                    {
                        return false; // wait for the next record
                    }
                    break;
                case 'n':
                    if (_in.Count > 0)
                    {
                        // Print the pattern space (unless -n), flush appends, then replace it by the next line.
                        FlushOutput();
                        _append = new List<SedOut>();
                        Take();
                        _lineNum++;
                        _tflag = false;
                        if (Dbg) DbgPattern();
                    }
                    else if (_eof)
                    {
                        // No next input: GNU prints the pattern space (unless -n) and exits without running
                        // the rest of the script.
                        if (!_suppress) EmitPatternLines();
                        _deleted = true;
                        _quit = true;
                    }
                    else
                    {
                        return false; // wait for the next record
                    }
                    break;
                case 'q':
                    _quit = true;
                    Quit = true;
                    _quitWithNewline = true;
                    _noBanner = true;
                    if (_rt != null) _rt.ExitCode = cmd.ExitCode;
                    break;
                case 'Q':
                    _quit = true;
                    Quit = true;
                    _deleted = true;
                    _noBanner = true;
                    if (_rt != null) _rt.ExitCode = cmd.ExitCode;
                    break;
                case '=':
                    _emit(_lineNum.ToString(), SedEnd.Newline);
                    break;
                case 'a':
                    _append.Add(new SedOut(cmd.Text!, SedEnd.Newline));
                    break;
                case 'i':
                    _emit(cmd.Text!, SedEnd.Newline);
                    break;
                case 'c':
                {
                    // A range `c` prints its text ONCE, on the line that ends the range.
                    bool continues = _range[_ci] is { IsOpen: true } && !(cmd.Address!.End!.Kind == SedAddressKind.Last && IsLast());
                    if (_paused) { _paused = false; return false; }
                    _deleted = true;
                    if (!continues) _emit(cmd.Text!, SedEnd.Newline);
                    break;
                }
                case 'y':
                {
                    var sb = new StringBuilder(_ps.Length);
                    foreach (char ch in _ps)
                    {
                        int idx = cmd.Source!.IndexOf(ch);
                        sb.Append(idx >= 0 ? cmd.Dest![idx] : ch);
                    }
                    _ps = sb.ToString();
                    if (Dbg) DbgPattern();
                    break;
                }

                // ---- control flow ----
                case '{': case '}': case ':': case 'v':
                    break;
                case 'b':
                    GoTo(cmd.Jump);
                    continue;
                case 't':
                    if (_tflag)
                    {
                        _tflag = false;
                        GoTo(cmd.Jump);
                        continue;
                    }
                    break;
                case 'T':
                    if (!_tflag)
                    {
                        GoTo(cmd.Jump);
                        continue;
                    }
                    _tflag = false;
                    break;

                // ---- hold space ----
                // The buffer's terminated state travels with its text (GNU copies `chomped` on every one of these).
                case 'h':
                    _rt!.Hold = _ps;
                    _rt.HoldTerminated = _psTerm;
                    if (Dbg) DbgHold();
                    break;
                case 'H':
                    _rt!.Hold += "\n" + _ps;
                    _rt.HoldTerminated = _psTerm;
                    if (Dbg) DbgHold();
                    break;
                case 'g':
                    _ps = _rt!.Hold;
                    _psTerm = _rt.HoldTerminated;
                    if (Dbg) DbgHold();
                    break;
                case 'G':
                    _ps += "\n" + _rt!.Hold;
                    _psTerm = _rt.HoldTerminated;
                    if (Dbg) DbgPattern();
                    break;
                case 'x':
                {
                    (_ps, _rt!.Hold) = (_rt.Hold, _ps);
                    (_psTerm, _rt.HoldTerminated) = (_rt.HoldTerminated, _psTerm);
                    if (Dbg) { DbgPattern(); DbgHold(); }
                    break;
                }
                case 'z':
                    _ps = "";
                    if (Dbg) DbgPattern();
                    break;

                // ---- output ----
                case 'F':
                    _emit(_rt!.FileName, SedEnd.Newline);
                    break;
                case 'l':
                    OutLines(SedDebugFormat.List(_ps, cmd.IntArg >= 0 ? cmd.IntArg : _rt!.LineLength));
                    break;
                case 'r':
                {
                    string? text = _rt?.ReadFile?.Invoke(cmd.FileName!);
                    if (text != null) _append.AddRange(RawOutput(text));
                    break;
                }
                case 'R':
                {
                    var line = _rt?.ReadLine?.Invoke(cmd.FileName!);
                    if (line is { } l) _append.Add(new SedOut(l.Text, l.HasTrailingNewline ? SedEnd.Newline : SedEnd.Bare));
                    break;
                }
                case 'w':
                    WriteTo(cmd.FileName!, new SedOut(PsText, PsEnd));
                    break;
                case 'W':
                    WriteTo(cmd.FileName!, FirstLine());
                    break;
                case 'e':
                    if (_rt?.RunCommand != null)
                    {
                        if (cmd.Command!.Length > 0)
                        {
                            // `e COMMAND`: run it, its output goes out before the pattern space.
                            foreach (var o in RawOutput(_rt.RunCommand(cmd.Command))) _emit(o.Text, o.End);
                        }
                        else
                        {
                            // `e`: run the pattern space as a command and replace it by the output.
                            _ps = TrimNewline(_rt.RunCommand(_ps));
                        }
                    }
                    break;
            }

            if (_restart) return true;
            Next();
        }
        if (_panic)
        {
            // GNU's panic: output already written stays, the pattern space is not printed, nothing more is read.
            _deleted = true;
            _append = new List<SedOut>();
            _quit = true;
            Quit = true;
            _noBanner = true;
        }
        return true;
    }

    /// <summary>
    /// The regex a command matches with: its own, or for the empty regex (<see cref="SedRegex.Last"/>) the last regex
    /// used before it, as GNU resolves it when the command runs (<c>/foo/s//X/</c>; its <c>I</c> flag comes along).
    /// With none used yet the run ends with GNU's error and status 1, and the never-matching sentinel is returned.
    /// </summary>
    private Regex Use(Regex rx, SedCommand cmd)
    {
        if (rx != SedRegex.Last) { _lastRx = rx; return rx; }
        if (_lastRx != null) return _lastRx;
        if (!_panic)
        {
            _panic = true;
            if (_rt != null)
            {
                _rt.ExitCode = 1;
                _rt.Error?.Invoke(cmd.EmptyRegexError ?? "sed: " + SedRegex.NoPreviousMessage);
            }
        }
        return SedRegex.Last;
    }

    private static string TrimNewline(string s) => s.EndsWith('\n') ? s.Substring(0, s.Length - 1) : s;

    /// <summary>Bytes sed copies verbatim (<c>r</c> file, <c>e COMMAND</c> output) as output records: a final newline ends
    /// the last line instead of starting an empty one, and a last line without one is <see cref="SedEnd.Bare"/>.</summary>
    private static IEnumerable<SedOut> RawOutput(string text)
    {
        if (text.Length == 0) yield break;
        var lines = BashRuntime.SplitBytes(text.Replace("\r\n", "\n"), out bool unterminated);
        for (int i = 0; i < lines.Length; i++)
            yield return new SedOut(lines[i], unterminated && i == lines.Length - 1 ? SedEnd.Bare : SedEnd.Newline);
    }

    /// <summary><c>w FILE</c> (and <c>s///w</c>): <c>/dev/stdout</c> is the output stream itself, other names go to the runtime.</summary>
    private void WriteTo(string name, SedOut record)
    {
        if (DevicePath.Classify(name) == DeviceKind.Stdout) { _emit(record.Text, record.End); return; }
        _rt?.WriteFile?.Invoke(name, record.Text, record.End);
    }

    // ---- addresses --------------------------------------------------------------------------------------

    /// <summary>
    /// Whether the current line is the last one: nothing was pulled past it and the input has ended (GNU asks whether
    /// the INPUT is exhausted; after an N that is the pulled line). Pauses (<see cref="_paused"/>) while it is not known.
    /// </summary>
    private bool IsLast()
    {
        if (_in.Count > 0) return false;
        if (!_eof) _paused = true;
        return _eof;
    }

    private bool TestAddress(int ci, SedCommand cmd)
    {
        var addr = cmd.Address;
        if (addr is null) return true;
        // Settled before a range moves: a test that has to wait for input is run again.
        if (addr.Kind == SedAddressKind.Last && !IsLast() && _paused) return false;
        return _range[ci] is { } range ? range.Selects(_lineNum, cmd, _testPlain ??= TestPlain) : TestPlain(addr, cmd);
    }

    private Func<SedAddress, SedCommand, bool>? _testPlain;

    private bool TestPlain(SedAddress addr, SedCommand cmd) => addr.Kind switch
    {
        SedAddressKind.Regex => Use(addr.Rx!, cmd).IsMatch(_ps),
        SedAddressKind.Last => IsLast(),
        SedAddressKind.Step => addr.Step <= 0
            ? _lineNum == addr.Number
            : _lineNum >= addr.Number && (_lineNum - addr.Number) % addr.Step == 0,
        _ => _lineNum == addr.Number,
    };

    // ---- pull-style adapter (the fused lane) ------------------------------------------------------------

    /// <summary>Lazy transform of an input record sequence: output appears as input arrives, and stops reading on quit.</summary>
    public static IEnumerable<string> Run(IEnumerable<string> input, List<SedCommand> commands, bool suppressDefault)
    {
        var outq = new Queue<string>();
        // The fused lane feeds only terminated lines and declines r/R/e, so every record ends in a newline here.
        // An empty Bare write (q settling an owed newline) is no line.
        var engine = new SedEngine(commands, suppressDefault, (text, end) =>
        {
            if (text.Length > 0 || end != SedEnd.Bare) outq.Enqueue(text);
        });
        foreach (var line in input)
        {
            engine.Feed(line);
            while (outq.Count > 0) yield return outq.Dequeue();
            if (engine.Done) yield break;
        }
        engine.Finish();
        while (outq.Count > 0) yield return outq.Dequeue();
    }

    /// <summary>Whole-array convenience (tests and callers that already hold the lines).</summary>
    public static List<string> ProcessLines(string[] inputLines, List<SedCommand> commands, bool suppressDefault)
        => new(Run(inputLines, commands, suppressDefault));
}
