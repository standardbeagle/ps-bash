using System.Management.Automation;
using System.Management.Automation.Runspaces;
using PsBash.Core.Runtime;

namespace PsBash.Host.Runtime;

public sealed partial class SdkWorker
{
    /// <summary>
    /// Where everything one command writes goes, from its start to <see cref="Dispose"/>: text records and formatted
    /// objects to its stdout sink, error records and host text to its stderr sink, in the order they were written, and its
    /// background jobs' output between them.
    /// </summary>
    private sealed class CommandOutput : IDisposable
    {
        private readonly SdkWorker _worker;
        private readonly PowerShell _ps;
        private readonly ExitTrackingHost _host;
        private readonly Action<string>? _output;
        private readonly Action<string>? _errorOutput;
        private readonly OutputBatcher? _batcher;
        private readonly string _eol;
        private readonly TextWriter _priorConsoleError;

        // Streaming policy: text-stream items (BashText fast-path strings,
        // typed BashObject CustomControls) deliver immediately as they arrive;
        // raw PSObjects (e.g. native cmdlet output, [PSCustomObject]@{...})
        // are buffered and formatted as a batch at the end of invocation. The
        // batch is flushed when (a) a text item arrives — preserving relative
        // order between formatted blocks and surrounding text; (b) the
        // pipeline ends. Formatting per-item would lose column-width context
        // (the formatter needs to see all rows before computing widths).
        private readonly List<PSObject> _formatBuffer = new();
        private readonly object _lock = new();

        // Error records stream INLINE, like stdout — not after the run. A cmdlet
        // diagnostic (FileSystemHelpers.WriteBashError) is an ErrorRecord only, so
        // PowerShell redirection decides its fate: `2>$null` discards it before it
        // reaches this collection, `2>&1` merges it into output. Delivering here
        // (under _lock, flushing pending formatter output first) keeps it in
        // order with the stdout around it; WriteErrorLine flushes the batcher.
        private readonly PSDataCollection<ErrorRecord> _errorStream;

        // A parameter-binding error fails its statement before any cmdlet runs, so nothing set the status: the shell
        // saw $? = 0. Its record reaches this stream synchronously, before the next statement, so the status is set
        // here (UsageErrors.BindingFailure). The handler runs on the pipeline thread, where SessionStateProxy refuses
        // calls; the session's variable table, taken now while the runspace is idle, does not.
        private readonly PSVariableIntrinsics _sessionVariables;

        /// <param name="batchOutput">See <see cref="RunCommand"/>.</param>
        public CommandOutput(SdkWorker worker, Action<string>? output, Action<string>? errorOutput, bool batchOutput)
        {
            _worker = worker;
            _ps = worker._ps;
            _host = worker._host;
            _output = output;
            _errorOutput = errorOutput;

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
            _batcher = batchOutput && output is not null && !EnvFlags.IsTruthy("PSBASH_NO_BATCH")
                ? new OutputBatcher(WriteThrough, OutputBatcher.DefaultThresholdChars, OutputBatcher.DefaultDeadline)
                : null;

            // Record boundary on the framed IPC stream is LF on every platform: the launcher's stdout is usually a file
            // or pipe, where bash writes LF (a Windows console renders LF as a newline itself). In-process callers and
            // the interactive PTY keep the platform newline.
            _eol = batchOutput && output is not null ? "\n" : Environment.NewLine;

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
            // forwarder is cleared in Dispose to avoid leaking state
            // across invocations of the shared runspace.
            _host.HostUI.SetWriteLineForwarder(Write);
            _host.HostUI.SetWriteErrorLineForwarder(errorOutput is not null ? WriteErrorLine : null);

            Objects.DataAdded += (_, _) =>
            {
                lock (_lock) DrainObjects();
            };
            _errorStream = _ps.Streams.Error;
            _sessionVariables = _ps.Runspace.SessionStateProxy.PSVariable;
            _errorStream.DataAdded += OnErrorAdded;

            // Cmdlets that write Console.Error directly (a nested `bash -c`'s stderr, awk's "/dev/stderr", `time`'s
            // report) reached the host's own detached fd 2 and vanished. While this command runs, Console.Error is its
            // stderr sink. Safe for the same reason as the environment swap (PrepareShell): the execution lease serialises
            // commands in this process.
            _priorConsoleError = Console.Error;
            if (errorOutput is not null) Console.SetError(new SinkTextWriter(WriteErrorBytes));

            // Background jobs of this shell write to this command's stdout/stderr while it runs, live and in arrival order
            // with its own output: through the same batcher (stdout) and stderr path, under the same lock the foreground's
            // records take, so a job's text never lands inside a foreground record and IPC frames are only ever written
            // by the connection's single output queue. Output a job queued between commands is delivered first.
            _worker.JobOutput.Attach((fd, text) =>
            {
                // Raw: a job is not the foreground command, so the descriptors the foreground has registered for its own
                // redirections (BashFdTable) are not the job's.
                lock (_lock)
                {
                    if (fd == 1) WriteRaw(text);
                    else WriteErrorRaw(text);
                }
            }, _eol);
            // The shell's ORIGINAL stdout / stderr for a descriptor that copies one (`exec 3>&1; x=$(echo a >&3)`).
            PsBash.Core.Stdio.ShellStdio.Terminal = (fd, text) =>
            {
                lock (_lock)
                {
                    if (fd == 1) WriteRaw(text);
                    else WriteErrorRaw(text);
                }
            };
        }

