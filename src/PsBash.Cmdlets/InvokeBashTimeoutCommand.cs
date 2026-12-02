using System.Diagnostics;
using System.Management.Automation;
using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// GNU <c>timeout [OPTION] DURATION COMMAND [ARG]...</c>: run COMMAND and stop it when DURATION passes (exit 124, or
/// the command's own status with <c>--preserve-status</c>). Windows has its own <c>timeout.exe</c> (a keypress wait that
/// fails under redirected input), so the name must not fall through to it. The command runs in a nested ps-bash, as
/// <c>bash -c</c> does: a builtin (<c>sleep</c>), an external program and a nested <c>bash -c</c> all behave, and the
/// whole process tree is killed when the budget ends (<see cref="BashRuntime.RunChildProcess(ProcessStartInfo, TimeSpan?, string?, ChildStdioMode)"/>).
/// <c>-s SIGNAL</c>, <c>-k DURATION</c> and <c>--foreground</c> are accepted; Windows has one way to stop a process.
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashTimeout")]
public sealed class InvokeBashTimeoutCommand : BashCmdlet
{
    /// <summary>Decoy for a direct bare <c>-v</c> (prefix of the common parameter -Verbose).</summary>
    [Parameter]
    public SwitchParameter V { get; set; }

    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    [Parameter(ValueFromPipeline = true)]
    [AllowNull]
    public PSObject? InputObject { get; set; }

    private StringBuilder? _stdin;

    protected override void ProcessRecord()
    {
        if (InputObject is null) return;
        _stdin ??= new StringBuilder();
        _stdin.Append(BashRuntime.RecordBytes(InputObject));
    }

