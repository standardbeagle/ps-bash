namespace PsBash.Core.Parser;

// The PowerShell text of output redirects and of the descriptor table, of a redirect that could not be opened, and of the
// block a redirected body runs in. Input redirects and the shared stdin: PsBuild.Stdin.cs.
public static partial class PsBuild
{
    // ───────────────────────── Stdout to stderr (`>&2`) ──────────────────────────

    /// <summary>
    /// The tail stage that sends a command's stdout to bash's stderr (<c>cmd &gt;&amp;2</c>): each
    /// record becomes an error-stream record (<c>Write-BashHostStderr</c>), so a LATER <c>2&gt;</c>
    /// on an enclosing command, <c>2&gt;&amp;1</c>, or <c>2&gt;/dev/null</c> applies to it as bash
    /// expects, while <c>$?</c> and the exit status stay the command's own.
    /// </summary>
    public const string StdoutToStderrStage = " | Write-BashHostStderr";

    /// <summary>
    /// A bare <c>2&gt;&amp;1</c> (stderr to the terminal's stdout): PowerShell's merge plus a stage
    /// that turns each merged error record into a stdout text record. Left as ErrorRecords, an
    /// enclosing <c>2&gt; f</c> stage or a capture would read them as stderr again —
    /// <c>{ echo e &gt;&amp;2; } 2&gt;&amp;1</c> under an outer <c>2&gt; f</c> wrote <c>e</c> to f.
    /// </summary>
    public const string MergeStderrIntoStdout = " 2>&1 | Invoke-BashRedirect -MergeErrors";

    /// <summary>
    /// The <c> | Invoke-BashFdRoute</c> stage: a command's final fd 1 / fd 2 when one names a table descriptor, a closed
    /// descriptor, or the two are swapped (PsEmitter.TryAppendModelledRedirectTail resolves the list left to right).
    /// Each destination is <c>out</c>, <c>err</c>, <c>null</c>, <c>close</c>, <c>pass</c> (a file stage follows) or a
    /// descriptor number; <paramref name="name"/> is the command's, for a closed stdout's write error.
    /// </summary>
    public static string FdRouteStage(string outDest, string errDest, string? name)
    {
        var sb = new System.Text.StringBuilder(" | Invoke-BashFdRoute");
        if (outDest != "out") sb.Append(" -Out ").Append(SingleQuote(outDest));
        if (errDest != "err") sb.Append(" -Err ").Append(SingleQuote(errDest));
        if (outDest == "close" && !string.IsNullOrEmpty(name)) sb.Append(" -Name ").Append(SingleQuote(name));
        return sb.ToString();
    }

