using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PsBash.Core.Runtime;

namespace PsBash.Host.Runtime;

/// <summary>
/// IWorker implementation backed by an in-process PowerShell SDK runspace.
/// Executes commands against a shared <see cref="SdkRunspace"/> without
/// spawning an external pwsh process.
/// </summary>
public sealed partial class SdkWorker : IWorker, ICompletionWorker
{
    private readonly SdkRunspace _sdkRunspace;
    // Single PowerShell instance bound to the runspace, serialised by _lock.
    // Creating a new ps.Invoke() per call on different PowerShell instances
    // attached to the same runspace produces empty pipeline output — using a
    // persistent instance (same pattern as PwshTestFixture) avoids the issue.
    private readonly PowerShell _ps;

    /// <summary>Test seam: the largest number of undrained output objects the last invocation's
    /// output collection ever held. Bounded (drain-by-removal) rather than O(stream).</summary>
    internal int PeakRetainedOutput { get; private set; }
    private readonly SemaphoreSlim _lock = new(1, 1);
    private int _disposed;

    // Command execution is serialised per HOST by the execution lease in HostServer (env vars and cwd are
    // process-global, so two commands in one process corrupt each other); concurrency comes from running several
    // host processes (executor slots, docs/specs/executor-slots.md). This class only guards its own runspace.

    public Action<string>? OutputCallback { get; set; }

    public bool HasExited => _disposed != 0;

    private readonly ExitTrackingHost _host;

    /// <summary>
    /// This shell's output path for background jobs (docs/specs/background-jobs.md §12): <c>Invoke-BashBackground -Live</c>
    /// finds it as <c>$global:__BashJobOutput</c> and writes the job's output to a channel of it. While a command runs
    /// it is attached to that command's stdout/stderr sinks; between commands it queues (bounded per job).
    /// </summary>
    internal PsBash.Core.Stdio.OutputMux JobOutput { get; } = new();

    private SdkWorker(SdkRunspace runspace)
    {
        _sdkRunspace = runspace;
        _host = runspace.Host;
        _ps = PowerShell.Create();
        _ps.Runspace = runspace.Runspace;
        try { runspace.Runspace.SessionStateProxy.SetVariable("__BashJobOutput", JobOutput); }
        catch (Exception) { /* no live job output: jobs keep their output until collected */ }
    }

    public static SdkWorker Create()
    {
        var runspace = SdkRunspace.Create();
        return new SdkWorker(runspace);
    }

