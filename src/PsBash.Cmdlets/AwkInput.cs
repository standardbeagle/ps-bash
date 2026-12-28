using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management.Automation;
using System.Text;
using System.Text.RegularExpressions;

namespace PsBash.Cmdlets;

/// <summary>How the current value of <c>RS</c> separates records.</summary>
internal enum AwkRsKind
{
    /// <summary>The default: a record is a line.</summary>
    Newline,
    /// <summary>Any other single character, taken literally.</summary>
    Char,
    /// <summary><c>RS=""</c>: records are separated by blank lines; blank lines at the start are skipped.</summary>
    Paragraph,
    /// <summary>More than one character: a regular expression (gawk).</summary>
    Regex,
}

/// <summary>The current record separator (<c>AwkMachine.RecordSeparator</c>): asked for each record, since a program may change it.</summary>
internal readonly record struct AwkRs(AwkRsKind Kind, char Char = '\n', Regex? Regex = null)
{
    public static readonly AwkRs Newline = new(AwkRsKind.Newline);
}

/// <summary>
/// One input's LINES cut into records at <c>RS</c>. Every awk input (file, stdin, command) delivers lines; with the
/// default RS a line is the record and passes straight through. Any other RS works on the text: lines are joined, with
/// their newlines, until a separator is complete. The text already joined is kept across a change of RS.
/// </summary>
internal sealed class AwkRecordCutter
{
    // Below this a refill always looks for a separator; above it only once the text has doubled, so one long record
    // with no separator costs O(n), not O(n^2).
    private const int EagerChars = 1 << 16;

    private string _text = "";
    private int _pos;
    private int _lookedAt;
    private readonly StringBuilder _more = new();

    /// <summary>True when no joined text is held: with the default RS the next line is the next record as it is.</summary>
    public bool IsEmpty => _pos >= _text.Length && _more.Length == 0;

    /// <summary>Add one line of the input; <paramref name="terminated"/> is false for a last line without its newline.</summary>
    public void Add(string line, bool terminated)
    {
        _more.Append(line);
        if (terminated) _more.Append('\n');
    }

    /// <summary>
    /// The next record and the separator text after it (<c>RT</c>), or false when the text holds no whole record yet
    /// (<paramref name="atEnd"/> false) or no more records (true). A separator that touches the end of the text may still
    /// grow, so it counts only once more text or the end has come.
    /// </summary>
    public bool TryNext(AwkRs rs, bool atEnd, out string record, out string separator)
    {
        record = separator = "";
        int held = _text.Length - _pos + _more.Length;
        if (!atEnd && held > EagerChars && held < 2 * _lookedAt) return false;
        if (_more.Length > 0)
        {
            _text = _text.Substring(_pos) + _more;
            _pos = 0;
            _more.Clear();
        }
        if (rs.Kind == AwkRsKind.Paragraph)
            while (_pos < _text.Length && _text[_pos] == '\n') _pos++;
        if (_pos >= _text.Length) { _lookedAt = 0; return false; }

        int at = -1, length = 0;
        switch (rs.Kind)
        {
            case AwkRsKind.Newline or AwkRsKind.Char:
                at = _text.IndexOf(rs.Char, _pos);
                length = 1;
                break;
            case AwkRsKind.Paragraph:
                at = _text.IndexOf("\n\n", _pos, StringComparison.Ordinal);
                if (at < 0) break;
                length = 2;
                while (at + length < _text.Length && _text[at + length] == '\n') length++;
                if (at + length == _text.Length && !atEnd) at = -1;
                break;
            case AwkRsKind.Regex:
                var m = rs.Regex!.Match(_text, _pos);
                while (m.Success && m.Length == 0) m = m.NextMatch();
                if (!m.Success || (m.Index + m.Length == _text.Length && !atEnd)) break;
                at = m.Index;
                length = m.Length;
                break;
        }
        if (at < 0)
        {
            if (!atEnd) { _lookedAt = _text.Length - _pos; return false; }
            at = _text.Length;
            length = 0;
            if (rs.Kind == AwkRsKind.Paragraph && _text[^1] == '\n') { at--; length = 1; }
        }
        record = _text.Substring(_pos, at - _pos);
        separator = _text.Substring(at, length);
        _pos = at + length;
        _lookedAt = 0;
        return true;
    }
}

