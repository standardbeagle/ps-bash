using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Runtime.CompilerServices;

namespace PsBash.Cmdlets;

/// <summary>
/// The runspaces in-process background jobs (<c>cmd &amp;</c>) run in: one set per process, opened ahead of use and
/// reused by later jobs and later commands (docs/specs/background-jobs.md section 12.5).
/// <para>
/// Opening a job runspace (a runspace that imports the module) takes hundreds of milliseconds. Each command used to
/// open a private RunspacePool at its first <c>&amp;</c> and the pool opened one more runspace for each job that found
/// the others busy, so a job started up to that long after its <c>&amp;</c>, and jobs launched 10 ms apart started out of
/// order. <see cref="Bind"/> gives a job a runspace that is already open: <see cref="Spares"/> are opened ahead on a
/// background thread, and a runspace whose job is done goes back to the idle set (up to <see cref="MaxIdle"/>). When none
/// is idle the launcher waits for the one the warm-up thread is opening, or, when none is opening, opens one itself; jobs
/// still get their turn to begin in launch order (<see cref="JobTurn"/>), late.
/// </para>
/// <para>
/// A runspace goes back to the idle set only when its job completed and left it clean (<see cref="EndJob"/>): the
/// globals the job created are removed; a job that changed a function or alias, or started jobs of its own, or was
/// stopped, leaves a runspace that is closed instead.
/// </para>
/// </summary>
public static class BashJobRunspaces
{
    private static readonly object Gate = new();
    // A job's scalar store is keyed by its runspace: the one PowerShell runs the calling thread's pipeline in.
    static BashJobRunspaces() => PsBash.Core.ScalarOverlay.CurrentOwner = static () => Runspace.DefaultRunspace;

    /// <summary>
    /// The owner a scalar store is attached to for code running on this thread (its runspace), with the lookup that
    /// resolves it installed: for a store that is not a job's (<see cref="PsBash.Core.ScalarOverlay.ForCommand"/>).
    /// </summary>
    internal static Runspace ScalarOwner() => Runspace.DefaultRunspace;

    private static readonly List<Runspace> Idle = [];
    private static readonly ConditionalWeakTable<Runspace, Baseline> Baselines = new();
    private static string? _modulePath;
    private static bool _warming;
    private static int _owned; // open runspaces held here: idle + running a job

    /// <summary>Runspaces opened ahead of the first jobs (<c>PSBASH_JOB_SPARES</c>, 0-16, default 4).</summary>
    public static int Spares { get; } = ReadSpares();

    /// <summary>The most runspaces kept idle once their jobs are done (a job runspace holds about 4 MB).</summary>
    public static int MaxIdle => Math.Max(Spares, 8);

    /// <summary>Test seam: runspaces opened by the launcher itself because no spare was ready.</summary>
    public static int ColdOpens => _coldOpens;
    private static int _coldOpens;

    /// <summary>Idle runspaces right now (test seam).</summary>
    public static int IdleCount { get { lock (Gate) return Idle.Count; } }

    private static int ReadSpares()
        => int.TryParse(Environment.GetEnvironmentVariable("PSBASH_JOB_SPARES"), out var n) && n is >= 0 and <= 16 ? n : 4;

