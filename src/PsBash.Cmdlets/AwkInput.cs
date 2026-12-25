using System.Collections.Concurrent;
using System.Diagnostics;
using System.Management.Automation;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>A pull source of input records (the main input, or stdin).</summary>
internal interface IAwkRecordSource
{
    /// <summary>The next record, or null at end of input.</summary>
    string? Next();
}

/// <summary>
/// A stream a <c>getline</c> reads from and <c>close()</c> ends: an open file, a running command, or
/// the shared stdin. Lives from its first <c>getline</c> until <c>close(name)</c> / end of program.
/// </summary>
internal interface IAwkLineStream
{
    string? ReadLine();

    /// <summary>Release the stream. Returns what <c>close()</c> reports: 0 for a file, the exit status for a command.</summary>
    int Close();
}

/// <summary>
/// The main input as a pull source: the file operands in order (or, with none, the buffered stdin
/// records), one <see cref="IEnumerator{T}"/> open at a time. <paramref name="onFile"/> fires as each
/// input is entered so the machine can reset FNR and set FILENAME — which is why plain <c>getline</c>
/// crossing a file boundary updates both exactly like the main loop does.
/// </summary>
internal sealed class AwkMainInput : IAwkRecordSource, IDisposable
{
    private readonly IReadOnlyList<string> _files;
    private readonly Func<string, IEnumerator<string>?> _open;
    private readonly Action<string> _onFile;
    private readonly IReadOnlyList<string>? _stdin;
    private IEnumerator<string>? _cur;
    private int _next;
    private bool _stdinStarted;

    /// <param name="files">File operands; empty means stdin mode.</param>
    /// <param name="open">Opens one operand (reporting its own failure); null = skip it.</param>
    /// <param name="onFile">Called with the file name (empty for stdin) when an input starts.</param>
    /// <param name="stdin">The buffered stdin records (stdin mode only).</param>
    public AwkMainInput(
        IReadOnlyList<string> files, Func<string, IEnumerator<string>?> open, Action<string> onFile,
        IReadOnlyList<string>? stdin)
    {
        _files = files;
        _open = open;
        _onFile = onFile;
        _stdin = stdin;
    }

    public string? Next()
    {
        while (true)
        {
            if (_cur != null)
            {
                if (_cur.MoveNext()) return _cur.Current;
                _cur.Dispose();
                _cur = null;
                continue;
            }

            if (_files.Count == 0)
            {
                if (_stdinStarted || _stdin is null) return null;
                _stdinStarted = true;
                _onFile("");
                _cur = _stdin.GetEnumerator();
                continue;
            }

            if (_next >= _files.Count) return null;
            string file = _files[_next++];
            var e = _open(file);
            if (e is null) continue;
            _onFile(file);
            _cur = e;
        }
    }

    public void Dispose() { _cur?.Dispose(); _cur = null; }
}

/// <summary>A plain list of records as a source (the stdin a file-mode program reads via <c>getline &lt; "-"</c>).</summary>
internal sealed class AwkListSource : IAwkRecordSource
{
    private readonly IReadOnlyList<string> _records;
    private int _i;
    public AwkListSource(IReadOnlyList<string> records) { _records = records; }
    public string? Next() => _i < _records.Count ? _records[_i++] : null;
}

/// <summary>
/// An open input file. Created by <see cref="Open"/>, which reads the first record eagerly so a
/// missing / unreadable / directory operand is a <c>getline</c> return of -1 (no message, as gawk)
/// rather than an exception later.
/// </summary>
internal sealed class AwkFileStream : IAwkLineStream
{
    private readonly IEnumerator<string>? _e;
    private string? _first;

    private AwkFileStream(IEnumerator<string>? e, string? first) { _e = e; _first = first; }

    public static AwkFileStream? Open(string path)
    {
        // /dev/null is an empty file everywhere (BashFileSystem serves it too, but a directory test
        // must not see it first).
        if (FileSystemHelpers.IsNullDevice(path)) return new AwkFileStream(null, null);
        if (Directory.Exists(path)) return null;
        IEnumerator<string>? e = null;
        try
        {
            e = BashFileSystem.ReadLines(path).GetEnumerator();
            string? first = e.MoveNext() ? e.Current : null;
            return new AwkFileStream(first is null ? null : e, first);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or ArgumentException or System.Security.SecurityException)
        {
            e?.Dispose();
            return null;
        }
    }

    public string? ReadLine()
    {
        if (_first is not null) { var f = _first; _first = null; return f; }
        return _e is not null && _e.MoveNext() ? _e.Current : null;
    }

    public int Close() { _e?.Dispose(); return 0; }
}

/// <summary>A source (stdin / the main input) viewed as a <c>getline &lt;</c> stream. Closing it does not close the source.</summary>
internal sealed class AwkSourceStream : IAwkLineStream
{
    private readonly IAwkRecordSource _src;
    public AwkSourceStream(IAwkRecordSource src) { _src = src; }
    public string? ReadLine() => _src.Next();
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

    /// <summary>One line: ends at LF; a CR directly before it is dropped (a Windows child ends lines CRLF).</summary>
    public string? ReadLine()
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
                    if (sb is null) return "";
                    if (sb.Length > 0 && sb[^1] == '\r') sb.Length--;
                    return sb.ToString();
                }
                (sb ??= new StringBuilder()).Append((char)c);
            }
            return sb is { Length: > 0 } ? sb.ToString() : null;
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            return null; // killed / pipe broken
        }
    }

    /// <summary>Kill the process tree now (host StopProcessing); a blocked <see cref="ReadLine"/> then returns null.</summary>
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