/// <summary>A pull source of input records (one file, stdin, a command, or the whole main input).</summary>
internal interface IAwkRecordSource
{
    /// <summary>The next record at <paramref name="rs"/>, or null at end of input. <paramref name="rt"/> is the separator found (<c>RT</c>).</summary>
    string? Next(AwkRs rs, out string rt);
}

/// <summary>A stream of lines as records.</summary>
internal class AwkLineSource : IAwkRecordSource, IDisposable
{
    private readonly IEnumerator<BashFileSystem.TextLine> _lines;
    private readonly AwkRecordCutter _cutter = new();
    private bool _atEnd;

    public AwkLineSource(IEnumerable<BashFileSystem.TextLine> lines) { _lines = lines.GetEnumerator(); }

    public string? Next(AwkRs rs, out string rt)
    {
        if (rs.Kind == AwkRsKind.Newline && _cutter.IsEmpty)
        {
            bool more = MoveNext();
            rt = more && _lines.Current.HasTrailingNewline ? "\n" : "";
            return more ? _lines.Current.Text : null;
        }
        while (true)
        {
            if (_cutter.TryNext(rs, _atEnd, out var record, out rt)) return record;
            if (_atEnd) return null;
            if (MoveNext()) _cutter.Add(_lines.Current.Text, _lines.Current.HasTrailingNewline);
        }
    }

    private bool MoveNext()
    {
        if (_atEnd) return false;
        if (_lines.MoveNext()) return true;
        _atEnd = true;
        return false;
    }

    public void Dispose() => _lines.Dispose();
}

/// <summary>
/// A stream a <c>getline</c> reads from and <c>close()</c> ends: an open file, a running command, or
/// the shared stdin. Lives from its first <c>getline</c> until <c>close(name)</c> / end of program.
/// </summary>
internal interface IAwkLineStream : IAwkRecordSource
{
    /// <summary>Release the stream. Returns what <c>close()</c> reports: 0 for a file, the exit status for a command.</summary>
    int Close();
}

/// <summary>
/// The main input as a pull source: gawk's walk over <c>ARGV</c>, one input open at a time. The operands are asked for
/// as they are reached, because the program may change <c>ARGV</c> / <c>ARGC</c>: an empty one is skipped, a
/// <c>var=value</c> is assigned at that moment, and when none named an input, stdin is read. <c>onFile</c> fires as
/// each input is entered so the machine can reset FNR and set FILENAME, which is why plain <c>getline</c> crossing a
/// file boundary updates both exactly like the main loop does.
/// </summary>
internal sealed class AwkMainInput : IAwkRecordSource, IDisposable
{
    private readonly Func<int, string?> _operand;
    private readonly Func<string, bool> _assign;
    private readonly Func<string, IAwkRecordSource?> _open;
    private readonly Action<string> _onFile;
    private readonly IAwkRecordSource? _stdin;
    private IAwkRecordSource? _cur;
    private int _next = 1;
    private bool _sawInput;

    /// <param name="operand"><c>ARGV[i]</c>: "" for an element that is empty or gone, null from <c>ARGC</c> on.</param>
    /// <param name="assign">Performs a <c>var=value</c> operand; false when the operand is a file name.</param>
    /// <param name="open">Opens one file operand; null = skip it (a directory).</param>
    /// <param name="onFile">Called with the name when an input starts.</param>
    /// <param name="stdin">Read when no operand named an input.</param>
    public AwkMainInput(Func<int, string?> operand, Func<string, bool> assign, Func<string, IAwkRecordSource?> open,
        Action<string> onFile, IAwkRecordSource? stdin)
    {
        _operand = operand;
        _assign = assign;
        _open = open;
        _onFile = onFile;
        _stdin = stdin;
    }