    protected override void EndProcessing()
    {
        var a = Arguments ?? Array.Empty<string>();
        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "timeout", a)) return;

        if (!Parse(a, out var o, out var error))
        {
            FileSystemHelpers.WriteBashError(this, (error.Length > 0 ? "timeout: " + error + "\n" : "") + "Try 'timeout --help' for more information.");
            FileSystemHelpers.SetLastExitCode(this, 125);
            return;
        }

        // The command line, quoted word by word, runs as bash text in a nested pipeline of THIS runspace (a nested
        // ps-bash adds seconds of startup to every call and eats short budgets). A timer stops that pipeline:
        // cooperative cmdlets (sleep, the readers) see Stopping, and an external program is killed by the stop.
        string script;
        // `timeout 5 prog 2>&1`: the merge is the command's own, so a program gets ONE pipe for stdout and stderr
        // (Invoke-BashNative; docs/specs/stdio-messaging.md §4) instead of two read back in a racing order.
        bool joined = StderrMerge.JoinsStdout(this);
        // The nested pipeline's stderr comes back as error records and leaves through this cmdlet's error stream, where
        // a redirect downstream (`timeout 5 prog 2>f`) sees it. Always, not only under a redirect: unredirected, the
        // records stayed in the nested pipeline's own error stream and were dropped (`timeout 8 cat nofile` said nothing).
        bool splitStderr = !joined;
        try
        {
            string line = string.Join(" ", o.Command.Select(ShellQuote));
            if (joined) line += " 2>&1";
            // Piped-in bytes become the command's stdin, exactly: a pipe from `printf %s` (a record without a final
            // newline stays one; a here-string added "\n", so `printf a | timeout 5 wc -c` counted 2).
            if (_stdin is { Length: > 0 })
                line = "printf '%s' " + ShellQuote(_stdin.ToString()) + " | " + line;
            script = PsBash.Core.Transpiler.BashTranspiler.Transpile(line, PsBash.Core.Transpiler.TranspileContext.Eval) ?? "";
        }
        catch (Exception ex)
        {
            if (FileSystemHelpers.IsPipelineStop(ex)) throw;
            FileSystemHelpers.WriteBashError(this, "timeout: " + ex.Message);
            FileSystemHelpers.SetLastExitCode(this, 125);
            return;
        }

        // Captured with `2>&1 | Invoke-BashKeepStderr` (InnerCommand.ErrorCapture), not MergeMyResults: a bare merge reads
        // as a bash `2>&1` to a program the script spawns (StderrMerge.JoinsStdout), which then got ONE pipe for fd 1 and
        // 2, so its stderr came back as stdout (`timeout 20 bash -c '…'` printed the inner launcher's PSBASH_DEBUG line on
        // stdout). The KeepStderr stage marks the merge as a capture: the child keeps two pipes, its stderr returns as
        // error records, and the loop below re-writes them on this cmdlet's error stream.
        using var ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        ps.AddScript(splitStderr ? ". {\n" + script + "\n} 2>&1 | Invoke-BashKeepStderr" : script, useLocalScope: true);
        var budget = o.Duration > TimeSpan.Zero ? new PipelineBudget(ps, o.Duration) : null;
        bool timedOut = false;
        try
        {
            foreach (var r in ps.Invoke())
            {
                if (splitStderr && r?.BaseObject is ErrorRecord err) FileSystemHelpers.WriteErrorRecord(this, err);
                else WriteObject(r);
            }
        }
        catch (PipelineStoppedException) when (budget is { Expired: true })
        {
            // stopped by the budget: the status below is 124
        }
        catch (InvalidPowerShellStateException) when (budget is { Expired: true })
        {
            // the budget's stop was still settling when Invoke began: it ended before the command ran, also 124
        }
        catch (RuntimeException ex) when (ex.InnerException is CommandNotFoundException cnf || ex is CommandNotFoundException)
        {
            string name = (ex as CommandNotFoundException ?? ex.InnerException as CommandNotFoundException)?.CommandName ?? o.Command[0];
            FileSystemHelpers.WriteBashError(this, $"timeout: failed to run command ‘{name}’: No such file or directory");
            FileSystemHelpers.SetLastExitCode(this, 127);
            return;
        }
        finally { timedOut = budget is { Expired: true }; budget?.Dispose(); }

        if (timedOut)
        {
            FileSystemHelpers.SetLastExitCode(this, o.PreserveStatus ? 143 : 124);
            return;
        }
        var code = SessionState.PSVariable.GetValue("global:LASTEXITCODE");
        FileSystemHelpers.SetLastExitCode(this, code is int n ? n : 0);
    }

    /// <summary>A bash single-quoted word: the nested ps-bash must see exactly the operands the caller passed.</summary>
    internal static string ShellQuote(string s)
        => s.Length > 0 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '/' or ':' or '+' or '@' or '%' or '-' or '=' or ',')
            ? s
            : "'" + s.Replace("'", "'\\''") + "'";

    internal sealed record Options(TimeSpan Duration, bool PreserveStatus, string[] Command);

    /// <summary>GNU duration: a number (fractions allowed) with an optional s/m/h/d suffix. Null when malformed.</summary>
    internal static TimeSpan? ParseDuration(string s)
    {
        if (s.Length == 0) return null;
        double unit = 1;
        string num = s;
        switch (s[^1])
        {
            case 's': num = s[..^1]; break;
            case 'm': num = s[..^1]; unit = 60; break;
            case 'h': num = s[..^1]; unit = 3600; break;
            case 'd': num = s[..^1]; unit = 86400; break;
        }
        if (!double.TryParse(num, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
            || v < 0 || double.IsNaN(v) || double.IsInfinity(v))
            return null;
        double seconds = Math.Min(v * unit, TimeSpan.MaxValue.TotalSeconds / 2);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>timeout's long value options, joined to their short letter (<c>--kill-after=5</c> → <c>-k5</c>).</summary>
    private static readonly Args.LongOptionAlias[] ValueOptions = { new("--kill-after", 'k'), new("--signal", 's') };

    internal static bool Parse(string[] a, out Options o, out string error)
    {
        bool preserve = false;
        int i = 0;
        o = new Options(TimeSpan.Zero, false, Array.Empty<string>());
        error = "";
        for (; i < a.Length; i++)
        {
            string x = a[i];
            if (x == "--") { i++; break; }
            if (!x.StartsWith('-') || x.Length < 2) break;
            if (x is "--preserve-status") { preserve = true; continue; }
            if (x is "--foreground" or "-v" or "--verbose") continue;
            // Every spelling of a value option (`-k D`, `-kD`, `--kill-after=D`, `--kill-after D`; same for -s) is
            // validated here, once: `--kill-after=x` used to be skipped unchecked.
            if (x is "-s" or "-k")
            {
                if (i + 1 >= a.Length) { error = $"option requires an argument -- '{x[1]}'"; return false; }
                x += a[++i];
            }
            else if (Args.LongOptionAliases.Join(a, ref i, ValueOptions) is { } joined) x = joined;
            else if (x is "--signal" or "--kill-after") { error = $"option '{x}' requires an argument"; return false; }
            if (x.Length > 2 && x[0] == '-' && x[1] is 'k' or 's')
            {
                string v = x[2..];
                if (x[1] == 'k' && ParseDuration(v) is null) { error = $"invalid time interval \u2018{v}\u2019"; return false; }
                if (x[1] == 's' && !InvokeBashKillCommand.TryResolveSignalSpec(v, out _)) { error = $"\u2018{v}\u2019: invalid signal"; return false; }
                continue;
            }
            error = $"invalid option -- '{x.TrimStart('-')}'";
            return false;
        }
        if (i >= a.Length) { error = ""; return false; }
        var duration = ParseDuration(a[i]);
        if (duration is null) { error = $"invalid time interval \u2018{a[i]}\u2019"; return false; }
        i++;
        if (i >= a.Length) { error = ""; return false; }
        o = new Options(duration.Value, preserve, a[i..]);
        return true;
    }
}

/// <summary>
/// Stops a nested pipeline when its time budget ends. <see cref="PowerShell.Stop"/> on a pipeline that has not started
/// yet does nothing (it is marked stopped, and the Invoke that follows runs it to the end), so a budget that ended
/// before Invoke reached Running also stops it as it starts. REGRESSION (Windows fleet s23e, loaded host): the 0.3 s
/// timer fired before Invoke started, and <c>timeout 0.3 sleep 10</c> slept 10 s and exited 0.
/// </summary>
internal sealed class PipelineBudget : IDisposable
{
    private readonly PowerShell _ps;
    private readonly System.Threading.Timer _timer;
    private int _expired;

    internal PipelineBudget(PowerShell ps, TimeSpan budget)
    {
        _ps = ps;
        ps.InvocationStateChanged += OnStateChanged;
        _timer = new System.Threading.Timer(_ => Expire(), null, budget, System.Threading.Timeout.InfiniteTimeSpan);
    }

    /// <summary>The budget has ended (whether or not the pipeline was still running then).</summary>
    internal bool Expired => System.Threading.Volatile.Read(ref _expired) != 0;

    private void Expire()
    {
        // The flag is published (a full fence) before the state is read inside the stop; OnStateChanged reads the state
        // first and the flag second, so of the two, at least one sees the other and the pipeline is stopped.
        System.Threading.Interlocked.Exchange(ref _expired, 1);
        Stop();
    }

    private void OnStateChanged(object? sender, PSInvocationStateChangedEventArgs e)
    {
        if (e.InvocationStateInfo.State != PSInvocationState.Running) return;
        System.Threading.Thread.MemoryBarrier();
        if (Expired) Stop();
    }

    // BeginStop, not Stop: OnStateChanged runs on the thread inside Invoke, which a synchronous stop would wait on.
    private void Stop()
    {
        try { _ps.BeginStop(null, null); } catch { /* finished or disposed: nothing left to stop */ }
    }

    public void Dispose()
    {
        _timer.Dispose();
        _ps.InvocationStateChanged -= OnStateChanged;
    }
}