using PsBash.Core;
using PsBash.Core.Parser;
using PsBash.Core.Platform;
using PsBash.Core.Runtime;
using PsBash.Core.Stdio;

namespace PsBash.Host.Runtime;

/// <summary>
/// A background job (<c>cmd &amp;</c>) that runs in its OWN <c>ps-bash-host</c> process (docs/specs/background-jobs.md).
/// Env and cwd are process-global, so a runspace in the parent's process could only share them: the job's
/// assignments leaked into the parent and, in the shared daemon, into other sessions. A private child process
/// has its own copy, exactly as bash's fork does.
/// <para>
/// The shape (<see cref="AsyncResult"/>, <see cref="EndInvoke"/>, <see cref="Streams"/>, <see cref="Stop"/>,
/// <see cref="Dispose"/>) is what <c>Complete-BashBgJob</c> already uses on a PowerShell job, so the module's
/// wait/jobs/kill code treats both the same. Driven from PowerShell (<c>[PsBash.Host.Runtime.BashJobProcess]</c>).
/// </para>
/// </summary>
public sealed class BashJobProcess : IDisposable
{
    private readonly IpcWorker _worker;
    private readonly List<string> _stdout = [];
    private readonly List<string> _stderr = [];
    private readonly Handle _handle = new();
    private readonly CancellationTokenSource _cancel = new();
    private int _disposed;
    // The compound's stdin this job's host reads (the shell's pipe, held for it): let go of when the job is done.
    private PipeHandoff.Lease? _stdin;
    private volatile int _signal; // non-zero once stopped by `kill`; the job's status is then 128 + signal

    private BashJobProcess(IpcWorker worker)
    {
        _worker = worker;
        Pid = worker.OwnedHostPid;
        Streams = new StreamSet(_stderr);
    }

    /// <summary>OS pid of the job's host process — what <c>$!</c> reports.</summary>
    public int Pid { get; }

    /// <summary>Exit status of the body; valid once <see cref="AsyncResult"/> completed.</summary>
    public int Code { get; private set; }

    /// <summary>Mirrors <c>PowerShell.Streams</c> for <c>Complete-BashBgJob</c>.</summary>
    public StreamSet Streams { get; }

    public IAsyncResult AsyncResult => _handle;

    /// <summary>Start the job: spawn a private host and run <paramref name="body"/> in it, after <paramref name="prelude"/>.</summary>
    public static BashJobProcess Start(string prelude, string body, KeyValuePair<string, string>[] environment)
        => Start(prelude, body, environment, null);

    /// <summary>
    /// As <see cref="Start(string, string, KeyValuePair{string, string}[])"/>; with a non-null <paramref name="liveOutput"/>
    /// the job's STDOUT/STDERR frames go to a channel of that mux as they arrive (live, back-pressured: the IPC reader
    /// blocks, so the job host blocks on its socket) instead of being held until the job is collected.
    /// </summary>
    public static BashJobProcess Start(string prelude, string body, KeyValuePair<string, string>[] environment, OutputMux? liveOutput)
        => Start(prelude, body, environment, liveOutput, null);

    /// <summary>
    /// As above; <paramref name="stdin"/> is the compound stdin the job reads (<c>BackgroundJobStdin.ForProcess</c>: the
    /// read end of the shell's pipe, held), or null for end of input. The job's host gets the pipe itself
    /// (<see cref="PipeHandoff"/>) and reads it at the shell's position, as bash's job reads the shell's open pipe:
    /// <c>seq 3 | { cd / &amp;&amp; read a &amp; wait; read b; }</c> gives b=2. This job owns the lease from here, failure
    /// included, and disposes it once the job is done, BEFORE the job reports done, so the shell's next read finds what the
    /// job left. Where the pipe cannot be handed over (macOS) the job reads end of input.
    /// </summary>
    public static BashJobProcess Start(string prelude, string body, KeyValuePair<string, string>[] environment, OutputMux? liveOutput,
        PipeHandoff.Lease? stdin)
    {
        try { return StartOwning(prelude, body, environment, liveOutput, stdin); }
        catch
        {
            stdin?.Dispose();
            throw;
        }
    }

    private static BashJobProcess StartOwning(string prelude, string body, KeyValuePair<string, string>[] environment, OutputMux? liveOutput,
        PipeHandoff.Lease? stdin)
    {
        int max = int.TryParse(Environment.GetEnvironmentVariable("PSBASH_JOBS_MAX"), out var m) && m > 0 ? m : 32;
        if (BackgroundJobTable.Count >= max)
            throw new InvalidOperationException("too many background jobs (PSBASH_JOBS_MAX=" + max + ")");
        var hostPath = Environment.ProcessPath
            ?? throw new HostUnavailableException("cannot locate ps-bash-host to run a background job");
        var worker = JobHostSpares.Take(hostPath);
        var job = new BashJobProcess(worker);
        var command = prelude + "\n" + body;
        if (stdin is not null)
        {
            if (stdin.OfferTo(job.Pid) is { } token)
            {
                job._stdin = stdin;
                command = prelude + "\n" + PsBuild.AdoptJobStdin(token) + "\n" + body;
            }
            else stdin.Dispose();
        }
        if (liveOutput is not null)
        {
            var channel = liveOutput.Open("job " + job.Pid);
            job._channel = channel;
            Func<bool> abandoned = () => job._cancel.IsCancellationRequested;
            worker.OutputCallback = text => channel.Write(1, text, abandoned);
            worker.ErrorCallback = text => channel.Write(2, text, abandoned);
        }
        else
        {
            worker.OutputCallback = line => { lock (job._stdout) job._stdout.Add(line); };
            worker.ErrorCallback = line => { lock (job._stderr) job._stderr.Add(line); };
        }
        BackgroundJobTable.Register(job.Pid, sig => job.Signal(sig));
        _ = job.RunAsync(command, environment);
        job._channel?.MarkStarted();
        return job;
    }