    public string? Next(AwkRs rs, out string rt)
    {
        while (true)
        {
            if (_cur is not null)
            {
                if (_cur.Next(rs, out rt) is { } record) return record;
                SkipFile();
                continue;
            }
            rt = "";
            if (_operand(_next) is { } operand)
            {
                _next++;
                if (operand.Length == 0 || _assign(operand)) { rs = CurrentRs?.Invoke() ?? rs; continue; }
                _sawInput = true;
                if (_open(operand) is { } input) { _onFile(operand); _cur = input; }
                continue;
            }
            if (_sawInput || _stdin is null) return null;
            _sawInput = true;
            _onFile("-");
            _cur = _stdin;
        }
    }

    /// <summary>The separator now in force: a <c>RS=x</c> operand changes it for the record being asked for.</summary>
    public Func<AwkRs>? CurrentRs { get; set; }

    /// <summary><c>nextfile</c>: leave the current input; the next record comes from the one after it.</summary>
    public void SkipFile()
    {
        if (!ReferenceEquals(_cur, _stdin)) (_cur as IDisposable)?.Dispose();
        _cur = null;
    }

    public void Dispose() => SkipFile();
}

/// <summary>
/// An open input file. Created by <see cref="Open"/>, which reads the first line eagerly so a missing / unreadable
/// operand fails there (the exception is the caller's to report) rather than in the middle of the program.
/// </summary>
internal sealed class AwkFileStream : AwkLineSource, IAwkLineStream
{
    private AwkFileStream(IEnumerable<BashFileSystem.TextLine> lines) : base(lines) { }

    public static AwkFileStream Open(string path)
    {
        // /dev/null is an empty file everywhere (BashFileSystem serves it too, but a directory test
        // must not see it first).
        if (FileSystemHelpers.IsNullDevice(path)) return new AwkFileStream([]);
        var e = BashFileSystem.ReadTextLines(path).GetEnumerator();
        try { return new AwkFileStream(StartedLines(e, e.MoveNext())); }
        catch { e.Dispose(); throw; }
    }

    /// <summary><see cref="Open"/> for a <c>getline &lt; file</c>: null (a return of -1, no message, as gawk) when it cannot be read.</summary>
    public static AwkFileStream? TryOpen(string path)
    {
        if (Directory.Exists(path)) return null;
        try { return Open(path); }
        catch (Exception ex) when (IsReadFailure(ex)) { return null; }
    }

    internal static bool IsReadFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or System.Security.SecurityException;

    private static IEnumerable<BashFileSystem.TextLine> StartedLines(IEnumerator<BashFileSystem.TextLine> e, bool any)
    {
        using (e)
            for (; any; any = e.MoveNext()) yield return e.Current;
    }

    public int Close() { Dispose(); return 0; }
}

/// <summary>A source (stdin / the main input) viewed as a <c>getline &lt;</c> stream. Closing it does not close the source.</summary>
internal sealed class AwkSourceStream : IAwkLineStream
{
    private readonly IAwkRecordSource _src;
    public AwkSourceStream(IAwkRecordSource src) { _src = src; }
    public string? Next(AwkRs rs, out string rt) => _src.Next(rs, out rt);
    public int Close() => 0;
}

/// <summary>
/// A running shell command whose stdout is read line by line (<c>cmd | getline</c>). The command is
/// NOT run to completion first: lines are available as it writes them, and <see cref="Close"/>
/// closes the read end, waits a bounded time for the exit, then kills the tree.
/// </summary>
internal sealed class AwkCommandStream : IAwkLineStream
{
    private static readonly TimeSpan PendingGrace = TimeSpan.FromSeconds(3);

    private readonly SpawnedChild _proc;
    private readonly StreamReader _out;
    private readonly StringBuilder _err = new();
    private readonly Thread _errPump;
    private int _status;
    private bool _closed;

    /// <summary>Where the command's stderr goes when it is closed (the machine sets awk's error stream).</summary>
    public Action<string> WriteStderr { get; set; } = static s => Console.Error.Write(s);