    /// <summary>
    /// <c>cmd 3&gt;f</c>, <c>{ ...; } 3&gt;&amp;1</c>: numbered descriptors opened (<paramref name="opens"/>, in the list's
    /// order) for one command only. What those descriptors named before is saved first and put back after
    /// (<c>exec 3&gt;a; cmd 3&gt;b; echo &gt;&amp;3</c> writes to a), the command's status kept.
    /// <para>An open that fails (<c>3&gt;&amp;5</c> with 5 not open, <c>3&gt;/nodir/f</c>, <c>3&gt;$v</c> ambiguous) fails the
    /// command: status 1, the later opens are not made and the command never runs; its report goes through the open's
    /// FailTail (<see cref="RedirectFailure"/>: <c>echo y 2&gt;/dev/null 3&gt;&amp;5</c> is silent, <c>2&gt;e 3&gt;&amp;5</c>
    /// writes it into e). The command ran anyway, status 0. The failure raises <see cref="RedirectFailedVariable"/> for the
    /// one errexit / ERR check after the statement (<see cref="RedirectFailureChecked"/>): <c>set -e; cmd 3&gt;/nodir/f;
    /// echo after</c> ends with status 1. <paramref name="clearsNested"/>: the command has no redirection of its own that
    /// reports, so a flag a nested command left (a failed open in a condition) is not this command's failure once its
    /// opens succeeded (as <see cref="FdOpensGated"/>).</para>
    /// </summary>
    public static string ScopedDescriptors(IEnumerable<int> fds, IReadOnlyList<(string Open, string? FailTail)> opens, string command,
        bool clearsNested)
    {
        var sb = new System.Text.StringBuilder("& { $__psbash_fdSave = Save-BashFd ").Append(string.Join(",", fds)).Append("; ");
        if (opens.Count == 0) sb.Append("$__psbash_fdOk = $true; ");
        for (int i = 0; i < opens.Count; i++)
        {
            var (open, failTail) = opens[i];
            string step = failTail is { Length: > 0 }
                // The open's own report is held and written through the tail of the redirects before it.
                ? "$__psbash_fdErr = @(" + open + " 2>&1); $__psbash_fdOk = $global:LASTEXITCODE -eq 0; if (-not $__psbash_fdOk) { "
                  + "& { foreach ($__psbash_fdE in $__psbash_fdErr) { Write-BashHostStderr ([string]$__psbash_fdE) } }" + failTail + " }"
                : open + "; $__psbash_fdOk = $global:LASTEXITCODE -eq 0";
            sb.Append(i == 0 ? step : "if ($__psbash_fdOk) { " + step + " }").Append("; ");
        }
        return sb.Append("try { if ($__psbash_fdOk) { ").Append(command)
            .Append(clearsNested ? "; " + RedirectFailedVariable + " = $false" : "").Append(" } else { $global:LASTEXITCODE = 1; ")
            .Append(RedirectFailedVariable).Append(" = $true } } finally { $__psbash_fdRc = $global:LASTEXITCODE; ")
            .Append("Restore-BashFd $__psbash_fdSave; $global:LASTEXITCODE = $__psbash_fdRc } }").ToString();
    }

    // ───────────────────────── Redirect target without output ──────────────────────────

    /// <summary>
    /// Opens a <c>&gt; file</c> / <c>&gt;&gt; file</c> target for a command that writes NOTHING (<c>:</c>,
    /// <c>true</c>, <c>false</c>, a bare <c>&gt; f</c>): <c>@() | Invoke-BashRedirect -Path f [-Append]</c>.
    /// The cmdlet opens its target in <c>BeginProcessing</c> (truncate, or create for <c>-Append</c>)
    /// whether or not a record arrives, which is exactly bash's "a redirection creates the file".
    /// </summary>
    public static string TouchRedirectTarget(string target, bool append, bool force = false) =>
        "@() | Invoke-BashRedirect -Path " + target + (append ? " -Append" : "") + (force ? " -Force" : "");

    // ───────────────────────── Descriptor table steps ──────────────────────────

    /// <summary>
    /// <c>Invoke-BashExecFd N 'OP' TARGET</c>: open, duplicate or close numbered descriptor <paramref name="fd"/> in the
    /// shell's descriptor table (operator <c>&lt;&lt;&lt;</c>: TARGET is the text to read). <paramref name="targetArg"/> is an
    /// emitted argument (a quoted word, or a parenthesized expression).
    /// </summary>
    public static string ExecFd(int fd, string op, string targetArg) =>
        "Invoke-BashExecFd " + fd.ToString(System.Globalization.CultureInfo.InvariantCulture) + " " + SingleQuote(op) + " " + targetArg;

    /// <summary><c>{name}OP TARGET</c>: the runtime allocates a descriptor (10 up), opens it and stores its number in name.</summary>
    public static string ExecFdNamed(string variable, string op, string targetArg) =>
        "Invoke-BashExecFd -Variable " + SingleQuote(variable) + " -Operator " + SingleQuote(op) + " -Target " + targetArg;

    /// <summary><c>N&gt;&amp;-</c>: close descriptor <paramref name="fd"/>.</summary>
    public static string ExecFdClose(int fd) => ExecFd(fd, ">&", "'-'");