    private OutputChannel? _channel;

    private async Task RunAsync(string command, KeyValuePair<string, string>[] environment)
    {
        try { Code = await _worker.ExecuteAsync(command, _cancel.Token, environment).ConfigureAwait(false); }
        catch (OperationCanceledException) { Code = 128 + (_signal != 0 ? _signal : 15); }
        catch (Exception) when (_signal != 0) { Code = 128 + _signal; }
        catch (Exception ex)
        {
            var message = "bash: background job failed: " + ex.Message + "\n";
            if (_channel is not null) _channel.Write(2, message, () => _cancel.IsCancellationRequested);
            else lock (_stderr) _stderr.Add(message);
            Code = 1;
        }
        finally
        {
            ReleaseStdin();
            _channel?.Close();
            _handle.Complete();
        }
    }

    /// <summary>The job's stdout, in order. Call after the job completed.</summary>
    public string[] EndInvoke(IAsyncResult _)
    {
        lock (_stdout) return [.. _stdout];
    }

    /// <summary>Stop the job and everything it started (kills the host's process tree).</summary>
    public void Stop() => Stop(15);

    /// <summary>The job is stopped (<c>kill -STOP</c>/<c>-TSTP</c>/<c>-TTIN</c>/<c>-TTOU</c>) until a <c>kill -CONT</c>, <c>bg</c> or <c>fg</c>.</summary>
    public bool Stopped { get; private set; }

    /// <summary>
    /// <c>kill -N</c> for this job, as bash's default dispositions treat it: the stop family freezes the job's whole
    /// tree (<see cref="Suspend"/>), CONT resumes it, CHLD/URG/WINCH are ignored, and every other signal ends it with
    /// 128+N (<see cref="Stop(int)"/>). False when a stop or resume reached no process.
    /// </summary>
    public bool Signal(int signal)
    {
        if (PsBash.Core.Platform.OsSignals.IsStopSignal(signal)) return Suspend();
        if (signal == PsBash.Core.Platform.OsSignals.SIGCONT) return Resume();
        if (PsBash.Core.ShellSignals.IgnoredByDefault(signal)) return true;
        Stop(signal);
        return true;
    }

    /// <summary>Freeze the job's host and everything it started. True when it is (now) stopped.</summary>
    public bool Suspend()
    {
        if (_disposed != 0 || _handle.IsCompleted) return false;
        if (Stopped) return true;
        if (!_worker.SuspendOwnedHost(true)) return false;
        Stopped = true;
        return true;
    }

    /// <summary>Thaw a job <see cref="Suspend"/> froze. True when it runs (a job that was not stopped already does).</summary>
    public bool Resume()
    {
        if (!Stopped) return true;
        Stopped = false;
        return _disposed != 0 || _worker.SuspendOwnedHost(false);
    }

    /// <summary>Stop with <paramref name="signal"/> (`kill -s`): the host's whole tree dies, the status is 128 + signal.</summary>
    public void Stop(int signal)
    {
        // A frozen tree is thawed first, so nothing of it is left stopped and holding the job's pipes.
        if (Stopped) Resume();
        _signal = signal;
        try { _cancel.Cancel(); } catch (ObjectDisposedException) { }
        Dispose();
        WaitUntilGone();
    }

    /// <summary>
    /// `kill $!; wait $!; kill -0 $!` must see the job gone: the kill is asynchronous in the OS, so a status
    /// reported before the process is torn down lets a following existence probe still find it (Linux CI).
    /// </summary>
    private void WaitUntilGone()
    {
        try
        {
            using var proc = System.Diagnostics.Process.GetProcessById(Pid);
            proc.WaitForExit(5000);
        }
        catch (ArgumentException) { /* already gone */ }
        catch (InvalidOperationException) { /* already gone */ }
        catch (System.ComponentModel.Win32Exception) { /* cannot open: nothing more to wait on */ }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        BackgroundJobTable.Unregister(Pid);
        try { _cancel.Cancel(); } catch (ObjectDisposedException) { }
        try { _worker.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { /* best effort */ }
        ReleaseStdin();
        _handle.Complete();
    }

    // The job is done with the shell's pipe: the shell takes back what it left (CursorPipe's teardown). Once.
    private void ReleaseStdin() => Interlocked.Exchange(ref _stdin, null)?.Dispose();

    public sealed class StreamSet
    {
        private readonly List<string> _errors;
        internal StreamSet(List<string> errors) => _errors = errors;

        /// <summary>The job's stderr frames, each with its own line terminator.</summary>
        public string[] Error { get { lock (_errors) return [.. _errors]; } }
    }

    private sealed class Handle : IAsyncResult
    {
        private readonly ManualResetEvent _done = new(false);
        public bool IsCompleted => _done.WaitOne(0);
        public WaitHandle AsyncWaitHandle => _done;
        public object? AsyncState => null;
        public bool CompletedSynchronously => false;
        public void Complete() { try { _done.Set(); } catch (ObjectDisposedException) { } }
    }
}