    private AwkCommandStream(SpawnedChild proc)
    {
        _proc = proc;
        _out = proc.StandardOutput;
        var stderr = proc.StandardError!; // Separate mode: stderr is awk's, never merged into the data
        _errPump = new Thread(() =>
        {
            try
            {
                var buf = new char[4096];
                int n;
                while ((n = stderr.Read(buf, 0, buf.Length)) > 0)
                    lock (_err) _err.Append(buf, 0, n);
            }
            catch { /* killed mid-read */ }
        }) { IsBackground = true };
        _errPump.Start();
    }

    /// <summary>Start <paramref name="psi"/> with stdin at EOF and stdout/stderr piped. Null if it cannot start.</summary>
    public static AwkCommandStream? Start(ProcessStartInfo psi)
    {
        Prepare(psi);
        SpawnedChild? proc = null;
        try
        {
            // `cmd | getline` reads the command's stdout only: two pipes, whatever awk's own merge state is.
            proc = ChildStdio.Start(psi, ChildStdioMode.Separate);
            try { proc.StandardInput?.Close(); } catch { /* child never opened it */ }
            return new AwkCommandStream(proc);
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            proc?.Dispose();
            return null;
        }
    }

    internal static void Prepare(ProcessStartInfo psi)
    {
        BashVariableStore.ApplyTo(psi);
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding ??= PsBash.Core.RawBytes.Encoding;
        psi.StandardErrorEncoding ??= PsBash.Core.RawBytes.Encoding;
    }

    private AwkLineSource? _records;

    public string? Next(AwkRs rs, out string rt) => (_records ??= new AwkLineSource(Lines())).Next(rs, out rt);

    /// <summary>The output as it arrives. A line ends at LF; a CR directly before it is dropped (a Windows child ends lines CRLF).</summary>
    private IEnumerable<BashFileSystem.TextLine> Lines()
    {
        while (ReadLine() is { } line) yield return line;
    }

    private BashFileSystem.TextLine? ReadLine()
    {
        if (_closed) return null;
        try
        {
            StringBuilder? sb = null;
            int c;
            while ((c = _out.Read()) >= 0)
            {
                if (c == '\n')
                {
                    if (sb is { Length: > 0 } && sb[^1] == '\r') sb.Length--;
                    return new(sb?.ToString() ?? "", HasTrailingNewline: true);
                }
                (sb ??= new StringBuilder()).Append((char)c);
            }
            return sb is { Length: > 0 } ? new(sb.ToString(), HasTrailingNewline: false) : null;
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            return null; // killed / pipe broken
        }
    }

    /// <summary>Kill the process tree now (host StopProcessing); a blocked read then returns null.</summary>
    public void Kill()
    {
        try { _proc.KillTree(); } catch { /* already gone */ }
    }

    public int Close()
    {
        if (_closed) return _status;
        _closed = true;
        try
        {
            // A command that still has output nobody read is, in gawk, killed by SIGPIPE when the read end
            // closes: close() reports 128+13 = 141. One that merely finishes (its output fits the pipe buffer)
            // reports its own status, so give a command that is about to exit a moment to do so BEFORE the
            // pipe is closed; only a command still running (blocked writing, or never ending) gets 141.
            bool exitedOnItsOwn = _proc.WaitForExit((int)PendingGrace.TotalMilliseconds);
            try { _out.Dispose(); } catch { /* ignore */ }
            if (!exitedOnItsOwn)
            {
                Kill();
                _proc.WaitForExit(2_000);
                _status = 141;
            }
            else _status = _proc.ExitCode;
        }
        catch { _status = -1; }
        _errPump.Join(TimeSpan.FromSeconds(1));
        string err;
        lock (_err) err = _err.ToString();
        if (err.Length > 0) WriteStderr(err.Replace("\r\n", "\n"));
        try { _proc.Dispose(); } catch { /* ignore */ }
        return _status;
    }
}

