using System.Diagnostics;
using System.Text;

namespace PsBash.Cmdlets;

// Child processes that are run to their end, with a time limit, or streamed.
public static partial class BashRuntime
{
    /// <summary>
    /// Result of a <see cref="RunChildProcess(string, IReadOnlyList{string}?, System.TimeSpan?)"/>
    /// call: the child's captured stdout/stderr, its exit code, whether the wait
    /// budget elapsed, and whether either captured stream was truncated at the
    /// configured memory ceiling.
    /// </summary>
    public readonly record struct ChildProcessResult(
        int ExitCode,
        string Stdout,
        string Stderr,
        bool TimedOut,
        bool StdoutTruncated = false,
        bool StderrTruncated = false);

    /// <summary>
    /// Safe child-process spawn for cmdlets that shell out to native tools. The
    /// host runspace is single-threaded: a child that hangs (or fills a pipe
    /// buffer while only one stream is drained) blocks the runspace forever,
    /// wedging the host and poisoning every later invocation. This helper enforces
    /// the spawn contract that prevents that:
    /// <list type="bullet">
    /// <item>both stdout and stderr are drained <b>concurrently</b> (no
    /// pipe-buffer deadlock);</item>
    /// <item>the wait is <b>bounded</b> by <paramref name="timeout"/> (default
    /// <c>PSBASH_TIMEOUT</c>s, else 120s);</item>
    /// <item>on timeout the <b>entire process tree</b> is killed so no descendant
    /// lingers, and the call returns with <see cref="ChildProcessResult.TimedOut"/>
    /// = <see langword="true"/> and exit code 124.</item>
    /// </list>
    /// AOT-safe: only <see cref="System.Diagnostics.Process"/> and stream reads,
    /// no <see cref="ScriptBlock"/> / reflection.
    /// </summary>
    public static ChildProcessResult RunChildProcess(
        string fileName, IReadOnlyList<string>? arguments = null, System.TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (arguments is not null)
            foreach (var a in arguments)
                psi.ArgumentList.Add(a);
        return RunChildProcess(psi, timeout);
    }

    /// <summary>
    /// <see cref="RunChildProcess(string, IReadOnlyList{string}?, System.TimeSpan?)"/>
    /// overload taking a caller-prepared <see cref="ProcessStartInfo"/> (for env
    /// vars, working directory, etc.). The redirection + no-shell invariants the
    /// spawn contract requires are forced on regardless of how the caller built it.
    /// </summary>
    public static ChildProcessResult RunChildProcess(ProcessStartInfo startInfo, System.TimeSpan? timeout = null, string? stdinText = null)
        => RunChildProcess(startInfo, timeout, stdinText, CancellationToken.None);

    /// <summary>
    /// No time budget: the wait for USER work (awk <c>system()</c>, sed <c>e</c>, rg, psgit, psav) - a build, a clone or a
    /// transcode may run for hours, and bash never kills a command for taking long. Such a call passes the cmdlet's
    /// <c>StopProcessing</c> token, which is what ends it (Ctrl+C kills the tree). A metadata probe keeps the default budget.
    /// </summary>
    public static readonly System.TimeSpan NoTimeLimit = System.Threading.Timeout.InfiniteTimeSpan;

    /// <summary>
    /// <see cref="RunChildProcess(ProcessStartInfo, System.TimeSpan?, string?)"/> that also ends - the tree killed, exit
    /// status 130 - when <paramref name="stop"/> is cancelled (the cmdlet's <c>StopProcessing</c>). Pass
    /// <see cref="NoTimeLimit"/> for user work.
    /// </summary>
    /// <param name="mode">
    /// <see cref="ChildStdioMode.Merged"/> when the caller's stderr is merged into its stdout (<see cref="StderrMerge.JoinsStdout"/>):
    /// the child gets one pipe for both, and the result's <see cref="ChildProcessResult.Stdout"/> holds both in write order.
    /// </param>
    public static ChildProcessResult RunChildProcess(ProcessStartInfo startInfo, System.TimeSpan? timeout, string? stdinText, CancellationToken stop,
        ChildStdioMode mode = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);

        var budget = timeout ?? GetChildProcessTimeout();

        // A buffered capture never inherits a live stdin a child could block reading.
        using var proc = SpawnRedirected(startInfo, mode with { InheritStdin = false });

