using System.Management.Automation;

namespace PsBash.Host.Runtime;

/// <summary>One command from its script text to its exit status.</summary>
public sealed partial class SdkWorker
{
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
        bool framedLauncherRequest = environment is not null;
        PrepareShell(environment);

        _host.Reset();
        _ps.Commands.Clear();
        _ps.Streams.Error.Clear();
        PeakRetainedOutput = 0;
        // The launcher's forwarded stdin: the transpiled script (TranspileWithLauncherStdin) reads it from
        // $global:__BashStdIn; cleared in the finally below so a pooled runspace never keeps a dead cursor.
        if (stdin is not null)
            _sdkRunspace.Runspace.SessionStateProxy.SetVariable("__BashStdIn", stdin);
        _ps.AddScript(command);

        var streams = new CommandOutput(this, output, errorOutput, batchOutput);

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
                _ps.Invoke(null, streams.Objects);
                // A launcher request (not a stateful session) runs in a runspace discarded after it, which stops its
                // background jobs: their output is emitted first, as a bash job's reaches the shell's stdout.
                if (framedLauncherRequest && !StatefulSession && _ps.InvocationStateInfo.State != PSInvocationState.Stopped)
                    streams.EmitBackgroundJobsAtExit();
            }
            catch (PipelineStoppedException)
            {
                // A stop the script itself asked for (`kill $$`: the cmdlet records 128+signal via
                // SetShouldExit, then stops the pipeline) carries its status; any other stop is the
                // SIGINT convention.
                return _host.ShouldExit ? _host.ExitCode : RecordInterrupted();
            }
            catch (ExitException ex)
            {
                // Defensive: ExitException may be thrown in some PS SDK configurations.
                _ps.Commands.Clear();
                return UnwrapExitCode(ex.Argument);
            }
            catch (ParseException ex)
            {
                // The script never started (PowerShell parses all of it first), so there is
                // no partial output to explain. Say why on stderr and use bash's
                // syntax-error status (2) — the launcher's own bash ParseException path
                // already does — so a caller can tell "never ran" from a command failing.
                streams.WriteErrorLine($"ps-bash: parse error: {ex.Message}");
                _ps.Commands.Clear();
                return 2;
            }
            catch (RuntimeException ex)
            {
                // A parameter error the script already wrote to its error stream (so `2>/dev/null` applied).
                bool reported = ex.ErrorRecord?.Exception?.Data["psbash.reported"] is true
                    || ex.InnerException?.Data["psbash.reported"] is true;
                if (!reported) streams.WriteErrorLine(ErrorLine(ex.Message));
                _ps.Commands.Clear();
                // The expansion error carries bash's status (127 for ${x?} / unbound variable, 1 for a bad substitution).
                int paramStatus = ex.ErrorRecord?.Exception?.Data["psbash.exitcode"] as int?
                    ?? ex.InnerException?.Data["psbash.exitcode"] as int? ?? 1;
                // 127 is the `-c` status; a script file or stdin exits 1 for the same error.
                if (paramStatus == 127 && Environment.GetEnvironmentVariable("PSBASH_DASH_C") != "1")
                    paramStatus = 1;
                return paramStatus;
            }

            streams.DrainRemaining();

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
            // CommandOutput.DrainErrors), so diagnostics surface even when the
            // script exits 0.
            bool sawCommandNotFoundAsLastError = false;
            if (_ps.HadErrors && streams.LastError is { } last)
            {
                if (last.CategoryInfo?.Reason == "CommandNotFoundException"
                    || last.Exception is CommandNotFoundException)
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

            if (_ps.InvocationStateInfo.State == PSInvocationState.Stopped)
                return RecordInterrupted();

            // Match shell launcher semantics: use $LASTEXITCODE, not HadErrors.
            // HadErrors fires on Write-Error even with -ErrorAction SilentlyContinue;
            // $LASTEXITCODE only changes when an external command or explicit `exit N` runs.
            var lec = _ps.Runspace.SessionStateProxy.GetVariable("LASTEXITCODE");
            if (lec is PSObject lecPso) lec = lecPso.BaseObject;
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

            streams.Dispose();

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

    /// <summary>
    /// The stderr line for an error that ended the script: one <c>ps-bash: </c> prefix. Emitted code that throws its own
    /// message may carry it already. REGRESSION: that printed "ps-bash: ps-bash: ...".
    /// </summary>
    internal static string ErrorLine(string message)
        => message.StartsWith("ps-bash:", StringComparison.Ordinal) ? message : "ps-bash: " + message;

    private static int UnwrapExitCode(object? arg)
    {
        if (arg is PSObject pso) arg = pso.BaseObject;
        if (arg is int code) return code;
        if (arg is long l) return (int)l;
        if (arg != null && int.TryParse(arg.ToString(), out int n)) return n;
        return 0;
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
}