/// <summary>
/// Runs awk's shell command lines (<c>cmd | getline</c>, <c>system()</c>, <c>print | cmd</c>) through ps-bash ITSELF —
/// the same resolution <c>bash -c</c> uses — so <c>"seq 3" | getline</c> and <c>"date +%s" | getline</c>
/// work on Windows. Fallbacks when no ps-bash executable can be found: <c>sh -c</c> where there is one,
/// else <c>cmd.exe /c</c> on Windows. Tracks every stream it started so <see cref="KillAll"/> (host
/// StopProcessing, from another thread) can end them.
/// </summary>
internal sealed class AwkShell
{
    private readonly PSCmdlet _cmdlet;
    private readonly ConcurrentBag<AwkCommandStream> _streams = new();
    // Every live `print | "cmd"` child until its sink disposes it: a close() waiting for one is no longer in the
    // machine's open outputs, so the stop must reach it from here. A disposed child is forgotten (its process group id
    // may belong to someone else by then).
    private readonly ConcurrentDictionary<SpawnedChild, byte> _pipes = new();
    // Cancelled by KillAll (the cmdlet's StopProcessing): ends a system() / piped command, which has no time limit.
    private readonly CancellationTokenSource _stop = new();

    /// <summary>
    /// Cancelled when the cmdlet stops. Every wait on a command awk started (<c>close()</c> of an output pipe,
    /// <c>system()</c>) waits on its exit OR this token: bash's awk waits for the command as long as it runs, so there is
    /// no time limit, and the stop is what ends the wait.
    /// </summary>
    public CancellationToken StopToken => _stop.Token;
    private string? _exe;
    private bool _exeResolved;

    public AwkShell(PSCmdlet cmdlet) { _cmdlet = cmdlet; }

    /// <summary>Start <paramref name="command"/> for reading; null when it cannot be started.</summary>
    public AwkCommandStream? Start(string command)
    {
        var s = AwkCommandStream.Start(BuildStartInfo(command));
        if (s is not null) _streams.Add(s);
        return s;
    }

    /// <summary>Run <paramref name="command"/> to completion (<c>system()</c>), capturing its output.</summary>
    public BashRuntime.ChildProcessResult Run(string command) =>
        BashRuntime.RunChildProcess(BuildStartInfo(command), BashRuntime.NoTimeLimit, null, _stop.Token, OutputMode());

    /// <summary>
    /// A command whose output goes where awk's does (<c>system()</c>, <c>print | "cmd"</c>) writes its stderr to awk's
    /// fd 2. When awk's stderr is merged into its stdout (<c>awk '...' 2&gt;&amp;1</c>) the command gets ONE pipe for
    /// both, so their order is the order it wrote them (docs/specs/stdio-messaging.md §4). <c>cmd | getline</c> reads
    /// only its stdout, so it never merges.
    /// </summary>
    private ChildStdioMode OutputMode() => new(MergeStderr: StderrMerge.JoinsStdout(_cmdlet));

    /// <summary>
    /// Run <paramref name="command"/> to completion with the contents of <paramref name="inputPath"/> as
    /// its stdin (<c>print | "cmd"</c>), capturing its output. The launcher does not forward a pipe into
    /// a <c>-c</c> command, so the input is attached as a file redirection of the whole command line.
    /// </summary>
    public BashRuntime.ChildProcessResult RunWithInput(string command, string inputPath) =>
        BashRuntime.RunChildProcess(BuildStartInfo(command, inputPath), BashRuntime.NoTimeLimit, null, _stop.Token, OutputMode());