    public async Task<int> ExecuteAsync(
        string command,
        CancellationToken ct = default,
        IReadOnlyList<KeyValuePair<string, string>>? environment = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        var callback = OutputCallback;
        {
            await _lock.WaitAsync(ct);
            try
            {
                // When ct fires mid-command, stop the PS pipeline so RunCommand
                // returns instead of running to completion while holding the host's
                // execution lease. Without this a runaway command holds it forever
                // (Task.Run's ct only affects scheduling, not an in-flight delegate).
                // The command's own token: ct, or the host outgrowing its memory limit
                // (HostMemoryGuard), which stops this command rather than the host.
                using var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var memory = HostMemoryGuard.Watch(cmdCts);
                using var stopReg = cmdCts.Token.Register(() => _ps.Stop());
                var run = Task.Run(() => WithDefaultRunspace(() => RunCommand(command, callback, null, batchOutput: false, environment)), ct);
                // Registered AFTER stopReg so it runs FIRST (cancellation callbacks are LIFO): a Stop()
                // that never returns must not keep the stuck-command backstop from arming.
                using var stuckReg = cmdCts.Token.Register(() => StuckCommandWatchdog.OnCancelled(run, "ExecuteAsync"));
                int exitCode = await run;
                if (!memory.Breached) return exitCode;
                Console.Error.WriteLine(memory.Message);
                return HostMemoryGuard.ExitCode;
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    public async Task<string> QueryAsync(string expression, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        await _lock.WaitAsync(ct);
        try
        {
            // Stop the in-flight pipeline when ct fires so a slow query releases _lock
            // instead of holding it uncancellably — otherwise the NEXT command blocks
            // behind it forever (Task.Run's ct only guards scheduling, not the running
            // delegate). Same pattern ExecuteWithOutputAsync uses.
            using var stopReg = ct.Register(() => _ps.Stop());
            return await Task.Run(() => WithDefaultRunspace(() => RunCommandCollect(expression)), ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Run PowerShell's completion engine against the live runspace. Uses the runspace-scoped
    /// <see cref="CommandCompletion.CompleteInput(string, int, System.Collections.Hashtable)"/>
    /// overload (it reads <see cref="Runspace.DefaultRunspace"/>, which
    /// <see cref="WithDefaultRunspace{T}"/> pins) under the same lock as command execution, so
    /// the runspace is idle when completion runs. Never throws.
    /// </summary>
    async Task<IReadOnlyList<string>> ICompletionWorker.CompleteInputAsync(
        string input, int cursorIndex, CancellationToken ct)
    {
        if (_disposed != 0 || string.IsNullOrEmpty(input))
        {
            return Array.Empty<string>();
        }

        await _lock.WaitAsync(ct);
        try
        {
            return await Task.Run(() => WithDefaultRunspace<IReadOnlyList<string>>(() =>
            {
                try
                {
                    var completion = CommandCompletion.CompleteInput(input, cursorIndex, options: null);
                    var matches = completion.CompletionMatches;
                    if (matches is null || matches.Count == 0)
                    {
                        return Array.Empty<string>();
                    }

                    var results = new List<string>(matches.Count);
                    foreach (var m in matches)
                    {
                        if (!string.IsNullOrEmpty(m.CompletionText))
                        {
                            results.Add(m.CompletionText);
                        }
                    }

                    return results;
                }
                catch (Exception)
                {
                    // Completion is advisory — a parse/discovery failure must never surface.
                    return Array.Empty<string>();
                }
            }), ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    // Used by Connection to pass the callbacks directly (thread-safe — bypasses the shared property).
    // REFACTOR-4: <paramref name="errorOutput"/> is the host's stderr sink; when
    // non-null, every host stderr write (PowerShell error records, parse/runtime
    // exceptions, the emitter's `cmd >&2` rewrite via $Host.UI.WriteErrorLine)
    // routes there instead of the host's detached fd 2.
    internal async Task<int> ExecuteWithOutputAsync(
        string command,
        Action<string>? output,
        Action<string>? errorOutput,
        CancellationToken ct = default,
        IReadOnlyList<KeyValuePair<string, string>>? environment = null,
        PsBash.Core.StdinCursor? stdin = null)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        {
            await _lock.WaitAsync(ct);
            try
            {
                // When ct fires mid-command (e.g. parent-death watcher), stop the PS
                // pipeline so Invoke() returns instead of blocking indefinitely. The
                // command's own token also fires when the host outgrows its memory
                // limit (HostMemoryGuard): that stops THIS command, not the host.
                using var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                using var memory = HostMemoryGuard.Watch(cmdCts);
                using var stopReg = cmdCts.Token.Register(() => _ps.Stop());
                var run = Task.Run(() => WithDefaultRunspace(() => RunCommand(command, output, errorOutput, batchOutput: true, environment, stdin)), ct);
                // After stopReg ⇒ runs first (LIFO); see ExecuteAsync.
                using var stuckReg = cmdCts.Token.Register(() => StuckCommandWatchdog.OnCancelled(run, "command"));
                int exitCode = await run;
                if (!memory.Breached) return exitCode;
                if (errorOutput is not null) errorOutput(memory.Message); else Console.Error.WriteLine(memory.Message);
                return HostMemoryGuard.ExitCode;
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    private T WithDefaultRunspace<T>(Func<T> action)
    {
        var prior = Runspace.DefaultRunspace;
        Runspace.DefaultRunspace = _sdkRunspace.Runspace;
        try
        {
            return action();
        }
        finally
        {
            Runspace.DefaultRunspace = prior;
        }
    }

    private string RunCommandCollect(string expression)
    {
        _ps.Commands.Clear();
        _ps.Streams.Error.Clear();
        // QueryAsync's primary use is ad-hoc value reads (e.g. `(Get-Location).Path`)
        // where the caller wants the .NET object's stringified form, not a formatter
        // table. Keep the simple ToString path here; the formatter wrapping is only
        // needed on ExecuteAsync where output is meant to render as it would in pwsh.
        _ps.AddScript(expression);

        try
        {
            var results = _ps.Invoke();
            return string.Join('\n', results.Select(r => r?.ToString() ?? ""));
        }
        catch (System.Management.Automation.PipelineStoppedException)
        {
            return "";
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _ps.Dispose();
            return _sdkRunspace.DisposeAsync();
        }
        return ValueTask.CompletedTask;
    }
}