        /// <summary>
        /// The pipeline's output. It streams via DataAdded, so results are delivered as they arrive rather
        /// than buffering the entire Collection&lt;PSObject&gt; in RAM first.
        /// </summary>
        public PSDataCollection<PSObject> Objects { get; } = new();

        /// <summary>
        /// The last error record of the command. The post-run command-not-found check needs it, so it is remembered as it is
        /// delivered (the collection is emptied by then).
        /// </summary>
        public ErrorRecord? LastError { get; private set; }

        /// <summary>
        /// The command's stdout. Convention: <paramref name="text"/> always carries its own trailing newline: GetOutputText
        /// appends one for BashText/string items, FlushFormatBuffer one to each formatter row. Console.Write here (not
        /// WriteLine) so BashText output is not double-newlined: the visible symptom was `ls` rendering a blank line between
        /// every entry.
        /// The shell's own fd 1 moved by exec (`exec >log`): what reaches it goes there (BashFdTable, ShellStdio).
        /// </summary>
        private void Write(string text)
        {
            if (!PsBash.Core.Stdio.ShellStdio.TryDivert(1, text)) WriteRaw(text);
        }

        private void WriteRaw(string text)
        {
            if (_batcher is null) WriteThrough(text);
            else _batcher.Append(text);
        }