    /// <summary>
    /// The in-process job of <c>Invoke-BashBackground</c>, built and bound, not started: the job runspace's function
    /// <see cref="JobScript.FunctionName"/> (<c>Enter-BashJobTurn</c>, body, tail: <see cref="JobScript.Text"/>),
    /// dot-sourced, with arguments status, turn (launch order, <see cref="JobTurn"/>) and the body
    /// (<see cref="JobScript.Body"/>: compiled here if the host did not, before the launch). What the job inherits is set
    /// in its runspace from here, before the launch, as values (<see cref="Inherit"/>): the parent's globals
    /// (<see cref="BashStateSnapshot.JobGlobals"/>: shell-state globals, arrays, options, ERR trap), the job's <c>$BASHPID</c>, the launch-time values of
    /// the loop variables the body reads (<paramref name="vars"/>), its stdin and its clock (<see cref="JobClock"/>,
    /// launched once the job has its runspace, in the job's global <see cref="JobClock.VariableName"/>); the parent's
    /// directory is an argument, when the runspace is elsewhere.
    /// No script text: PowerShell compiles <c>AddScript</c> text on every invocation, and each compile is an AMSI scan
    /// under the process-wide lock, on the job's way to its first statement (section 12.5, cause 7). One call, because
    /// every script-to-.NET call on the launch path is an AMSI report under that lock (section 12.4).
    /// </summary>
    public static PowerShell NewJob(SessionState session, ScriptBlock body, System.Collections.IDictionary? vars,
        object status, bool restore, string? modulePath)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(body);
        // Before anything else: a body seen for the first time is compiled (scanned) on the shell's time, not the job's.
        var block = JobScript.Body(body.ToString());
        var globals = BashStateSnapshot.JobGlobals(session);
        // A job is a child process in bash, with a $BASHPID of its own: here a synthetic subshell id
        // (BashRuntime.SubshellPidVariable). Without one it read the shell's pid, and `kill -USR1 $BASHPID` in the job
        // signalled the SHELL, which died of it.
        globals[BashRuntime.SubshellPidVariable] = BashRuntime.NextSubshellPid();
        if (vars is { Count: > 0 })
        {
            // A function's local array arrives here too (`local -a la=(..)`): copied as an array. Made a string, `${la[1]}`
            // in the job indexed the joined text's characters.
            foreach (System.Collections.DictionaryEntry e in vars)
                globals[LanguagePrimitives.ConvertTo<string>(e.Key)] = (e.Value is PSObject p ? p.BaseObject : e.Value) is object[] or BashVector or System.Collections.IDictionary
                    ? BashShellState.CloneMutable(e.Value)
                    : LanguagePrimitives.ConvertTo<string>(e.Value) ?? "";
        }
        // A subshell body's state restore must not touch the process-wide variables the parent shares (BashShellState.Restore).
        globals["__psbashBgRunspace"] = true;
        // The job's stdin is the stdin of the compound command that started it, shared with the shell (BackgroundJobStdin).
        globals["__BashStdIn"] = BackgroundJobStdin.Inherit(session);
        // The job body is transpiled bash, whose operands the shell already globbed (FileSystemHelpers.OperandsShellExpanded).
        globals["__BashOperandsExpanded"] = true;
        string location = BashStateSnapshot.JobLocation(session);
        var turn = JobTurn.Next(Runspace.DefaultRunspace);
        // The job's scalars as of the `&` (section 3): copied here, on the launching thread, before the shell goes on.
        var scalars = PsBash.Core.ScalarOverlay.Capture();
        var ps = PowerShell.Create();
        try
        {
            // Dot-sourced (useLocalScope: false): the body runs at the runspace's global scope, as the script text did.
            ps.AddCommand(JobScript.FunctionName, useLocalScope: false)
                .AddParameter("__bgStatus", status).AddParameter("__bgTurn", turn).AddParameter("__bgBody", block);
            Bind(ps, modulePath, turn, session.PSVariable.GetValue("HOME") as string);
            scalars.Attach(ps.Runspace);
            // Its descriptors as of the `&`, too: a copy of the shell's table (BashFdTable).
            BashFdTable.AttachCopy(ps.Runspace);
            Inherit(ps, ps.Runspace, location, globals);
            // The launch: the job's sleeps count from here (JobClock), as a forked job's do in bash. After the bind: time the
            // launcher spent waiting for a runspace delays the shell as much as the job, so it is not the job's to pay back.
            turn?.AttachTo(ps);
            var clock = JobClock.Launch();
            clock.Turn = turn;
            ps.Runspace.SessionStateProxy.SetVariable(JobClock.VariableName, clock);
            return ps;
        }
        catch
        {
            if (ps.Runspace is { } bound)
            {
                PsBash.Core.ScalarOverlay.Detach(bound);
                BashFdTable.Release(bound);
                SessionDirectory.Forget(bound);
            }
            ps.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Set what a job inherits in its runspace <paramref name="rs"/> (idle, bound, not started), from the launcher: a value
    /// set through the runspace's session state costs microseconds and compiles nothing. The globals are created at the
    /// runspace's global scope, as the job's own statements did; <see cref="EndJob"/> removes them. The directory is left
    /// to the job's <c>Enter-BashJobTurn</c>, and only when the runspace is elsewhere (a pooled runspace keeps the last job's):
    /// a location change costs 1-10 ms (PowerShell checks each component of the path), which on the launcher would
    /// widen the gap between two launches (the jobs' clocks start at their launches), and in the job is start lag, which
    /// its clock pays back from its sleeps (cause 6). A folder the location cannot enter is noted for the runspace here
    /// (<see cref="SessionDirectory.Stand"/>), so the job has no move to make.
    /// </summary>
    private static void Inherit(PowerShell ps, Runspace rs, string location, System.Collections.IDictionary globals)
    {
        var proxy = rs.SessionStateProxy;
        foreach (System.Collections.DictionaryEntry g in globals) proxy.SetVariable((string)g.Key, g.Value);
        if (SessionDirectory.NeedsStand(location)) { SessionDirectory.Stand(rs, location); return; }
        string? here = null;
        try { here = proxy.Path.CurrentFileSystemLocation.ProviderPath; }
        catch (Exception) { }
        if (!string.Equals(here, location, StringComparison.Ordinal)) ps.AddParameter("__bgLocation", location);
    }

    /// <summary>
    /// Run <paramref name="ps"/> (not started yet) in a ready job runspace. The launch path: it only takes a runspace from
    /// the idle set, unless none is idle, when it opens one itself.
    /// <paramref name="modulePath"/> is the PsBash.psm1 a job runspace imports.
    /// </summary>
    public static void Bind(PowerShell ps, string? modulePath) => Bind(ps, modulePath, null, null);

    /// <summary>
    /// <see cref="Bind(PowerShell, string?)"/> for a nested shell (<see cref="NestedShell"/>): <paramref name="beforeRelease"/>
    /// runs once the invocation has ended and before the runspace goes back to the idle set (or is closed), so what the
    /// shell attached to the runspace is gone before another job can take it. It runs on a pool thread, not the runspace's,
    /// so it may run an invocation of its own on the runspace (it waits for the first to finish). It returns whether the
    /// runspace may be reused.
    /// </summary>
    internal static void BindShell(PowerShell ps, string? modulePath, string? home, Func<Runspace, bool> beforeRelease) =>
        Bind(ps, modulePath, null, home, beforeRelease);

    /// <summary>
    /// The one place a runspace is handed out (what is kept beside it: <see cref="SessionTables"/>). It starts at its baseline (<see cref="Baseline.Restore"/>, or it was just
    /// opened), but <c>$HOME</c>, which <c>~</c> also is, is part of no baseline: PowerShell takes it from the process
    /// environment when the runspace opens, whoever's command that environment belongs to then. So the calling shell's
    /// <paramref name="home"/> is set here, every time.
    /// </summary>
    private static void Bind(PowerShell ps, string? modulePath, JobTurn? turn, string? home, Func<Runspace, bool>? beforeRelease = null)
    {
        ArgumentNullException.ThrowIfNull(ps);
        if (!string.IsNullOrEmpty(modulePath)) Interlocked.CompareExchange(ref _modulePath, modulePath, null);
        var rs = TakeIdle() ?? TakeWhenWarmed();
        if (rs is null)
        {
            Interlocked.Increment(ref _coldOpens);
            rs = Open();
        }
        try
        {
            SessionTables.StartFor(rs, nestedShell: beforeRelease is not null);
            ShellHome.HandOver(rs, home);
        }
        catch
        {
            Release(rs, false);
            throw;
        }
        ps.Runspace = rs;
        int released = 0;
        ps.InvocationStateChanged += (_, e) =>
        {
            var state = e.InvocationStateInfo.State;
            if (state is PSInvocationState.NotStarted or PSInvocationState.Running or PSInvocationState.Stopping) return;
            if (Interlocked.Exchange(ref released, 1) != 0) return;
            // A job that ended before its body began (stopped, failed to compile) must not hold up the next one.
            turn?.Pass();
            bool reusable = state == PSInvocationState.Completed;
            if (beforeRelease is null)
            {
                Release(rs, reusable);
                return;
            }
            // Off this thread: it is the runspace's own (ReuseThread), so an invocation beforeRelease runs on the runspace
            // (NestedShell's End) could not start until this handler returned.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { reusable &= beforeRelease(rs); }
                catch (Exception) { reusable = false; }
                Release(rs, reusable);
            });
        };
        // Where the host did not warm ahead (a plain module import, a one-shot host), the first job starts it.
        WarmAhead(null);
    }

    /// <summary>
    /// Open runspaces in the background until <see cref="Spares"/> are held (idle or running a job). The daemon host calls
    /// it when a command that uses <c>&amp;</c> is about to run (not at start: opens slow the commands beside them), so
    /// that command's jobs find them ready or opening; a runspace closed because its job left it dirty is replaced the
    /// same way. Taking one does not open another: an open compiles the psm1 and holds the
    /// process-wide AMSI lock for much of that (section 12.4), and opening beside the jobs being launched delayed each of
    /// their starts by about 100 ms (measured).
    /// </summary>
    public static void WarmAhead(string? modulePath)
    {
        if (!string.IsNullOrEmpty(modulePath)) Interlocked.CompareExchange(ref _modulePath, modulePath, null);
        // Without the module a runspace cannot run a job body (Enter-BashJobTurn, the Invoke-Bash* commands are missing).
        if (Volatile.Read(ref _modulePath) is null) return;
        lock (Gate)
        {
            if (_warming || _owned >= Spares) return;
            _warming = true;
        }
        // One thread opens them one after another: concurrent opens compete for the CPU and for PowerShell's
        // process-wide AMSI lock with the command that is running.
        new Thread(WarmLoop) { IsBackground = true, Name = "psbash-job-runspace-warm" }.Start();
    }

    private static void WarmLoop()
    {
        try
        {
            while (true)
            {
                lock (Gate)
                {
                    if (_owned >= Spares) return;
                }
                var rs = Open();
                lock (Gate)
                {
                    Idle.Add(rs);
                    Monitor.PulseAll(Gate);
                }
            }
        }
        catch (Exception)
        {
            // A spare that cannot open is the cold path's problem to report: Bind opens one and the job's start fails there.
        }
        finally
        {
            lock (Gate)
            {
                _warming = false;
                Monitor.PulseAll(Gate);
            }
        }
    }

    /// <summary>
    /// No runspace is idle but the warm-up thread is opening one: wait for it rather than open another beside it. Two
    /// opens at once compete for the CPU and the AMSI lock and each took about twice as long (a fresh host's first job:
    /// 2.3-3.0 s beside the warm-up's open vs 1.1-1.8 s alone, measured), so the job starts sooner this way, and the
    /// host does not end up with a runspace more than <see cref="Spares"/>. Null when nothing is warming
    /// (every runspace held is running a job) or the warm-up gives up: the launcher then opens one itself.
    /// </summary>
    private static Runspace? TakeWhenWarmed()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            lock (Gate)
            {
                while (Idle.Count == 0)
                {
                    var left = WarmWaitBound - waited.Elapsed;
                    if (!_warming || left <= TimeSpan.Zero) return null;
                    Monitor.Wait(Gate, left);
                }
            }
            // Another launcher may take it first; then wait for the next one.
            var rs = TakeIdle();
            if (rs is not null) return rs;
        }
    }

    // Far above an open (0.2-4 s measured on a loaded host): it only ends a wait on a warm-up that stopped making progress.
    private static readonly TimeSpan WarmWaitBound = TimeSpan.FromSeconds(30);

    private static Runspace? TakeIdle()
    {
        Runspace? busy = null;
        lock (Gate)
        {
            for (int i = 0; i < Idle.Count; i++)
            {
                var rs = Idle[i];
                if (rs.RunspaceStateInfo.State != RunspaceState.Opened) { Idle.RemoveAt(i--); CloseLater(rs); continue; }
                if (rs.RunspaceAvailability == RunspaceAvailability.Available) { Idle.RemoveAt(i); return rs; }
                busy ??= rs;
            }
            // A runspace whose job has just completed is put back before PowerShell marks it available.
            if (busy is not null) Idle.Remove(busy);
        }
        if (busy is not null && SpinWait.SpinUntil(() => busy.RunspaceAvailability == RunspaceAvailability.Available, 200))
            return busy;
        if (busy is not null) CloseLater(busy);
        return null;
    }

    private static void Release(Runspace rs, bool reusable)
    {
        PsBash.Core.ScalarOverlay.Detach(rs);
        BashFdTable.Release(rs);
        SessionDirectory.Forget(rs);
        reusable = reusable && rs.RunspaceStateInfo.State == RunspaceState.Opened
            && Baselines.TryGetValue(rs, out var baseline) && baseline.Clean;
        if (reusable)
        {
            lock (Gate)
            {
                if (Idle.Count < MaxIdle) { Idle.Add(rs); return; }
            }
        }
        // Not from the job's own thread: closing waits for the pipeline that raised this event.
        CloseLater(rs);
        if (!reusable) WarmAhead(null);
    }

    private static void CloseLater(Runspace rs)
    {
        lock (Gate) _owned--;
        ThreadPool.QueueUserWorkItem(static r => { try { ((Runspace)r!).Dispose(); } catch (Exception) { } }, rs);
    }

    /// <summary>The session state a job runspace is opened with (Windows: Bypass, as the shell's own runspace).</summary>
    public static InitialSessionState InitialState(string? modulePath)
    {
        var iss = InitialSessionState.CreateDefault();
        // Like the shell's own runspace (SdkRunspace): without it the runspace takes the machine policy and, where that
        // resolves to Restricted, Open() cannot load the psm1 ("running scripts is disabled") and every `cmd &` fails.
        // Windows only: elsewhere setting it throws PlatformNotSupportedException at Open().
        if (OperatingSystem.IsWindows()) iss.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.Bypass;
        // `$env:NAME` is the job's own scalar store, not the process environment the foreground shares (section 3).
        // By index: CreateDefault's entries come from the core snap-in, and Remove(name, type) leaves them in place (the
        // Env drive then stays PowerShell's, measured).
        ShellSecretsSession.UseShellEnvironmentDrive(iss);
        // A job runs bash too: only the runtime's own aliases, as the shell's runspace (PsBash.Core.PowerShellAliases).
        BashSessionState.RemoveForeignAliases(iss);
        if (!string.IsNullOrEmpty(modulePath) && File.Exists(modulePath)) iss.ImportPSModule([modulePath]);
        // The function every job runs (JobScript): defined at open, so it is part of the runspace's baseline.
        iss.Commands.Add(new SessionStateFunctionEntry(JobScript.FunctionName, JobScript.Text));
        return iss;
    }

    private static Runspace Open()
    {
        // No host: a job's `exit N` calls PSHost.SetShouldExit, which on the shell's own host ended the whole script.
        var rs = RunspaceFactory.CreateRunspace(InitialState(Volatile.Read(ref _modulePath)));
        // One pipeline thread for the runspace's life. The default (a new thread per invocation) made BeginInvoke take
        // 40-100 ms and the job's first statement run 35-150 ms after it on a loaded host; reused, 0.3-10 and 2-30 ms.
        rs.ThreadOptions = PSThreadOptions.ReuseThread;
        try
        {
            rs.Open();
            // Compiled once per process, here on the warm-up thread, not by the first job on its way to its body.
            JobScript.CompileFunction();
            JobProgramLookup.Install(rs.SessionStateProxy.InvokeCommand);
            ProgramPaths.Install(rs.SessionStateProxy.GetVariable("ExecutionContext"));
            JobCommandNotFound.Install(rs.SessionStateProxy.InvokeCommand);
            Baselines.AddOrUpdate(rs, Baseline.Capture(rs.SessionStateProxy.InvokeProvider, rs.SessionStateProxy.Path));
            lock (Gate) _owned++;
            return rs;
        }
        catch
        {
            rs.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The job's last statement (its wrapper's <c>finally</c>): remove the globals the job created and restore the ones
    /// it changed, so the next job does not see them. A job that changed a function or alias, or started jobs of its
    /// own (<c>$global:BashBgLastPid</c> set), leaves a runspace that is closed instead of reused.
    /// </summary>
    public static void EndJob(SessionState session) => End(session, dropNewCommands: false);

    /// <summary>
    /// <see cref="EndJob"/> for a nested shell's runspace: the functions and aliases the script DEFINED are removed rather
    /// than closing the runspace (a script defines functions far more often than a job does, and a cold open is what an
    /// in-host nested shell exists to avoid). One that replaced or removed a runtime function still closes it.
    /// </summary>
    internal static void EndShell(SessionState session) => End(session, dropNewCommands: true);

    private static void End(SessionState session, bool dropNewCommands)
    {
        ArgumentNullException.ThrowIfNull(session);
        var rs = Runspace.DefaultRunspace;
        if (rs is null || !Baselines.TryGetValue(rs, out var baseline)) return;
        try { baseline.Clean = baseline.Restore(session, dropNewCommands); }
        catch (Exception) { baseline.Clean = false; }
    }

    /// <summary>Whether a runspace opened now would import the module (<paramref name="modulePath"/>, or one named before).</summary>
    internal static bool HasModule(string? modulePath)
    {
        var path = string.IsNullOrEmpty(modulePath) ? Volatile.Read(ref _modulePath) : modulePath;
        return !string.IsNullOrEmpty(path) && File.Exists(path);
    }

    /// <summary>The runspace is not to be reused (a nested shell whose cleanup never ran).</summary>
    internal static void MarkDirty(Runspace rs)
    {
        if (Baselines.TryGetValue(rs, out var baseline)) baseline.Clean = false;
    }

    /// <summary>
    /// The place of an in-process job among the jobs launched from the same runspace. In bash a job launched first
    /// begins first (the parent forks them in order) and, when it writes at once, writes first; here each job's pipeline
    /// compiles on its own thread and waits on PowerShell's process-wide AMSI lock (section 12.4), which is not handed out
    /// in arrival order, so with ready runspaces <c>echo word_a &amp; echo word_b &amp;</c> printed word_b first.
    /// <para>Two orders, both in launch order. <b>Begin</b>: <c>Enter-BashJobTurn</c>, the statement before the job's body
    /// (a cmdlet call: no AMSI report), waits until every earlier job has had its turn or ended. The turns are in order
    /// (<see cref="BeginOrder"/>), the bodies' first statements are not: a job lets the next one go while it is still on
    /// its way from the turn to its body, and from there on the two run side by side, as forked jobs do in bash (a later
    /// job's first statement ran 0.33 ms before the earlier one's on a macOS runner). <b>First write</b>: a
    /// job's first record to the shell's output (<see cref="BashJobOutput"/>) waits until every earlier job has written
    /// its first record (passed after the write, so the order is fixed), blocked in a <c>sleep</c>
    /// (<see cref="JobClock.Blocking"/>), ended, or run <see cref="DefaultGrace"/> since its body began. Ordering only the
    /// begin left the first writes to race (1 of 3 runs, Windows fleet s22a); holding the next body until the first write
    /// made a run of silent jobs start one grace apart (the 3rd began 215 ms after its <c>&amp;</c>, s22e), so bodies still
    /// start at once and only a write waits.</para>
    /// A wait gives up after <see cref="MaxWait"/> (a job whose start was refused never begins); the earlier jobs then no
    /// longer hold anyone up.
    /// </summary>
    public sealed class JobTurn
    {
        internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan Slice = TimeSpan.FromMilliseconds(50);
        /// <summary>How long a job that has begun but neither written, slept nor ended holds up the next one's first write.</summary>
        internal static readonly TimeSpan DefaultGrace = TimeSpan.FromMilliseconds(100);
        private static readonly ConditionalWeakTable<Runspace, Lines> Orders = new();
        private static readonly ConditionalWeakTable<PowerShell, JobTurn> ByJob = new();

        private readonly Lines _lines;
        private readonly Place _begin;
        private readonly Place _write;
        private readonly TimeSpan _grace;
        private long _beginOrder;
        private int _waitedToWrite;

        private JobTurn(Lines lines, long ticket, TimeSpan grace)
        {
            _lines = lines;
            _begin = new Place(lines.Begin, ticket);
            _write = new Place(lines.Write, ticket);
            _grace = grace;
        }

        /// <summary>
        /// Tests and diagnostics: which turn of its launcher this one was, from 1; 0 until the job had its turn. Taken when
        /// the wait is over and before the next job may go, so it is the order the turn enforces; a time read in the body is
        /// not (<see cref="Enter"/>). Public, and a property: a job's body reads it as <c>$__bgTurn.BeginOrder</c> without
        /// an AMSI report.
        /// </summary>
        public long BeginOrder => Interlocked.Read(ref _beginOrder);

        /// <summary>The next turn of jobs launched from <paramref name="launcher"/>; none without a runspace.</summary>
        internal static JobTurn? Next(Runspace? launcher) => Next(launcher, DefaultGrace);

        /// <summary>Test seam: <see cref="Next(Runspace?)"/> with its own grace.</summary>
        internal static JobTurn? Next(Runspace? launcher, TimeSpan grace) => Next(launcher, grace, null);

        /// <summary>
        /// Test seam: <see cref="Next(Runspace?, TimeSpan)"/> whose waits read <paramref name="clock"/> (Stopwatch ticks)
        /// instead of <see cref="System.Diagnostics.Stopwatch.GetTimestamp"/>, so a test steps time rather than waiting it
        /// out. The clock belongs to the launcher's lines: the first turn of a launcher sets it.
        /// </summary>
        internal static JobTurn? Next(Runspace? launcher, TimeSpan grace, Func<long>? clock)
        {
            if (launcher is null) return null;
            var lines = Orders.GetValue(launcher, _ => new Lines(clock ?? System.Diagnostics.Stopwatch.GetTimestamp));
            lock (lines) return new JobTurn(lines, ++lines.Issued, grace);
        }

        /// <summary>Tests: threads blocked in the begin / first-write line now, and how many times a waiter looked again.</summary>
        internal (int Waiting, long Checks) BeginLine => (_begin.Line.Waiting, _begin.Line.Checks);

        /// <inheritdoc cref="BeginLine"/>
        internal (int Waiting, long Checks) WriteLine => (_write.Line.Waiting, _write.Line.Checks);

        /// <summary>The turn of the job <paramref name="job"/> runs (<see cref="NewJob"/>), or null.</summary>
        internal static JobTurn? Of(PowerShell job) => ByJob.TryGetValue(job, out var turn) ? turn : null;

        internal void AttachTo(PowerShell job) => ByJob.AddOrUpdate(job, this);

        /// <summary>
        /// Wait (bounded, ends early when <paramref name="stopping"/>) until the earlier jobs have had their turn, then take
        /// this one's and let the next job go. The next job may go before this returns, so only what happens before the pass
        /// is in launch order. The next job's first write may go once this one writes, sleeps or ends (<see cref="Pass"/>),
        /// or after the grace.
        /// </summary>
        internal void Enter(Func<bool> stopping)
        {
            if (!_begin.Line.WaitFor(_begin.Ticket, stopping))
            {
                _begin.Line.SkipBefore(_begin.Ticket);
                _write.Line.SkipBefore(_write.Ticket);
            }
            Interlocked.Exchange(ref _beginOrder, Interlocked.Increment(ref _lines.Begun));
            _begin.Pass();
            if (_grace <= TimeSpan.Zero) { _write.Pass(); return; }
            // The grace is a deadline the waiters check, not a timer: a timer callback runs on the thread pool, and a
            // starved pool (a loaded host, many jobs) held the next job's first write for the whole MaxWait, not the
            // grace (2014 ms for a 50 ms grace, Windows fleet s22k).
            _write.PassBy(_write.Line.Now() + (long)(_grace.TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
        }

        /// <summary>
        /// Before this job's first record reaches the shell's output: wait (bounded, ends early when
        /// <paramref name="abandoned"/>) until every earlier job has written, slept, ended or used up its grace. Only the
        /// first call waits.
        /// </summary>
        internal void WaitToWrite(Func<bool> abandoned)
        {
            if (Interlocked.Exchange(ref _waitedToWrite, 1) != 0) return;
            if (!_write.Line.WaitFor(_write.Ticket, abandoned)) _write.Line.SkipBefore(_write.Ticket);
        }

        /// <summary>This job has written, blocked or ended: the next one may begin and write. Cheap once passed (per record).</summary>
        internal void Pass()
        {
            _begin.Pass();
            _write.Pass();
        }

        private sealed class Lines(Func<long> clock)
        {
            public long Issued;   // last ticket handed out (the same ticket in both lines)
            public long Begun;    // turns begun so far (JobTurn.BeginOrder)
            public readonly Line Begin = new(clock);
            public readonly Line Write = new(clock);
        }

        /// <summary>One job's ticket in one line.</summary>
        private sealed class Place(Line line, long ticket)
        {
            public readonly Line Line = line;
            public readonly long Ticket = ticket;
            private int _passed;

            public bool Passed => Volatile.Read(ref _passed) != 0;

            public void Pass()
            {
                if (Interlocked.Exchange(ref _passed, 1) == 0) Line.Pass(Ticket);
            }

            /// <summary>Passes on its own at <paramref name="timestamp"/> (<see cref="System.Diagnostics.Stopwatch"/> ticks) unless passed sooner.</summary>
            public void PassBy(long timestamp)
            {
                if (!Passed) Line.PassBy(Ticket, timestamp);
            }
        }

        /// <summary>Tickets passing in order: <c>_through</c> is the last ticket all of whose predecessors passed.</summary>
        private sealed class Line(Func<long> clock)
        {
            /// <summary>Now, in <see cref="System.Diagnostics.Stopwatch"/> ticks (a test's own clock under the seam).</summary>
            public readonly Func<long> Now = clock;
            private int _waiting;
            private long _checks;
            public int Waiting => Volatile.Read(ref _waiting);
            public long Checks => Interlocked.Read(ref _checks);
            private long _through;
            private readonly HashSet<long> _passed = [];
            private readonly Dictionary<long, long> _passAt = [];   // ticket -> Stopwatch timestamp it passes by itself

            /// <summary>True once every ticket before <paramref name="ticket"/> has passed; false when the wait gave up.</summary>
            public bool WaitFor(long ticket, Func<bool> stopping)
            {
                long started = Now();
                lock (this)
                {
                    while (true)
                    {
                        Interlocked.Increment(ref _checks);
                        long nextDue = PassDueLocked();
                        if (_through >= ticket - 1) return true;
                        var left = MaxWait - Ticks(Now() - started);
                        if (left <= TimeSpan.Zero || stopping()) return false;
                        var wait = left < Slice ? left : Slice;
                        if (nextDue != long.MaxValue)
                        {
                            var due = Ticks(nextDue - Now());
                            if (due < wait) wait = due < TimeSpan.Zero ? TimeSpan.Zero : due;
                        }
                        Interlocked.Increment(ref _waiting);
                        try { Monitor.Wait(this, wait); }
                        finally { Interlocked.Decrement(ref _waiting); }
                    }
                }
            }

            /// <summary><paramref name="ticket"/> passes by itself at <paramref name="timestamp"/>; the waiters enforce it.</summary>
            public void PassBy(long ticket, long timestamp)
            {
                lock (this)
                {
                    if (ticket <= _through || _passed.Contains(ticket)) return;
                    _passAt[ticket] = timestamp;
                    Monitor.PulseAll(this);
                }
            }

            /// <summary>Passes every ticket whose time has come; returns the earliest timestamp still pending.</summary>
            private long PassDueLocked()
            {
                if (_passAt.Count == 0) return long.MaxValue;
                long now = Now(), next = long.MaxValue;
                List<long>? due = null;
                foreach (var (t, at) in _passAt)
                {
                    if (at <= now) (due ??= []).Add(t);
                    else if (at < next) next = at;
                }
                if (due is not null)
                {
                    foreach (var t in due) { _passAt.Remove(t); if (t > _through) _passed.Add(t); }
                    AdvanceLocked();
                }
                return next;
            }

            private static TimeSpan Ticks(long stopwatchTicks)
                => TimeSpan.FromSeconds((double)stopwatchTicks / System.Diagnostics.Stopwatch.Frequency);

            /// <summary>Gave up on the tickets before <paramref name="ticket"/>: they no longer hold anyone up.</summary>
            public void SkipBefore(long ticket)
            {
                lock (this)
                {
                    if (_through < ticket - 1) _through = ticket - 1;
                    _passed.RemoveWhere(t => t <= _through);
                    AdvanceLocked();
                }
            }

            public void Pass(long ticket)
            {
                lock (this)
                {
                    _passAt.Remove(ticket);
                    if (ticket > _through) _passed.Add(ticket);
                    AdvanceLocked();
                }
            }

            private void AdvanceLocked()
            {
                while (_passed.Remove(_through + 1)) _passAt.Remove(++_through);
                if (_passAt.Count > 0)
                {
                    List<long>? stale = null;
                    foreach (var t in _passAt.Keys) if (t <= _through) (stale ??= []).Add(t);
                    if (stale is not null) foreach (var t in stale) _passAt.Remove(t);
                }
                Monitor.PulseAll(this);
            }
        }
    }
    /// <summary>Test seam: the baseline of <paramref name="session"/> as a job runspace would capture it at open.</summary>
    internal static object CaptureBaseline(SessionState session) => Baseline.Capture(session);

    /// <summary>Test seam: <see cref="EndJob"/>'s verdict on a runspace captured by <see cref="CaptureBaseline"/>: true = reusable.</summary>
    internal static bool RestoreBaseline(object baseline, SessionState session) => ((Baseline)baseline).Restore(session);

    /// <summary>
    /// What a job runspace held when it opened, and THE test of whether a finished job left it as it was
    /// (<see cref="Restore"/>). State is compared through <see cref="StateStamp"/>: by identity, and for the shell-state
    /// globals (<see cref="BashShellState.AllGlobalNames"/>) and the location stack also by content. Identity alone
    /// (<c>ReferenceEquals</c>) missed a job that changed an object IN PLACE - <c>trap</c> adds to the
    /// <c>$global:BashTrapHandlers</c> dictionary, <c>alias</c> to <c>$global:BashUserAliases</c>, <c>pushd</c> pushes on
    /// the runspace's location stack - so the runspace went back to the idle set and the next job given it would run with
    /// the last job's traps, aliases and directory stack (a job is a fresh subshell in bash). Content is checked only
    /// there: PowerShell's own collections (<c>$Error</c>) change in every job and are invisible to bash.
    /// Guard: BackgroundJobRunspaceTests (Baseline_*); spec background-jobs.md section 12.5.
    /// </summary>
    private sealed class Baseline
    {
        private static readonly HashSet<string> ContentChecked = new(BashShellState.AllGlobalNames, StringComparer.OrdinalIgnoreCase);

        private readonly Dictionary<string, StateStamp> _variables;
        private readonly Dictionary<string, object> _commands;
        private readonly StateStamp _locationStack;

        /// <summary>False once a job left state that cannot be undone; the runspace is then closed, not reused.</summary>
        public bool Clean = true;

        private Baseline(Dictionary<string, StateStamp> variables, Dictionary<string, object> commands, StateStamp locationStack)
        {
            _variables = variables;
            _commands = commands;
            _locationStack = locationStack;
        }

        public static Baseline Capture(ProviderIntrinsics provider, PathIntrinsics? path)
        {
            var variables = new Dictionary<string, StateStamp>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in Variables(provider)) variables[v.Name] = StateStamp.Of(v.Value, byContent: ContentChecked.Contains(v.Name));
            var commands = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, info) in Commands(provider)) commands[key] = info;
            return new Baseline(variables, commands, StateStamp.Of(LocationStack(path), byContent: true));
        }

        public static Baseline Capture(SessionState session) => Capture(session.InvokeProvider, session.Path);

        public bool Restore(SessionState session, bool dropNewCommands = false)
        {
            // pushd/popd in the job: the runspace's location stack is not put back (the next job's `dirs` showed it).
            if (!_locationStack.Matches(LocationStack(session.Path))) return false;
            var provider = session.InvokeProvider;
            foreach (var v in Variables(provider))
            {
                if (!_variables.TryGetValue(v.Name, out var was))
                {
                    if (v.Name == "BashBgLastPid") return false;
                    try { session.PSVariable.Remove("global:" + v.Name); } catch (Exception) { }
                }
                else if ((v.Options & (ScopedItemOptions.ReadOnly | ScopedItemOptions.Constant)) != 0)
                {
                    // It cannot be put back here, so it must not have changed. $HOME is set at every hand-out (Bind), and
                    // $? is PowerShell's status of the last statement. REGRESSION: a changed one stayed for the next user.
                    if (v.Name is not ("HOME" or "?") && !Equals(was.Value, v.Value)) return false;
                }
                else if (!ReferenceEquals(was.Value, v.Value))
                {
                    // The job started jobs of its own: their records are in this runspace's job table.
                    if (v.Name == "BashBgLastPid") return false;
                    try { v.Value = was.Value; } catch (Exception) { }
                }
                else if (was.ByContent && !was.Matches(v.Value))
                {
                    // The same object, changed in place (a trap, an alias, an array element): its old content is gone.
                    return false;
                }
            }
            int seen = 0;
            List<string>? added = null;
            foreach (var (key, info) in Commands(provider))
            {
                if (!_commands.TryGetValue(key, out var was))
                {
                    if (!dropNewCommands) return false;
                    (added ??= []).Add(key);
                    continue;
                }
                if (!ReferenceEquals(was, info)) return false;
                seen++;
            }
            // After the walk: removing while the provider enumerates would change what it walks.
            if (added is not null)
                foreach (var key in added)
                {
                    try { provider.Item.Remove((key[0] == 'f' ? "function:" : "alias:") + WildcardPattern.Escape(key[2..]), false); }
                    catch (Exception) { return false; }
                }
            return seen == _commands.Count;
        }

        /// <summary>The runspace's default location stack (what <c>pushd</c> pushes on), as paths; none without a session.</summary>
        private static string[]? LocationStack(PathIntrinsics? path)
        {
            if (path is null) return null;
            try
            {
                var paths = new List<string>();
                foreach (var p in path.LocationStack(null)) paths.Add(p.Path);
                return paths.ToArray();
            }
            catch (Exception) { return null; }
        }

        private static IEnumerable<PSVariable> Variables(ProviderIntrinsics provider)
        {
            foreach (var item in provider.ChildItem.Get("variable:", false))
                if (item.BaseObject is PSVariable v) yield return v;
        }

        private static IEnumerable<(string, object)> Commands(ProviderIntrinsics provider)
        {
            foreach (var item in provider.ChildItem.Get("function:", false))
                if (item.BaseObject is CommandInfo c) yield return ("f:" + c.Name, c);
            foreach (var item in provider.ChildItem.Get("alias:", false))
                if (item.BaseObject is CommandInfo c) yield return ("a:" + c.Name, c);
        }
    }
}

