using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PsBash.Core.Runtime;

namespace PsBash.Host.Runtime;

/// <summary>
/// IWorker implementation backed by an in-process PowerShell SDK runspace.
/// Executes commands against a shared <see cref="SdkRunspace"/> without
/// spawning an external pwsh process.
/// </summary>
public sealed class SdkWorker : IWorker, ICompletionWorker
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

    /// <summary>
    /// A new invocation starts with nothing `readonly`. The Cmdlets assembly is not referenced by the host (it is
    /// loaded into the runspace), so the call goes through reflection and is a no-op until the assembly is loaded.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2075",
        Justification = "Best-effort lookup of a type in an assembly that is loaded into the runspace at run time; if it is trimmed away the call is a no-op.")]
    private static void ClearReadonlyNames()
    {
        try
        {
            AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "PsBash.Cmdlets")
                ?.GetType("PsBash.Cmdlets.BashShellState")
                ?.GetMethod("ClearReadonly")?.Invoke(null, null);
        }
        catch (Exception) { /* best effort: a stale readonly name only makes a later `unset` refuse */ }
    }

    /// <summary>
    /// A command starts at function depth 0 with no local/temp-binding frames (VarFrameStack), whatever an interrupted
    /// earlier command left. Same reflection route as <see cref="ClearReadonlyNames"/>; the runspace is passed because
    /// this thread is not the one the pipeline runs on.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage(
        "Trimming", "IL2075",
        Justification = "Best-effort lookup of a type in an assembly that is loaded into the runspace at run time; if it is trimmed away the call is a no-op.")]
    private static void ResetVarFrames(System.Management.Automation.Runspaces.Runspace runspace)
    {
        try
        {
            AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name == "PsBash.Cmdlets")
                ?.GetType("PsBash.Cmdlets.VarFrameStack")
                ?.GetMethod("ResetFor")?.Invoke(null, new object[] { runspace });
        }
        catch (Exception) { /* best effort: a stale frame only changes what a later `unset` reveals */ }
    }

    /// <param name="batchOutput">
    /// Coalesce stdout into large chunks (S1). Only the IPC path passes true. The
    /// <see cref="OutputCallback"/> path must NOT batch: its documented convention is
    /// ONE CALL PER LINE, and in-process consumers (and tests) index on that granularity —
    /// batching there silently turned N line-callbacks into one multi-line callback. It
    /// would also buy nothing, since that path has no IPC frame to amortize.
    /// </param>
    private int RunCommand(string command, Action<string>? output, Action<string>? errorOutput,
                           bool batchOutput,
                           IReadOnlyList<KeyValuePair<string, string>>? environment = null,
                           PsBash.Core.StdinCursor? stdin = null)
    {
        // R06: reset the process environment to the caller's block BEFORE running.
        // The environment is process-global and shared by every pooled runspace,
        // so this is only safe because the host's execution lease serialises command
        // execution in this process (see the field's comment): no other command
        // is running while we swap the environment. A null block means the caller
        // does not manage the environment (in-process interactive/legacy paths) —
        // leave it untouched for back-compat.
        // A ps-bash this command spawns (nested `bash -c`, awk `"cmd" | getline`, xargs ...) finds this
        // host's execution lease taken, is told "busy" and runs on another executor slot; nothing in
        // the environment marks the nesting (docs/specs/executor-slots.md).
        bool framedLauncherRequest = environment is not null;
        // A shell whose environment is not reset per command (a stateful session, the in-process interactive shell)
        // starts once: bash's own variables are bound before its first command.
        if ((environment is null || StatefulSession) && Interlocked.Exchange(ref s_shellVariablesSeeded, 1) == 0)
        {
            PsBash.Core.ShellVariables.SeedShellStart();
            PsBash.Core.ShellTmp.Fix();
            StartShellClock();
        }
        if (environment is not null)
        {
            // A stateful session owns its environment: the launcher's block only carries PSBASH_*
            // control variables in (compact output, path mode, ...), never wipes `export`s made by an
            // earlier call or replaces PATH.
            if (StatefulSession) ApplyControlEnvironment(environment);
            else
            {
                ResetEnvironment(environment);
                // Before any line of the script: /tmp is where this caller's environment puts it, whatever the script does to TEMP.
                PsBash.Core.ShellTmp.Fix();
                ClearReadonlyNames();
                // A new shell: what the launcher handed over is what it inherited, so all of it is exported.
                PsBash.Core.ShellExports.Reset();
                // ... and bash binds its own variables (IFS, PPID, SHLVL, OPTIND, ...: one table, ShellVariables).
                PsBash.Core.ShellVariables.SeedShellStart();
                // $SECONDS counts from this shell's start, not the warm runspace's load (BashRuntime.Seconds).
                StartShellClock();
            }
            SyncHomeToEnvironment();
        }
        ResetVarFrames(_ps.Runspace);

        _host.Reset();
        _ps.Commands.Clear();
        _ps.Streams.Error.Clear();
        PeakRetainedOutput = 0;
        // The launcher's forwarded stdin: the transpiled script (TranspileWithLauncherStdin) reads it from
        // $global:__BashStdIn; cleared in the finally below so a pooled runspace never keeps a dead cursor.
        if (stdin is not null)
            _sdkRunspace.Runspace.SessionStateProxy.SetVariable("__BashStdIn", stdin);
        _ps.AddScript(command);

        // Forward formatted Out-Default lines to the same callback the output
        // stream uses. PowerShell routes pipeline output that doesn't carry a
        // BashText property — i.e. native cmdlet PSObjects from
        // `Get-PnpDevice | Select FriendlyName, Status` and similar — through
        // Out-Default, which renders objects via the formatter and writes the
        // resulting strings to PSHostUserInterface.Write/WriteLine. Without a
        // forwarder, ExitTrackingHostUI was a no-op and these lines silently
        // vanished, so the user saw nothing where native pwsh would have shown
        // a formatted table. The unified callback below preserves the existing
        // BashText/string streaming path (still routed via DataAdded → callback
        // below) and adds formatter output to the same sink. The host UI's
        // forwarder is cleared in the finally block to avoid leaking state
        // across invocations of the shared runspace.
        // Convention: `line` always carries its own trailing newline.
        // GetOutputText appends one for BashText/string items; FlushFormatBufferCore
        // appends one to each formatter row. Use Console.Write here (not WriteLine)
        // so we don't double-newline BashText output — the visible symptom was
        // `ls` rendering a blank line between every entry.
        Action<string> writeThrough = line =>
        {
            try
            {
                if (output is not null) output(line);
                else Console.Write(line);
            }
            catch
            {
                // Output callback failed (e.g. IPC stream closed). Stop the pipeline
                // rather than letting subsequent calls fire into a broken sink.
                // Use BeginStop, not Stop: this runs on the pipeline's own DataAdded
                // thread, and a synchronous Stop() there self-deadlocks (wedging the
                // the host and hanging the daemon).
                _ps.BeginStop(null, null);
            }
        };

        // S1 (fan-out epic): coalesce stdout so the launcher gets a few large IPC
        // frames instead of one per line — the S0 baseline put that per-line framing
        // at ~1 ms/line, the dominant end-to-end cost, and it is the ONLY lever that
        // reaches a pipeline whose producer we don't own (the fused lane requires
        // every stage to be an allowlisted Invoke-Bash*, so `Get-Foo | grep x` never
        // enters it).
        //
        // FRAMED IPC MODE ONLY, for two independent reasons:
        //  1. Interactive/PTY passes a null sink — bytes go straight to the PTY slave
        //     via Console.Write. No IPC frame to amortize, and interposing a buffer
        //     risks TUI byte-timing fidelity (cursor moves, progress redraws).
        //  2. The OutputCallback path (IWorker.ExecuteAsync, used in-process and by
        //     tests) has a documented ONE CALL PER LINE convention that consumers
        //     index on. Batching there is both useless (no frames) and BREAKING —
        //     it turns N line-callbacks into one multi-line callback. Hence
        //     batchOutput, set true only by ExecuteWithOutputAsync.
        //
        // Kill switch is opt-OUT shaped (PSBASH_NO_BATCH=1) rather than the
        // PSBASH_FUSED=0 spelling used elsewhere, because EnvFlags exposes only
        // IsTruthy; adding an IsFalsy helper is a shared-API change outside this
        // slice's scope.
        var batcher = batchOutput && output is not null
                      && !PsBash.Core.Runtime.EnvFlags.IsTruthy("PSBASH_NO_BATCH")
            ? new OutputBatcher(writeThrough, OutputBatcher.DefaultThresholdChars, OutputBatcher.DefaultDeadline)
            : null;

        // Record boundary on the framed IPC stream is LF on every platform: the launcher's stdout is usually a file
        // or pipe, where bash writes LF (a Windows console renders LF as a newline itself). In-process callers and
        // the interactive PTY keep the platform newline.
        string eol = batchOutput && output is not null ? "\n" : Environment.NewLine;
        Action<string> deliverRaw = batcher is null ? writeThrough : batcher.Append;
        // The shell's own fd 1 moved by exec (`exec >log`): what reaches it goes there (BashFdTable, ShellStdio).
        Action<string> deliver = text => { if (!PsBash.Core.Stdio.ShellStdio.TryDivert(1, text)) deliverRaw(text); };
        _host.HostUI.SetWriteLineForwarder(deliver);

        // REFACTOR-4: stderr sink. Every host stderr write — PowerShell error
        // records, parse/runtime exception text, and the emitter's `cmd >&2`
        // rewrite (which lands here via $Host.UI.WriteErrorLine →
        // ExitTrackingHostUI.WriteErrorLine → the forwarder set below) — routes
        // through this single sink. When errorOutput is null (the in-process
        // IWorker.ExecuteAsync path) we keep the historical Console.Error
        // fallback. Convention: the sink receives EXACT BYTES — every STDERR frame is written raw
        // by the launcher. An error RECORD's bytes come from PsBash.Core.StderrRecord (a line, or
        // no newline at all for `printf x >&2`): deliverErrorBytes. Host text that is a line
        // (exception messages, WriteErrorLine) goes through deliverError, which adds the LF.
        Action<string> deliverErrorRaw = payload =>
        {
            // S1: stdout is batched, stderr is not. Without this flush the two
            // streams would REORDER — buffered stdout would surface after an error
            // written later. Draining stdout first preserves the relative order the
            // unbatched path produced. This is the whole reason the batcher exposes
            // Flush() as well as a size/deadline trigger.
            batcher?.Flush();
            try
            {
                if (errorOutput is not null) errorOutput(payload);
                else Console.Error.Write(payload);
            }
            catch
            {
                // Stderr sink failed (e.g. IPC stream closed). Stop the pipeline
                // rather than firing into a broken sink on every subsequent line.
                // BeginStop (not Stop): a synchronous Stop() on this DataAdded thread
                // self-deadlocks and wedges the host's execution lease.
                _ps.BeginStop(null, null);
            }
        };
        // The shell's own fd 2 moved by exec (`exec 2>log`): what reaches it goes there.
        Action<string> deliverErrorBytes = payload => { if (!PsBash.Core.Stdio.ShellStdio.TryDivert(2, payload)) deliverErrorRaw(payload); };
        Action<string> deliverError = line => deliverErrorBytes(line.EndsWith('\n') ? line : line + "\n");
        _host.HostUI.SetWriteErrorLineForwarder(errorOutput is not null ? deliverError : null);

        // Stream output via DataAdded so results are delivered as they arrive rather
        // than buffering the entire Collection<PSObject> in RAM first.
        var outputCollection = new System.Management.Automation.PSDataCollection<System.Management.Automation.PSObject>();
        // Streaming policy: text-stream items (BashText fast-path strings,
        // typed BashObject CustomControls) deliver immediately as they arrive;
        // raw PSObjects (e.g. native cmdlet output, [PSCustomObject]@{...})
        // are buffered and formatted as a batch at the end of invocation. The
        // batch is flushed when (a) a text item arrives — preserving relative
        // order between formatted blocks and surrounding text; (b) the
        // pipeline ends. Formatting per-item would lose column-width context
        // (the formatter needs to see all rows before computing widths).
        var formatBuffer = new List<PSObject>();
        var outputLock = new object();

        // Render the buffered non-bash PSObjects with PowerShell's own formatting
        // engine (Out-String -Stream) so native cmdlet output gets its registered
        // format.ps1xml views and list/table heuristic — e.g. Test-NetConnection's
        // compact view — exactly like a normal console. Out-String needs the
        // runspace, which is only free at end-of-pipeline; during a mid-stream
        // flush (text interleaved with objects) the runspace is busy, so this
        // returns false and we fall back to the hand-rolled PSObjectFormatter.
        bool TryFormatViaRunspace(List<PSObject> buffer)
        {
            var rs = _ps.Runspace;
            if (rs is null ||
                rs.RunspaceAvailability != System.Management.Automation.Runspaces.RunspaceAvailability.Available)
                return false;
            try
            {
                int width = 200;
                try
                {
                    var w = _host.UI?.RawUI?.BufferSize.Width ?? 0;
                    if (w > 20) width = w;
                }
                catch { /* non-interactive host: keep the 200 default */ }

                using var fmt = System.Management.Automation.PowerShell.Create();
                fmt.Runspace = rs;
                fmt.AddCommand("Out-String")
                   .AddParameter("Stream", true)
                   .AddParameter("Width", width);
                var results = fmt.Invoke(buffer);
                if (fmt.HadErrors) return false;
                foreach (var r in results)
                    deliver((r?.ToString() ?? "") + eol);
                return true;
            }
            catch
            {
                return false;
            }
        }

        // Opt-in: make Format-Styled the default output. When PSBASH_DEFAULT_FORMAT=styled, the
        // buffered raw PSObjects (native cmdlet output, [PSCustomObject]@{…}) are rendered by the
        // Strata-backed Format-Styled cmdlet instead of PowerShell's Out-String formatter. ps-bash's
        // own Invoke-Bash* text output (the BashText fast-path) is untouched — only PowerShell object
        // output is styled. Unset/any other value → stock formatting, so golden/differential suites
        // (which never set it) are unaffected. Read at each flush, not when the invocation starts, so
        // `export PSBASH_DEFAULT_FORMAT=styled; cmd` styles cmd's output; a prefix assignment
        // (`PSBASH_DEFAULT_FORMAT=styled cmd`) is restored before the end-of-pipeline flush and does not.
        string? StyledMode() => Environment.GetEnvironmentVariable("PSBASH_DEFAULT_FORMAT")?.Trim();
        bool StyledDefault(string? mode) =>
            string.Equals(mode, "styled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mode, "interactive", StringComparison.OrdinalIgnoreCase);
        // `interactive` upgrades the default to the full-screen Show-Styled viewer, but only with a
        // real terminal — under `-c`/pipe/SDK (redirected) it degrades to the static styled string so
        // non-interactive output is never a blocking full-screen UI.
        bool InteractiveDefault(string? mode) =>
            string.Equals(mode, "interactive", StringComparison.OrdinalIgnoreCase) &&
            !Console.IsOutputRedirected && !Console.IsInputRedirected;

        // Render the buffer via Format-Styled (one ANSI string). Like TryFormatViaRunspace this
        // needs the runspace free (end-of-pipeline); a mid-stream flush returns false and falls
        // back to the stock path so interleaved text/object ordering is preserved.
        bool TryFormatViaStyled(List<PSObject> buffer)
        {
            var rs = _ps.Runspace;
            if (rs is null ||
                rs.RunspaceAvailability != System.Management.Automation.Runspaces.RunspaceAvailability.Available)
                return false;
            try
            {
                using var fmt = System.Management.Automation.PowerShell.Create();
                fmt.Runspace = rs;
                fmt.AddCommand("Format-Styled");
                var results = fmt.Invoke(buffer);
                if (fmt.HadErrors) return false;
                foreach (var r in results)
                    deliver((r?.ToString() ?? "") + eol);
                return true;
            }
            catch
            {
                // Styling failed (e.g. Format-Styled unavailable in a stripped build). Fall back to
                // stock formatting so the user still sees their data rather than losing it.
                return false;
            }
        }

        // Render the buffer with the interactive Show-Styled viewer. It writes its full-screen frames
        // straight to the host Console (the live PTY slave in `-i`) and blocks until the user quits,
        // so there is nothing to deliver. Only fires at end-of-pipeline (runspace free); a mid-stream
        // flush returns false so a full-screen viewer never interrupts interleaved text.
        bool TryShowInteractive(List<PSObject> buffer)
        {
            var rs = _ps.Runspace;
            if (rs is null ||
                rs.RunspaceAvailability != System.Management.Automation.Runspaces.RunspaceAvailability.Available)
                return false;
            try
            {
                using var viewer = System.Management.Automation.PowerShell.Create();
                viewer.Runspace = rs;
                viewer.AddCommand("Show-Styled");
                viewer.Invoke(buffer);
                return !viewer.HadErrors;
            }
            catch
            {
                return false;
            }
        }

        void FlushFormatBufferCore()
        {
            if (formatBuffer.Count == 0) return;

            var mode = StyledMode();
            if (InteractiveDefault(mode) && TryShowInteractive(formatBuffer))
            {
                formatBuffer.Clear();
                return;
            }

            if (StyledDefault(mode) && TryFormatViaStyled(formatBuffer))
            {
                formatBuffer.Clear();
                return;
            }

            if (TryFormatViaRunspace(formatBuffer))
            {
                formatBuffer.Clear();
                return;
            }

            try
            {
                foreach (var fline in PSObjectFormatter.FormatAsTable(formatBuffer))
                    deliver(fline + eol);
            }
            catch (Exception ex)
            {
                // Defensive: a formatter exception must not blow up the
                // worker. Log and continue with raw ToString fallback so the
                // user still sees something rather than silent loss.
                deliverError($"ps-bash: formatter error: {ex.Message}");
                foreach (var raw in formatBuffer)
                    deliver((raw?.ToString() ?? "") + eol);
            }
            formatBuffer.Clear();
        }

        void ProcessItemCore(PSObject? item)
        {
            if (IsTextStreamItem(item))
            {
                FlushFormatBufferCore();
                var line = GetOutputText(item, eol);
                deliver(line);
            }
            else
            {
                formatBuffer.Add(item!);
            }
        }

        // Drain by REMOVING: ReadAll() hands back everything queued and empties the collection, so
        // it never retains more than what arrived since the last drain. The old index-walk
        // (col[processedOutputCount]) left every output object of the invocation referenced until
        // Invoke returned. Retained output is now bounded by the batcher (32 KB) + formatBuffer.
        void DrainOutputCollectionCore(System.Management.Automation.PSDataCollection<System.Management.Automation.PSObject> col)
        {
            if (col.Count > PeakRetainedOutput) PeakRetainedOutput = col.Count;
            if (col.Count == 0) return;
            foreach (var item in col.ReadAll())
                ProcessItemCore(item);
        }

        outputCollection.DataAdded += (sender, e) =>
        {
            var col = (System.Management.Automation.PSDataCollection<System.Management.Automation.PSObject>)sender!;
            lock (outputLock)
            {
                DrainOutputCollectionCore(col);
            }
        };

        // Error records stream INLINE, like stdout — not after the run. A cmdlet
        // diagnostic (FileSystemHelpers.WriteBashError) is an ErrorRecord only, so
        // PowerShell redirection decides its fate: `2>$null` discards it before it
        // reaches this collection, `2>&1` merges it into output. Delivering here
        // (under outputLock, flushing pending formatter output first) keeps it in
        // order with the stdout around it; deliverError flushes the batcher.
        var errorStream = _ps.Streams.Error;
        // Same remove-as-you-drain discipline as stdout. The post-run command-not-found check needs
        // the LAST record, so remember it as it is delivered instead of re-reading the collection.
        System.Management.Automation.ErrorRecord? lastErrorRecord = null;
        // A parameter-binding error fails its statement before any cmdlet runs, so nothing set the status: the shell
        // saw $? = 0. Its record reaches this stream synchronously, before the next statement, so the status is set
        // here (UsageErrors.BindingFailure). The handler runs on the pipeline thread, where SessionStateProxy refuses
        // calls; the session's variable table, taken now while the runspace is idle, does not.
        var sessionVariables = _ps.Runspace.SessionStateProxy.PSVariable;
        void DrainErrorStreamCore()
        {
            if (errorStream.Count == 0) return;
            foreach (var record in errorStream.ReadAll())
            {
                lastErrorRecord = record;
                FlushFormatBufferCore();
                string text = record.ToString();
                if (record.Exception is System.Management.Automation.ParameterBindingException binding)
                {
                    var (message, status) = PsBash.Core.UsageErrors.BindingFailure(
                        record.InvocationInfo?.MyCommand?.Name ?? binding.CommandInvocation?.MyCommand?.Name,
                        binding.ErrorId, binding.ParameterName, text);
                    text = message;
                    try { sessionVariables.Set("global:LASTEXITCODE", status); }
                    catch (Exception) { /* the runspace is closing: no later statement reads it */ }
                }
                // The record's exact bytes: a line, or — `printf x >&2` — no newline at all
                // (PsBash.Core.StderrRecord, the rule `2> f` and `2>&1` share).
                deliverErrorBytes(PsBash.Core.StderrRecord.Payload(text, record.TargetObject));
            }
        }
        EventHandler<System.Management.Automation.DataAddedEventArgs> onErrorAdded = (_, _) =>
        {
            lock (outputLock)
            {
                DrainErrorStreamCore();
            }
        };
        errorStream.DataAdded += onErrorAdded;

        // `echo a &` as a script's last command: the job's buffered output goes to this command's sinks
        // (Complete-BashBgJobsAtExit). Its own PowerShell instance, so the script's HadErrors, error records and
        // $LASTEXITCODE that decide the exit status below are left as the script left them.
        void EmitBackgroundJobsAtExit()
        {
            try
            {
                if (_ps.Runspace.SessionStateProxy.GetVariable("BashBgLastPid") is null) return; // never used `&`
                using var harvest = PowerShell.Create();
                harvest.Runspace = _ps.Runspace;
                harvest.AddScript("$__psbash_hx = $global:LASTEXITCODE; try { if (Get-Command Complete-BashBgJobsAtExit -ErrorAction Ignore) { Complete-BashBgJobsAtExit } } finally { $global:LASTEXITCODE = $__psbash_hx }");
                var jobErrors = harvest.Streams.Error;
                EventHandler<System.Management.Automation.DataAddedEventArgs> onJobError = (_, _) =>
                {
                    lock (outputLock)
                    {
                        foreach (var record in jobErrors.ReadAll())
                        {
                            FlushFormatBufferCore();
                            deliverErrorBytes(PsBash.Core.StderrRecord.Payload(record.ToString(), record.TargetObject));
                        }
                    }
                };
                jobErrors.DataAdded += onJobError;
                try { harvest.Invoke(null, outputCollection); }
                finally { jobErrors.DataAdded -= onJobError; }
            }
            catch
            {
                // Advisory: the script's own result stands.
            }
        }

        // Cmdlets that write Console.Error directly (a nested `bash -c`'s stderr, awk's "/dev/stderr", `time`'s
        // report) reached the host's own detached fd 2 and vanished. While this command runs, Console.Error is its
        // stderr sink. Safe for the same reason as the environment swap above: the execution lease serialises
        // commands in this process.
        var priorConsoleError = Console.Error;
        if (errorOutput is not null) Console.SetError(new SinkTextWriter(deliverErrorBytes));

        // Background jobs of this shell write to this command's stdout/stderr while it runs, live and in arrival order
        // with its own output: through the same batcher (stdout) and stderr path, under the same lock the foreground's
        // records take, so a job's text never lands inside a foreground record and IPC frames are only ever written
        // by the connection's single output queue. Output a job queued between commands is delivered first.
        JobOutput.Attach((fd, text) =>
        {
            // Raw: a job is not the foreground command, so the descriptors the foreground has registered for its own
            // redirections (BashFdTable) are not the job's.
            lock (outputLock)
            {
                if (fd == 1) deliverRaw(text);
                else deliverErrorRaw(text);
            }
        }, eol);
        // The shell's ORIGINAL stdout / stderr for a descriptor that copies one (`exec 3>&1; x=$(echo a >&3)`).
        PsBash.Core.Stdio.ShellStdio.Terminal = (fd, text) =>
        {
            lock (outputLock)
            {
                if (fd == 1) deliverRaw(text);
                else deliverErrorRaw(text);
            }
        };

        // This command is the shell a signal sent to this host's pid (`$$`) reaches (ShellSignals, background-jobs.md
        // §13): a trapped one waits for its next statement boundary, an untrapped one ends it with 128+N, as the same
        // stop `kill $$` makes (SetShouldExit, then the pipeline stops). Never the host.
        var signalRunspace = _sdkRunspace.Runspace.InstanceId;
        PsBash.Core.ShellSignals.BeginCommand(signalRunspace, status =>
        {
            _host.SetShouldExit(status);
            try { _ps.BeginStop(null, null); }
            catch (Exception) { /* already stopping or finished */ }
        });

        try
        {
            try
            {
                _ps.Invoke(null, outputCollection);
                // A launcher request (not a stateful session) runs in a runspace discarded after it, which stops its
                // background jobs: their output is emitted first, as a bash job's reaches the shell's stdout.
                if (framedLauncherRequest && !StatefulSession && _ps.InvocationStateInfo.State != System.Management.Automation.PSInvocationState.Stopped)
                    EmitBackgroundJobsAtExit();
            }
            catch (System.Management.Automation.PipelineStoppedException)
            {
                // A stop the script itself asked for (`kill $$`: the cmdlet records 128+signal via
                // SetShouldExit, then stops the pipeline) carries its status; any other stop is the
                // SIGINT convention.
                return _host.ShouldExit ? _host.ExitCode : RecordInterrupted();
            }
            catch (System.Management.Automation.ExitException ex)
            {
                // Defensive: ExitException may be thrown in some PS SDK configurations.
                _ps.Commands.Clear();
                return UnwrapExitCode(ex.Argument);
            }
            catch (System.Management.Automation.ParseException ex)
            {
                // The script never started (PowerShell parses all of it first), so there is
                // no partial output to explain. Say why on stderr and use bash's
                // syntax-error status (2) — the launcher's own bash ParseException path
                // already does — so a caller can tell "never ran" from a command failing.
                deliverError($"ps-bash: parse error: {ex.Message}");
                _ps.Commands.Clear();
                return 2;
            }
            catch (System.Management.Automation.RuntimeException ex)
            {
                // A parameter error the script already wrote to its error stream (so `2>/dev/null` applied).
                bool reported = ex.ErrorRecord?.Exception?.Data["psbash.reported"] is true
                    || ex.InnerException?.Data["psbash.reported"] is true;
                if (!reported) deliverError(ErrorLine(ex.Message));
                _ps.Commands.Clear();
                // The expansion error carries bash's status (127 for ${x?} / unbound variable, 1 for a bad substitution).
                int paramStatus = ex.ErrorRecord?.Exception?.Data["psbash.exitcode"] as int?
                    ?? ex.InnerException?.Data["psbash.exitcode"] as int? ?? 1;
                // 127 is the `-c` status; a script file or stdin exits 1 for the same error.
                if (paramStatus == 127 && Environment.GetEnvironmentVariable("PSBASH_DASH_C") != "1")
                    paramStatus = 1;
                return paramStatus;
            }

            // DataAdded can lag the synchronous Invoke() return for the final
            // item. Drain the collection by count before the exit sentinel so
            // single-output commands like `pwd` cannot disappear.
            lock (outputLock)
            {
                DrainOutputCollectionCore(outputCollection);
                FlushFormatBufferCore();
                // Same lag guard for records the DataAdded handler has not seen.
                DrainErrorStreamCore();
            }

            // Map PowerShell terminating errors that mirror bash exit codes:
            //   - CommandNotFoundException → 127 (bash command-not-found)
            // Detection rules — narrow to avoid catching framework-internal
            // CommandNotFound exceptions from module auto-loading, try/catch
            // probes, completion lookups, etc:
            //   1) The pipeline must have surfaced errors at all
            //      (_ps.HadErrors). Internally-swallowed CommandNotFound
            //      records still hit Streams.Error but don't flip HadErrors.
            //   2) The LAST record in Streams.Error must be the
            //      CommandNotFoundException, so a script that throws then
            //      recovers + writes a different error still returns the
            //      script's chosen exit code (or 0).
            // Every error record has already been delivered inline (see
            // DrainErrorStreamCore), so diagnostics surface even when the
            // script exits 0.
            bool sawCommandNotFoundAsLastError = false;
            if (_ps.HadErrors && lastErrorRecord is not null)
            {
                var last = lastErrorRecord;
                if (last.CategoryInfo?.Reason == "CommandNotFoundException"
                    || last.Exception is System.Management.Automation.CommandNotFoundException)
                {
                    sawCommandNotFoundAsLastError = true;
                }
            }

            // exit N calls PSHost.SetShouldExit(N) — check before processing output.
            if (_host.ShouldExit)
            {
                _ps.Commands.Clear();
                return _host.ExitCode;
            }

            if (_ps.InvocationStateInfo.State == System.Management.Automation.PSInvocationState.Stopped)
                return RecordInterrupted();

            // Match shell launcher semantics: use $LASTEXITCODE, not HadErrors.
            // HadErrors fires on Write-Error even with -ErrorAction SilentlyContinue;
            // $LASTEXITCODE only changes when an external command or explicit `exit N` runs.
            var lec = _ps.Runspace.SessionStateProxy.GetVariable("LASTEXITCODE");
            if (lec is System.Management.Automation.PSObject lecPso) lec = lecPso.BaseObject;
            int finalExit = lec switch
            {
                int i => i,
                long l => (int)l,
                _ => 0,
            };
            // bash: `nonexistent_command` → exit 127. PowerShell's
            // CommandNotFoundException does not set $LASTEXITCODE on its own
            // (it's a terminating .NET exception, not an external-process exit
            // code). Surface a 127 only when no real exit code was set, so a
            // user `exit 5` after a typo still propagates 5.
            if (sawCommandNotFoundAsLastError && finalExit == 0)
                finalExit = 127;
            return finalExit;
        }
        finally
        {
            PsBash.Core.ShellSignals.EndCommand(signalRunspace);

            // Jobs still running queue from here on (bounded per job; see OutputMux): this command's sinks go away.
            JobOutput.Detach();

            // S1: flush before anything else. RunCommand has many exit paths (130,
            // ExitException, parse error, command-not-found 127, $LASTEXITCODE), and
            // the caller writes the EXIT sentinel as soon as we return — buffered
            // bytes not drained here would arrive after it, or never. Dispose()
            // flushes then stops the deadline timer, so this one call covers every
            // return path including the exceptional ones.
            batcher?.Dispose();

            // _ps (and its Streams.Error) is reused by the next invocation, which
            // subscribes its own handler — drop this run's.
            errorStream.DataAdded -= onErrorAdded;

            // Detach the forwarders so a stray Out-Default / WriteErrorLine call
            // from another worker invocation can't leak into a previous caller's
            // output sink.
            _host.HostUI.SetWriteLineForwarder(null);
            _host.HostUI.SetWriteErrorLineForwarder(null);
            PsBash.Core.Stdio.ShellStdio.Terminal = null;
            if (errorOutput is not null) Console.SetError(priorConsoleError);

            if (stdin is not null)
            {
                try { _sdkRunspace.Runspace.SessionStateProxy.SetVariable("__BashStdIn", null); }
                catch { /* runspace already closed */ }
            }

            if (framedLauncherRequest)
            {
                // The invocation preamble moved the PROCESS cwd into the caller's directory; a
                // persistent (daemon / executor slot) host must not keep that directory open, or
                // on Windows the caller cannot delete or rename it after the command finishes.
                try { Environment.CurrentDirectory = PsBash.Core.HostTempPath.Get(); } catch { /* best effort */ }
            }
        }
    }

    private static string GetOutputText(PSObject? item, string eol)
    {
        if (item is null)
            return "";

        // THE record → bytes rule (PsBash.Core.StdoutRecord, shared with every cmdlet-side reader through
        // BashRuntime.RecordBytes; the host has no compile-time reference to the cmdlets): a plain record is its text
        // plus the boundary, even when the text already ends in a newline.
        var bashText = item.Properties["BashText"]?.Value;
        if (bashText is not null)
        {
            bool exact = item.Properties[PsBash.Core.StdoutRecord.ExactBytesProperty]?.Value is true;
            int beside = item.Properties[PsBash.Core.StdoutRecord.BesideProperty]?.Value is int b ? b : 0;
            return PsBash.Core.StdoutRecord.Written(bashText.ToString() ?? "", exact, beside, eol);
        }

        if (item.BaseObject is System.Management.Automation.ErrorRecord record)
            return record.ToString() + eol;
        return PsBash.Core.StdoutRecord.Bytes(item.BaseObject is string s ? s : item.ToString(), exact: false, eol);
    }

    /// <summary>
    /// True for items that should bypass the formatter and stream directly.
    /// Plain strings (the New-BashObject fast path) and BashText-bearing
    /// PSCustomObjects (the slow path with PsBash.Format.ps1xml CustomControl)
    /// are already in render-ready form. Everything else — native cmdlet
    /// output, bare [PSCustomObject]@{...} from a script — needs the
    /// table-formatter pass to gain column layout.
    /// </summary>
    private static bool IsTextStreamItem(PSObject? item)
    {
        if (item is null) return true;
        if (item.BaseObject is string) return true;
        // A diagnostic merged into stdout (`cmd 2>&1`) is one line of text, as in
        // bash — not an object for the table formatter.
        if (item.BaseObject is System.Management.Automation.ErrorRecord) return true;
        if (item.Properties["BashText"] is not null) return true;
        return false;
    }

    /// <summary>
    /// True for a durable named session's host (set once at startup): the environment and cwd persist
    /// between commands instead of being reset to the launcher's. See <see cref="ApplyControlEnvironment"/>.
    /// </summary>
    internal static bool StatefulSession { get; set; }

    private static int s_shellVariablesSeeded;

    /// <summary>
    /// Stateful hosts take only the launcher's <c>PSBASH_*</c> control variables (set, never removed),
    /// minus the host-nesting markers, which the host owns.
    /// </summary>
    private static void ApplyControlEnvironment(IReadOnlyList<KeyValuePair<string, string>> environment)
    {
        foreach (var entry in environment)
        {
            if (!entry.Key.StartsWith("PSBASH_", StringComparison.Ordinal)) continue;
            // Through the shell's store: a stateful session keeps its variables, exact values included, between commands.
            PsBash.Core.ProcessScalars.Set(entry.Key, entry.Value);
        }
    }

    /// <summary>
    /// R06: replace the process environment with EXACTLY <paramref name="environment"/>.
    /// Every variable currently set that is not in the block is removed, so a var
    /// unset in the launcher reads as unset here, and every entry in the block is
    /// set to the launcher's value (empty string is set-to-empty, distinct from
    /// absent). Must be called while holding the host's execution lease — the
    /// environment is process-global and pooled runspaces share it.
    /// </summary>
    /// <summary>A new shell starts in this (warm) runspace: <c>$SECONDS</c> counts from now (ShellVariables.ShellStartGlobal).</summary>
    private void StartShellClock()
    {
        var variables = _ps.Runspace.SessionStateProxy.PSVariable;
        variables.Set("global:" + PsBash.Core.ShellVariables.ShellStartGlobal, DateTime.UtcNow);
        variables.Remove("global:" + PsBash.Core.ShellVariables.SecondsClockGlobal);
    }

    private static void ResetEnvironment(IReadOnlyList<KeyValuePair<string, string>> environment)
    {
        // R06: variable names are case-insensitive on Windows, so compare the
        // keep-set the same way the OS does. An Ordinal set makes a launcher
        // entry whose casing differs from the daemon's existing instance look
        // stale, and the sweep below then deletes the value just set.
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        // Snapshot the current environment once (already required to find stale vars), then only call the
        // setter for entries whose value actually differs (or carries an escaped-byte marker that ProcessScalars
        // must keep beside the environment). A warm host serves back-to-back commands from the same launcher
        // environment, so nearly all values match and the per-var P/Invoke round-trips disappear from the `-c`
        // critical path.
        var current = new Dictionary<string, string?>(comparer);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            if (e.Key is string name)
                current[name] = e.Value as string;
        }
        var keep = new HashSet<string>(environment.Count, comparer);
        // An exact value kept beside the environment (ProcessScalars) belongs to the previous command. The block's own
        // values go in through it: a background job's host gets the shell's scalars this way (BashStateSnapshot), and
        // `s=$'\xff'; { t=$s; ...; } &` read U+FFFD for t's value there.
        PsBash.Core.ProcessScalars.Forget();
        foreach (var entry in environment)
        {
            keep.Add(entry.Key);
            if (!current.TryGetValue(entry.Key, out var existing)
                || !string.Equals(existing, entry.Value, StringComparison.Ordinal)
                || PsBash.Core.RawBytes.ContainsMarker(entry.Value))
            {
                PsBash.Core.ProcessScalars.Set(entry.Key, entry.Value);
            }
        }

        // Remove anything not in the launcher block (vars written by an earlier
        // invocation such as `export Y=leak`, and host-only vars the launcher
        // never saw).
        foreach (var name in current.Keys)
        {
            if (!keep.Contains(name))
                Environment.SetEnvironmentVariable(name, null);
        }
    }

    /// <summary>
    /// R06: point this runspace's <c>$HOME</c> and the FileSystem provider's <c>~</c> at the
    /// launcher's home. Both are captured when the runspace is CREATED — from the daemon's
    /// environment, not the launcher's — and the emitter maps bash <c>$HOME</c> / <c>~</c> to
    /// them, so a launcher with its own HOME (a sandboxed agent, a test) read the home of
    /// whoever started the daemon. Same source PowerShell itself uses: HOME on Unix,
    /// USERPROFILE on Windows. Call after <see cref="ResetEnvironment"/>.
    /// </summary>
    private void SyncHomeToEnvironment()
    {
        var home = Environment.GetEnvironmentVariable(OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME");
        // No HOME in the launcher's environment: bash's `~` is then the account's home folder. Never leave what the caller
        // before this one had.
        // A relative USERPROFILE names no profile folder. HOME elsewhere is bash's own variable: used as it is.
        if (string.IsNullOrEmpty(home) || OperatingSystem.IsWindows() && !Path.IsPathFullyQualified(home))
            home = PsBash.Core.Platform.AccountNames.CurrentHomeFolder();
        // An account the system does not know: no home at all, and `~` is then an error (PsBuild.Home).
        home ??= "";
        // $HOME (bash `$HOME`, `~`) holds the script-visible shell form, C:/Users/x (docs/specs/paths.md);
        // the provider's Home (PowerShell's own `~`) stays native.
        var shellHome = PsBash.Core.BashPath.ToShell(home);
        var proxy = _sdkRunspace.Runspace.SessionStateProxy;
        if (string.Equals(proxy.GetVariable("HOME") as string, shellHome, StringComparison.Ordinal)) return;

        proxy.Provider.GetOne("FileSystem").Home = home;
        // $HOME is ReadOnly+AllScope: only -Force can replace it.
        // By type, not by the module-qualified name, which makes the engine import Microsoft.PowerShell.Utility
        // when the session did not load it as a module; under load that import can fail (see PsEmitter, HOME=).
        _ps.AddCommand(new System.Management.Automation.CmdletInfo("Set-Variable", typeof(Microsoft.PowerShell.Commands.SetVariableCommand)))
            .AddParameter("Name", "HOME").AddParameter("Value", shellHome)
            .AddParameter("Option", System.Management.Automation.ScopedItemOptions.ReadOnly
                                    | System.Management.Automation.ScopedItemOptions.AllScope)
            .AddParameter("Scope", "Global").AddParameter("Force", true);
        _ps.Invoke();
        _ps.Commands.Clear();
    }

    /// <summary>
    /// The stderr line for an error that ended the script: one <c>ps-bash: </c> prefix. Emitted code that throws its own
    /// message may carry it already. REGRESSION: that printed "ps-bash: ps-bash: ...".
    /// </summary>
    internal static string ErrorLine(string message)
        => message.StartsWith("ps-bash:", StringComparison.Ordinal) ? message : "ps-bash: " + message;

    private static int UnwrapExitCode(object? arg)
    {
        if (arg is System.Management.Automation.PSObject pso) arg = pso.BaseObject;
        if (arg is int code) return code;
        if (arg is long l) return (int)l;
        if (arg != null && int.TryParse(arg.ToString(), out int n)) return n;
        return 0;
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

    /// <summary>
    /// A pipeline stopped by Ctrl+C ends with status 130 (128 + SIGINT), and that is <c>$?</c> for the next command
    /// too: the stop interrupted whatever would have set <c>$LASTEXITCODE</c>, so it is set here (the REPL reads it).
    /// </summary>
    private int RecordInterrupted()
    {
        const int Interrupted = 130;
        try { _ps.Runspace.SessionStateProxy.SetVariable("global:LASTEXITCODE", Interrupted); }
        catch (Exception) { /* the runspace is closing: nothing reads it */ }
        return Interrupted;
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

/// <summary>Console.Error for the duration of one framed command: every write becomes that command's stderr bytes.</summary>
internal sealed class SinkTextWriter(Action<string> sink) : TextWriter
{
    public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
    [System.Diagnostics.CodeAnalysis.AllowNull] public override string NewLine { get => "\n"; set { } }   // bash writes LF; the frame carries exact bytes
    public override void Write(char value) => sink(value.ToString());
    public override void Write(string? value) { if (!string.IsNullOrEmpty(value)) sink(value); }
    public override void Write(char[] buffer, int index, int count) { if (count > 0) sink(new string(buffer, index, count)); }
    public override void WriteLine(string? value) => sink((value ?? "") + "\n");
}