    /// <summary>
    /// <c>cmd 0&lt;&gt; f</c> / <c>{ ...; } 0&lt;&gt; f</c>: f is opened for reading and writing BEFORE <paramref name="ok"/> reads
    /// it - created when missing, never truncated. When it cannot be opened (<c>/nodir/f</c>) that open's report is the
    /// only one (status 1) and <paramref name="ok"/> never runs: it read the file again and reported a second time.
    /// </summary>
    public static string ReadWriteInputOpen(string target, string ok) =>
        "$global:LASTEXITCODE = 0; " + TouchRedirectTarget(target, append: true) + "; if ($global:LASTEXITCODE -eq 0) { " + ok + " }";

    /// <summary>
    /// The <c> | Invoke-BashRedirect …</c> stage that applies a command's final stdout/stderr
    /// destinations (see <c>PsEmitter.AppendRedirectTail</c>). Targets are emitted ARGUMENT-mode
    /// words (<c>'f'</c>, <c>$env:d/f</c>, <c>$null</c>); <paramref name="stdoutPath"/> null = stdout
    /// passes through, <c>"$null"</c> = discarded. <paramref name="truncate"/> / <paramref name="touch"/>
    /// are superseded targets, passed through <see cref="ArgWordArray"/> so each stays an argument.
    /// <paramref name="openPlan"/> (null: none needed) is the order bash opens the targets in and where each open error
    /// is reported (PsEmitter.RedirectOpenPlan, PsBash.Cmdlets.RedirectOpenPlan).
    /// </summary>
    public static string RedirectStage(
        string? stdoutPath, bool append, string? errorPath, bool errorAppend, bool passErrors,
        IReadOnlyList<string> truncate, IReadOnlyList<string> touch,
        bool force = false, bool errorForce = false, string? openPlan = null, bool readWrite = false, bool errorReadWrite = false)
    {
        var sb = new System.Text.StringBuilder(" | Invoke-BashRedirect");
        if (stdoutPath is not null)
        {
            sb.Append(" -Path ").Append(stdoutPath);
            if (append) sb.Append(" -Append");
            if (force) sb.Append(" -Force");
            if (readWrite) sb.Append(" -ReadWrite");
        }
        if (errorPath is not null)
        {
            sb.Append(" -ErrorPath ").Append(errorPath);
            if (errorAppend) sb.Append(" -ErrorAppend");
            if (errorForce) sb.Append(" -ErrorForce");
            if (errorReadWrite) sb.Append(" -ErrorReadWrite");
        }
        if (passErrors) sb.Append(" -PassErrors");
        if (truncate.Count > 0) sb.Append(" -Truncate ").Append(ArgWordArray(truncate));
        if (touch.Count > 0) sb.Append(" -Touch ").Append(ArgWordArray(touch));
        if (openPlan is not null) sb.Append(" -OpenPlan ").Append(SingleQuote(openPlan));
        return sb.ToString();
    }

    /// <summary>The global a redirect that could not be opened raises (Invoke-BashRedirect's
    /// <c>RedirectFailedVariable</c>, <see cref="InputRedirectGuard"/>), read by <see cref="RedirectFailureChecked"/>.</summary>
    public const string RedirectFailedVariable = "$global:__BashRedirectFailed";

    /// <summary>
    /// The statement that lowers <see cref="RedirectFailedVariable"/> once a command ran whose own redirect did not fail:
    /// a failure inside its words that was already handled (<c>: "$(cat &lt; missing || true)" &lt; f</c>) is not its own.
    /// </summary>
    public const string LowerRedirectFailure = RedirectFailedVariable + " = $false";

    /// <summary>
    /// A redirection that failed before the command runs: <paramref name="message"/> (a PowerShell string expression) as
    /// a shell diagnostic, written through <paramref name="failTail"/> - the stdout/stderr redirects written BEFORE the
    /// failing one, which bash has applied when it reaches it, so the report goes where fd 2 points at that point of the
    /// list - then status 1 and <paramref name="onFail"/>. The one report path of every pre-command redirect check
    /// (<see cref="InputRedirectFailure"/>, <see cref="DescriptorInputGuard"/>, <see cref="ScopedDescriptors"/>).
    /// </summary>
    public static string RedirectFailure(string message, string? failTail, string? onFail = null)
    {
        string report = ShellDiagnosticLine(message);
        if (failTail is { Length: > 0 }) report = "& { " + report + " }" + failTail;
        return report + "; $global:LASTEXITCODE = 1" + (onFail is null ? "" : "; " + onFail);
    }