        // Hand the child an EOF-closed stdin so it never hangs waiting for input; `stdinText` (a piped-in
        // program or data for a nested `bash -c`) is written first. Written on a worker so a child that
        // never reads cannot block us on a full pipe.
        if (!string.IsNullOrEmpty(stdinText))
        {
            var writer = proc.StandardInput!;
            _ = Task.Run(() =>
            {
                try { writer.Write(stdinText); writer.Flush(); } catch { /* child closed its stdin early */ }
                try { writer.Close(); } catch { }
            });
        }
        else
            try { proc.StandardInput?.Close(); } catch { /* child may not have opened it */ }

        return WaitBuffered(proc, budget, stop);
    }

    /// <summary>
    /// A STREAMING child: its stdout/stderr arrive while it runs (the caller's pipeline thread pumps them, see
    /// <see cref="StreamingChildProcess"/>), its stdin stays open for the caller to feed when
    /// <paramref name="keepStdinOpen"/>, and there is NO time budget — the caller kills the tree on
    /// <c>StopProcessing</c>. For a nested shell (<c>bash script.sh</c>, <c>sh -c make</c>) that must show progress and
    /// may run for hours, which <see cref="RunChildProcess(ProcessStartInfo, System.TimeSpan?, string?, ChildStdioMode)"/> (collect,
    /// then return at exit or kill at the budget) cannot do.
    /// </summary>
    /// <param name="startInfo">The program, its arguments, environment and directory.</param>
    /// <param name="keepStdinOpen">Leave the stdin pipe open for <see cref="StreamingChildProcess.WriteStdin"/>.</param>
    /// <param name="mode">
    /// <see cref="ChildStdioMode.MergeStderr"/>: one pipe for the child's stdout and stderr (the caller's stderr is merged
    /// into its stdout, <see cref="StderrMerge.JoinsStdout"/>). <see cref="ChildStdioMode.InheritStdin"/>: the child reads
    /// the process stdin, as a native program run by PowerShell does.
    /// </param>
    /// <param name="form">How the output becomes records (<see cref="ChildOutputForm"/>).</param>
    public static StreamingChildProcess StartChildProcessStreaming(ProcessStartInfo startInfo, bool keepStdinOpen, ChildStdioMode mode = default,
        ChildOutputForm form = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        return new StreamingChildProcess(SpawnRedirected(startInfo, mode), keepStdinOpen, form);
    }

    /// <summary>
    /// The spawn both child helpers share: exported variables applied, stdout/stderr redirected (output
    /// decoded byte-faithfully) — through ONE pipe when <paramref name="mode"/> merges them — stdin a pipe unless
    /// inherited, and no shell. <see cref="ChildStdio.Start"/> does the spawn; it reads no process folder, so a script
    /// that deleted its own still starts programs, and nothing moves the process to another one for it.
    /// </summary>
    private static SpawnedChild SpawnRedirected(ProcessStartInfo startInfo, ChildStdioMode mode)
    {
        // Bash variables the script exported must reach the child — `export
        // PATH=…` / `export NODE_ENV=…` are the whole point of export. While the
        // store IS the process environment this is a no-op (the child inherits);
        // it is called unconditionally so that moving the store off the process
        // environment is a one-method change rather than an audit of every spawn
        // site. See BashVariableStore.ApplyTo.
        BashVariableStore.ApplyTo(startInfo);

        // Decode the child's output byte-faithfully: valid UTF-8 normally, every invalid byte as an
        // escaped-byte marker (RawBytes), so a native tool's binary output survives the string pipeline.
        // Stdin is a pipe (closed at once by the buffered helper) unless the mode inherits it: a non-interactive
        // capture must never inherit a live stdin that a child could block reading (e.g. ps-bash's no-args REPL,
        // or `sort`/`cat` with no file operand).
        return ChildStdio.Start(startInfo, mode);
    }

    /// <summary>After a tree kill every writer is dead, so the pipes reach EOF at once; this only covers the readers' last chunk.</summary>
    private static readonly System.TimeSpan DrainAfterKill = System.TimeSpan.FromSeconds(2);

    /// <summary>After a normal exit, how long the pipes may stay open (a backgrounded grandchild holding them) before the capture is returned without them.</summary>
    private static readonly System.TimeSpan DrainAfterExit = System.TimeSpan.FromSeconds(5);

    private static ChildProcessResult WaitBuffered(SpawnedChild child, System.TimeSpan budget, CancellationToken stop)
    {
        // Drain BOTH streams concurrently (one, when stderr is merged into stdout). Each drain keeps reading after
        // the capture cap and discards excess text, so a noisy child cannot exhaust memory or block on a full pipe.
        var captureLimit = GetChildCaptureLimitChars();
        var stdoutCapture = new BoundedTextCapture(captureLimit);
        var stderrCapture = new BoundedTextCapture(captureLimit);
        var stdoutDrain = StreamDrain.Start(child.StandardOutput, stdoutCapture);
        var stderrDrain = child.StandardError is { } err ? StreamDrain.Start(err, stderrCapture) : null;

        int waitMs = budget <= System.TimeSpan.Zero
            ? System.Threading.Timeout.Infinite
            : (int)System.Math.Min(budget.TotalMilliseconds, int.MaxValue);

        // The wait is on the process alone (never on a pipe), on this thread, woken by the exit or by `stop`.
        if (!child.WaitForExit(waitMs, stop))
        {
            // Budget elapsed or stop requested: end the WHOLE tree (Job Object / process group - a grandchild whose
            // parent already exited is in it too), then take what the readers still deliver. The drains are bounded
            // and then abandoned: nothing here waits for a pipe to close.
            child.KillTree();
            child.WaitForExit(2_000);
            StreamDrain.JoinAll(DrainAfterKill, stdoutDrain, stderrDrain);
            return new ChildProcessResult(
                stop.IsCancellationRequested ? 130 : 124,
                stdoutCapture.Text,
                stderrCapture.Text,
                TimedOut: true,
                StdoutTruncated: stdoutCapture.Truncated,
                StderrTruncated: stderrCapture.Truncated);
        }

        // The child exited on its own. Its pipes close with it unless something it left running still holds them;
        // that gets a bounded grace, shared by both streams.
        StreamDrain.JoinAll(DrainAfterExit, stdoutDrain, stderrDrain);
        return new ChildProcessResult(
            child.ExitCode,
            stdoutCapture.Text,
            stderrCapture.Text,
            TimedOut: false,
            StdoutTruncated: stdoutCapture.Truncated,
            StderrTruncated: stderrCapture.Truncated);
    }

    private static System.TimeSpan GetChildProcessTimeout()
    {
        var env = Environment.GetEnvironmentVariable("PSBASH_TIMEOUT");
        if (env is not null && int.TryParse(env, out var seconds) && seconds > 0)
            return System.TimeSpan.FromSeconds(seconds);
        return System.TimeSpan.FromSeconds(120);
    }

    private static int GetChildCaptureLimitChars()
    {
        var env = Environment.GetEnvironmentVariable("PSBASH_CHILD_CAPTURE_MAX_CHARS");
        if (env is not null && int.TryParse(env, out var chars) && chars > 0)
            return Math.Max(chars, 1024);
        return 16 * 1024 * 1024;
    }

    private sealed class BoundedTextCapture
    {
        private readonly int _maxChars;
        private readonly object _gate = new();
        private readonly StringBuilder _text = new();

        public BoundedTextCapture(int maxChars)
        {
            _maxChars = maxChars;
        }

        private bool _truncated;

        public bool Truncated
        {
            get
            {
                lock (_gate) return _truncated;
            }
        }

        public string Text
        {
            get
            {
                lock (_gate) return _text.ToString();
            }
        }

        public void Append(char[] buffer, int length)
        {
            if (length <= 0) return;

            lock (_gate)
            {
                var remaining = _maxChars - _text.Length;
                if (remaining <= 0)
                {
                    _truncated = true;
                    return;
                }

                var toAppend = Math.Min(length, remaining);
                _text.Append(buffer, 0, toAppend);
                if (toAppend < length)
                {
                    _truncated = true;
                }
            }
        }
    }

    /// <summary>
    /// A background reader of one child stream. It is only ever JOINED WITH A BOUND and then left behind: a reader
    /// blocked on a pipe that some surviving process still holds ends when that process does, on its own thread.
    /// </summary>
    private sealed class StreamDrain
    {
        private readonly Thread _thread;

        private StreamDrain(Thread thread)
        {
            _thread = thread;
        }

        public static StreamDrain Start(TextReader reader, BoundedTextCapture capture)
        {
            var thread = new Thread(() =>
            {
                var buffer = new char[4096];
                try
                {
                    int read;
                    while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        capture.Append(buffer, read);
                    }
                }
                catch
                {
                    // Process teardown races can close redirected streams while
                    // drains are exiting. Partial output is still useful.
                }
            })
            {
                IsBackground = true,
                Name = "ps-bash child stream drain",
            };
            thread.Start();
            return new StreamDrain(thread);
        }

        /// <summary>Wait for the readers to reach EOF, <paramref name="total"/> at most for all of them together.</summary>
        public static void JoinAll(System.TimeSpan total, params StreamDrain?[] drains)
        {
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            foreach (var drain in drains)
            {
                if (drain is null) continue;
                var left = total - deadline.Elapsed;
                if (left <= System.TimeSpan.Zero || !drain._thread.Join(left)) return;
            }
        }
    }
}