/// <summary>
/// One piece of job-runspace state as it was at a moment: the value itself and, when asked for, a shallow copy of its
/// content (a dictionary's keys and values, a list's elements). <see cref="Matches"/> then tells whether a value that is
/// the SAME object still holds the same content - what <c>ReferenceEquals</c> alone could not see once a job changed a
/// table in place (<c>BashJobRunspaces.Baseline</c>).
/// </summary>
internal sealed class StateStamp
{
    private readonly object?[]? _content;

    private StateStamp(object? value, object?[]? content)
    {
        Value = value;
        _content = content;
    }

    /// <summary>True when the content was copied: <see cref="Matches"/> then compares it element by element.</summary>
    public bool ByContent => _content is not null;

    /// <summary>The value as it was (the object itself, not a copy).</summary>
    public object? Value { get; }

    /// <summary>The stamp of <paramref name="value"/>; with <paramref name="byContent"/> its content is copied too.</summary>
    public static StateStamp Of(object? value, bool byContent) => new(value, byContent ? Content(value) : null);

    /// <summary>
    /// True when <paramref name="current"/> holds what the stamped value held: element by element (<see cref="object.Equals(object?, object?)"/>)
    /// for a stamp taken by content, else the value itself.
    /// </summary>
    public bool Matches(object? current)
    {
        if (_content is null) return Equals(Unwrap(Value), Unwrap(current));
        var now = Content(current);
        if (now is null || now.Length != _content.Length) return false;
        for (int i = 0; i < now.Length; i++)
            if (!Equals(Unwrap(_content[i]), Unwrap(now[i]))) return false;
        return true;
    }

    /// <summary>A shallow copy of a collection's content (a dictionary as key, value, key, value), or null for anything else.</summary>
    private static object?[]? Content(object? value)
    {
        switch (Unwrap(value))
        {
            case null:
            case string:
                return null;
            case System.Collections.IDictionary d:
            {
                var items = new List<object?>(d.Count * 2);
                foreach (System.Collections.DictionaryEntry e in d) { items.Add(e.Key); items.Add(e.Value); }
                return items.ToArray();
            }
            case System.Collections.IEnumerable list:
            {
                var items = new List<object?>();
                foreach (var item in list) items.Add(item);
                return items.ToArray();
            }
            default:
                return null;
        }
    }

    private static object? Unwrap(object? value) => value is PSObject p ? p.BaseObject : value;
}