    /// <summary>
    /// <c>: &gt;&amp;7</c>, <c>true 2&gt;/dev/null &gt;&amp;7</c>: a command that writes nothing still makes its redirections, so a
    /// copy of descriptor <paramref name="fd"/> that is not open fails it - <c>N: Bad file descriptor</c> through
    /// <paramref name="failTail"/> (<see cref="RedirectFailure"/>), status 1. The copy was skipped (status 0), so
    /// <c>if { true &gt;&amp;7; } 2&gt;/dev/null</c> said 7 was open.
    /// </summary>
    public static string DescriptorCheck(int fd, string? failTail)
    {
        string n = fd.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return "Test-BashFd " + n + "; if ($global:LASTEXITCODE -ne 0) { "
            + RedirectFailure(SingleQuote(n + ": Bad file descriptor"), failTail, RedirectFailedVariable + " = $true") + " }";
    }

    /// <summary><paramref name="step"/> only while the status is 0: a redirection after one that failed is never made.</summary>
    public static string WhileRedirectsSucceed(string step) => "if ($global:LASTEXITCODE -eq 0) { " + step + " }";

    /// <summary>
    /// Give a statement-list command (a builtin the emitter expands inline: <c>cd</c>, <c>eval</c>,
    /// <c>source</c>, <c>read</c>, …) its redirect tail: <c>. { statements } 2&gt;$null</c>. Dot-sourced, not
    /// <c>&amp; { }</c>, so the builtin's side effects (variables, functions, cwd) land in the caller's scope;
    /// a bare tail after a statement list would bind only to its LAST statement.
    /// </summary>
    public static string WithRedirectTail(string statements, Action<System.Text.StringBuilder> appendTail)
    {
        var sb = new System.Text.StringBuilder(". { ").Append(statements).Append(" }");
        appendTail(sb);
        return sb.ToString();
    }

    /// <summary>
    /// Set while a body that a redirect put in a script block (<c>{ return 6; } 2&gt;x</c> is <c>. { ... } 2&gt;$null</c>)
    /// may have left by a PowerShell <c>return</c>, which leaves only that block: <see cref="GroupPassingReturn"/>.
    /// </summary>
    public const string GroupReturnVar = "$global:__PsBashGroupReturn";

    /// <summary>
    /// The body of such a block: <see cref="GroupReturnVar"/> is raised when it starts and cleared at its end, so it is
    /// still raised after the block only when a return left the body midway. A redirect that fails before the body runs
    /// (<c>{ return 6; } &gt;/nonexistent/x</c>, <c>return 6 &lt;missing</c>) leaves it clear: bash goes on (status 1).
    /// </summary>
    public static string GroupBody(string body) => GroupReturnVar + " = $true; " + body.TrimEnd(' ', ';') + "; " + GroupReturnVar + " = $false";

    /// <summary>
    /// The block (<paramref name="construct"/>, whose body went through <see cref="GroupBody"/>) with what makes a
    /// <c>return</c> in it leave the caller: the flag is cleared before it, and still raised after it only when the body
    /// left by a <c>return</c>, so the caller returns too (bash: <c>f() { { return 6; } 2&gt;/dev/null; echo no; }</c> returns 6).
    /// The flag is raised again after the check, for an enclosing block whose body goes on (a function called in it may
    /// have run blocks of its own). A <c>break</c> leaves past the check, as it should.
    /// </summary>
    public static string GroupPassingReturn(string construct) =>
        GroupReturnVar + " = $false; " + construct + "; if (" + GroupReturnVar + ") { return }; " + GroupReturnVar + " = $true";
}