        private void WriteThrough(string text)
        {
            try
            {
                if (_output is not null) _output(text);
                else Console.Write(text);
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
        }

        /// <summary>A line of host text (exception messages, $Host.UI.WriteErrorLine) on the command's stderr; adds the LF it lacks.</summary>
        public void WriteErrorLine(string line) => WriteErrorBytes(line.EndsWith('\n') ? line : line + "\n");

        /// <summary>The command's stderr, or where the shell's own fd 2 was moved by exec (`exec 2>log`).</summary>
        private void WriteErrorBytes(string payload)
        {
            if (!PsBash.Core.Stdio.ShellStdio.TryDivert(2, payload)) WriteErrorRaw(payload);
        }

        // REFACTOR-4: stderr sink. Every host stderr write — PowerShell error
        // records, parse/runtime exception text, and the emitter's `cmd >&2`
        // rewrite (which lands here via $Host.UI.WriteErrorLine →
        // ExitTrackingHostUI.WriteErrorLine → the forwarder the constructor sets) — routes
        // through this single sink. When errorOutput is null (the in-process
        // IWorker.ExecuteAsync path) we keep the historical Console.Error
        // fallback. Convention: the sink receives EXACT BYTES — every STDERR frame is written raw
        // by the launcher. An error RECORD's bytes come from PsBash.Core.StderrRecord (a line, or
        // no newline at all for `printf x >&2`): WriteErrorBytes. Host text that is a line
        // (exception messages, WriteErrorLine) goes through WriteErrorLine, which adds the LF.
        private void WriteErrorRaw(string payload)
        {
            // S1: stdout is batched, stderr is not. Without this flush the two
            // streams would REORDER — buffered stdout would surface after an error
            // written later. Draining stdout first preserves the relative order the
            // unbatched path produced. This is the whole reason the batcher exposes
            // Flush() as well as a size/deadline trigger.
            _batcher?.Flush();
            try
            {
                if (_errorOutput is not null) _errorOutput(payload);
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
        }

        // Render the buffered non-bash PSObjects with PowerShell's own formatting
        // engine (Out-String -Stream) so native cmdlet output gets its registered
        // format.ps1xml views and list/table heuristic — e.g. Test-NetConnection's
        // compact view — exactly like a normal console. Out-String needs the
        // runspace, which is only free at end-of-pipeline; during a mid-stream
        // flush (text interleaved with objects) the runspace is busy, so this
        // returns false and we fall back to the hand-rolled PSObjectFormatter.
        private bool TryFormatViaRunspace(List<PSObject> buffer)
        {
            var rs = _ps.Runspace;
            if (rs is null ||
                rs.RunspaceAvailability != RunspaceAvailability.Available)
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

                using var fmt = PowerShell.Create();
                fmt.Runspace = rs;
                fmt.AddCommand("Out-String")
                   .AddParameter("Stream", true)
                   .AddParameter("Width", width);
                var results = fmt.Invoke(buffer);
                if (fmt.HadErrors) return false;
                foreach (var r in results)
                    Write((r?.ToString() ?? "") + _eol);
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
        private static string? StyledMode() => Environment.GetEnvironmentVariable("PSBASH_DEFAULT_FORMAT")?.Trim();
        private static bool StyledDefault(string? mode) =>
            string.Equals(mode, "styled", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mode, "interactive", StringComparison.OrdinalIgnoreCase);
        // `interactive` upgrades the default to the full-screen Show-Styled viewer, but only with a
        // real terminal — under `-c`/pipe/SDK (redirected) it degrades to the static styled string so
        // non-interactive output is never a blocking full-screen UI.
        private static bool InteractiveDefault(string? mode) =>
            string.Equals(mode, "interactive", StringComparison.OrdinalIgnoreCase) &&
            !Console.IsOutputRedirected && !Console.IsInputRedirected;

        // Render the buffer via Format-Styled (one ANSI string). Like TryFormatViaRunspace this
        // needs the runspace free (end-of-pipeline); a mid-stream flush returns false and falls
        // back to the stock path so interleaved text/object ordering is preserved.
        private bool TryFormatViaStyled(List<PSObject> buffer)
        {
            var rs = _ps.Runspace;
            if (rs is null ||
                rs.RunspaceAvailability != RunspaceAvailability.Available)
                return false;
            try
            {
                using var fmt = PowerShell.Create();
                fmt.Runspace = rs;
                fmt.AddCommand("Format-Styled");
                var results = fmt.Invoke(buffer);
                if (fmt.HadErrors) return false;
                foreach (var r in results)
                    Write((r?.ToString() ?? "") + _eol);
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
        private bool TryShowInteractive(List<PSObject> buffer)
        {
            var rs = _ps.Runspace;
            if (rs is null ||
                rs.RunspaceAvailability != RunspaceAvailability.Available)
                return false;
            try
            {
                using var viewer = PowerShell.Create();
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

        private void FlushFormatBuffer()
        {
            if (_formatBuffer.Count == 0) return;

            var mode = StyledMode();
            if (InteractiveDefault(mode) && TryShowInteractive(_formatBuffer))
            {
                _formatBuffer.Clear();
                return;
            }

            if (StyledDefault(mode) && TryFormatViaStyled(_formatBuffer))
            {
                _formatBuffer.Clear();
                return;
            }

            if (TryFormatViaRunspace(_formatBuffer))
            {
                _formatBuffer.Clear();
                return;
            }

            try
            {
                foreach (var fline in PSObjectFormatter.FormatAsTable(_formatBuffer))
                    Write(fline + _eol);
            }
            catch (Exception ex)
            {
                // Defensive: a formatter exception must not blow up the
                // worker. Log and continue with raw ToString fallback so the
                // user still sees something rather than silent loss.
                WriteErrorLine($"ps-bash: formatter error: {ex.Message}");
                foreach (var raw in _formatBuffer)
                    Write((raw?.ToString() ?? "") + _eol);
            }
            _formatBuffer.Clear();
        }

        private void ProcessItem(PSObject? item)
        {
            if (IsTextStreamItem(item))
            {
                FlushFormatBuffer();
                var line = GetOutputText(item, _eol);
                Write(line);
            }
            else
            {
                _formatBuffer.Add(item!);
            }
        }

        // Drain by REMOVING: ReadAll() hands back everything queued and empties the collection, so
        // it never retains more than what arrived since the last drain. The old index-walk
        // (col[processedOutputCount]) left every output object of the invocation referenced until
        // Invoke returned. Retained output is now bounded by the batcher (32 KB) + _formatBuffer.
        private void DrainObjects()
        {
            if (Objects.Count > _worker.PeakRetainedOutput) _worker.PeakRetainedOutput = Objects.Count;
            if (Objects.Count == 0) return;
            foreach (var item in Objects.ReadAll())
                ProcessItem(item);
        }

        private void OnErrorAdded(object? sender, DataAddedEventArgs e)
        {
            lock (_lock) DrainErrors();
        }

        private void DrainErrors()
        {
            if (_errorStream.Count == 0) return;
            foreach (var record in _errorStream.ReadAll())
            {
                LastError = record;
                FlushFormatBuffer();
                string text = record.ToString();
                if (record.Exception is ParameterBindingException binding)
                {
                    var (message, status) = PsBash.Core.UsageErrors.BindingFailure(
                        record.InvocationInfo?.MyCommand?.Name ?? binding.CommandInvocation?.MyCommand?.Name,
                        binding.ErrorId, binding.ParameterName, text);
                    text = message;
                    try { _sessionVariables.Set("global:LASTEXITCODE", status); }
                    catch (Exception) { /* the runspace is closing: no later statement reads it */ }
                }
                // The record's exact bytes: a line, or — `printf x >&2` — no newline at all
                // (PsBash.Core.StderrRecord, the rule `2> f` and `2>&1` share).
                WriteErrorBytes(PsBash.Core.StderrRecord.Payload(text, record.TargetObject));
            }
        }

        /// <summary>
        /// DataAdded can lag the synchronous Invoke() return for the final item, of output and of errors. Drain both
        /// before the exit sentinel so single-output commands like `pwd` cannot disappear.
        /// </summary>
        public void DrainRemaining()
        {
            lock (_lock)
            {
                DrainObjects();
                FlushFormatBuffer();
                DrainErrors();
            }
        }

        // `echo a &` as a script's last command: the job's buffered output goes to this command's sinks
        // (Complete-BashBgJobsAtExit). Its own PowerShell instance, so the script's HadErrors, error records and
        // $LASTEXITCODE that decide the exit status are left as the script left them.
        public void EmitBackgroundJobsAtExit()
        {
            try
            {
                if (_ps.Runspace.SessionStateProxy.GetVariable("BashBgLastPid") is null) return; // never used `&`
                using var harvest = PowerShell.Create();
                harvest.Runspace = _ps.Runspace;
                harvest.AddScript("$__psbash_hx = $global:LASTEXITCODE; try { if (Get-Command Complete-BashBgJobsAtExit -ErrorAction Ignore) { Complete-BashBgJobsAtExit } } finally { $global:LASTEXITCODE = $__psbash_hx }");
                var jobErrors = harvest.Streams.Error;
                EventHandler<DataAddedEventArgs> onJobError = (_, _) =>
                {
                    lock (_lock)
                    {
                        foreach (var record in jobErrors.ReadAll())
                        {
                            FlushFormatBuffer();
                            WriteErrorBytes(PsBash.Core.StderrRecord.Payload(record.ToString(), record.TargetObject));
                        }
                    }
                };
                jobErrors.DataAdded += onJobError;
                try { harvest.Invoke(null, Objects); }
                finally { jobErrors.DataAdded -= onJobError; }
            }
            catch
            {
                // Advisory: the script's own result stands.
            }
        }

        public void Dispose()
        {
            // Jobs still running queue from here on (bounded per job; see OutputMux): this command's sinks go away.
            _worker.JobOutput.Detach();

            // S1: flush before anything else. RunCommand has many exit paths (130,
            // ExitException, parse error, command-not-found 127, $LASTEXITCODE), and
            // the caller writes the EXIT sentinel as soon as we return — buffered
            // bytes not drained here would arrive after it, or never. Dispose()
            // flushes then stops the deadline timer, so this one call covers every
            // return path including the exceptional ones.
            _batcher?.Dispose();

            // _ps (and its Streams.Error) is reused by the next invocation, which
            // subscribes its own handler — drop this run's.
            _errorStream.DataAdded -= OnErrorAdded;

            // Detach the forwarders so a stray Out-Default / WriteErrorLine call
            // from another worker invocation can't leak into a previous caller's
            // output sink.
            _host.HostUI.SetWriteLineForwarder(null);
            _host.HostUI.SetWriteErrorLineForwarder(null);
            PsBash.Core.Stdio.ShellStdio.Terminal = null;
            if (_errorOutput is not null) Console.SetError(_priorConsoleError);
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

        if (item.BaseObject is ErrorRecord record)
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
        if (item.BaseObject is ErrorRecord) return true;
        if (item.Properties["BashText"] is not null) return true;
        return false;
    }
}