    /// <summary>
    /// Start <paramref name="command"/> for WRITING (<c>print | "cmd"</c>): stdin, stdout and stderr are all
    /// piped, so the caller feeds the command as awk prints and collects its output. The command line is
    /// run as-is by a child ps-bash, which forwards its redirected stdin to the first stdin reader
    /// (compound lists like <c>a; b</c> share it, as in a real shell). Null when it cannot start.
    /// </summary>
    public SpawnedChild? StartPipe(string command)
    {
        if (_stop.IsCancellationRequested) throw new PipelineStoppedException();
        var psi = BuildStartInfo(command);
        psi.CreateNoWindow = true;
        SpawnedChild child;
        try { child = ChildStdio.Start(psi, OutputMode()); }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex)) { return null; }
        _pipes.TryAdd(child, 0);
        // A stop that raced the start: KillAll walked the set before this child was in it.
        if (_stop.IsCancellationRequested) KillTree(child);
        return child;
    }

    /// <summary>The sink disposed <paramref name="child"/>: a later stop must not signal its (reusable) process group.</summary>
    public void ForgetPipe(SpawnedChild child) => _pipes.TryRemove(child, out _);

    /// <summary>
    /// The cmdlet stops (another thread): cancel every wait and end the whole tree of every command awk started —
    /// getline commands, output pipes (also one whose <c>close()</c> is waiting for it) and, through the token,
    /// <c>system()</c>.
    /// </summary>
    public void KillAll()
    {
        _stop.Cancel();
        foreach (var s in _streams) s.Kill();
        foreach (var p in _pipes.Keys) KillTree(p);
    }

    private static void KillTree(SpawnedChild child)
    {
        try { child.KillTree(); } catch { /* exited / disposed */ }
    }

    /// <summary>
    /// <c>cat 'file' | command</c> for a plain command / pipeline (the shape awk programs pipe into:
    /// <c>sort -n</c>, <c>sort | uniq -c</c>, <c>cat &gt;&gt; log</c>). Anything with list operators, groups or
    /// substitutions (<c>a; b</c>, <c>x &amp;&amp; y</c>, <c>(…)</c>) gets the redirection on a brace group
    /// instead — ps-bash feeds a compound command's stdin only to <c>read</c>-style consumers, so the
    /// commands inside such a group may not see the data.
    /// </summary>
    internal static string WithInput(string command, string inputPath)
    {
        string quoted = "'" + inputPath.Replace("'", "'\\''") + "'";
        return IsPlainPipeline(command)
            ? "cat " + quoted + " | " + command
            : "{ " + command + "\n} < " + quoted;
    }

    /// <summary>No unquoted list operator (<c>; &amp; &amp;&amp; ||</c>), group, redirection from a file, newline or substitution.</summary>
    internal static bool IsPlainPipeline(string command)
    {
        bool single = false, dbl = false;
        for (int i = 0; i < command.Length; i++)
        {
            char c = command[i];
            if (single) { if (c == '\'') single = false; continue; }
            if (c == '\\') { i++; continue; }
            if (c == '`') return false;
            if (c == '$' && i + 1 < command.Length && command[i + 1] == '(') return false;
            if (dbl) { if (c == '"') dbl = false; continue; }
            switch (c)
            {
                case '\'': single = true; break;
                case '"': dbl = true; break;
                case ';': case '&': case '(': case ')': case '{': case '}': case '<': case '\n': case '\r':
                    return false;
                case '|':
                    if (i + 1 < command.Length && command[i + 1] == '|') return false;
                    break;
            }
        }
        return !single && !dbl && command.Trim().Length > 0;
    }

    private ProcessStartInfo BuildStartInfo(string command, string? inputPath = null)
    {
        if (!_exeResolved)
        {
            _exe = InvokeBashBashCommand.ResolvePsBashExecutable(_cmdlet);
            _exeResolved = true;
        }

        var psi = new ProcessStartInfo();
        if (!string.IsNullOrEmpty(_exe))
        {
            psi.FileName = _exe;
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(inputPath is null ? command : WithInput(command, inputPath));
        }
        else if (OperatingSystem.IsWindows())
        {
            psi.FileName = "cmd.exe";
            psi.Arguments = "/d /s /c \"" + (inputPath is null ? command : "(" + command + ") < \"" + inputPath + "\"") + "\"";
        }
        else
        {
            psi.FileName = PsBash.Core.Platform.SystemTools.PosixShell;
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(inputPath is null ? command : WithInput(command, inputPath));
        }

        try { SessionDirectory.StartIn(psi, _cmdlet.SessionState, psBash: !string.IsNullOrEmpty(_exe)); }
        catch (SessionDirectory.FolderGoneException ex)
        {
            throw new AwkInterpreter.AwkRuntimeException("fatal: " + ex.Message, SessionDirectory.FolderGoneException.Status);
        }
        return psi;
    }
}
