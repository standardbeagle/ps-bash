namespace PsBash.Core.Parser;

// The PowerShell text that gives a command its stdin: the pipe of a stage, the shared stdin of a compound command, and the
// input redirects with their guards. Output redirects: PsBuild.Redirects.cs.
public static partial class PsBuild
{
    // ───────────────────── Compound-command stdin (shared cursor) ──────────────────────
    // Stage stdin model (docs/specs/emitter-strategy.md "Stage stdin"). A pipe stage's input is `$input` of the
    // stage's OWN script block only: any block nested inside it (a redirect's `. { }`, a guard, a loop, a function, a
    // `$( )`) sees an empty one. So the stage's block hands it on at once, in exactly one of three ways, all built here:
    //   * StdinScope / StdinScopeLazy: a compound stage turns it into the shared stdin cursor every reader consumes;
    //   * ForwardStageInput: a simple stage's wrapper pipes it into the one command it wraps;
    //   * DrainStageInput: a stage whose stdin is something else (its own `< f`, a command that never reads) drops it.
    // PsBuild is the only place the emitted text names `$input` (PsBuildStageStdinGuardTests).

    /// <summary>The records piped into a pipe stage's own script block. Only the primitives below use it.</summary>
    public const string StageInput = "$input";

    /// <summary>The prefix that pipes a stage block's input into the one command it wraps (see <see cref="ForwardStageInput"/>).</summary>
    public const string ForwardedStageInput = StageInput + " | ";

    /// <summary>
    /// A simple command inside its pipe stage's script block (an env prefix's save/restore, a splat prelude, a subshell
    /// guard): the block's input is piped into the command, which PowerShell would otherwise never hand it.
    /// </summary>
    public static string ForwardStageInput(string command) => ForwardedStageInput + command;

    public static string ForwardStageInputIfAny(string command) => ForwardStageInputIfAny(command, "");

    /// <summary>
    /// <see cref="ForwardStageInputIfAny(string)"/> with <paramref name="feed"/> (<c>"stage | "</c>) between the input
    /// and the command when there is input: a native program's records become its exact stdin bytes
    /// (<see cref="NativeStdinFeed"/>).
    /// </summary>
    public static string ForwardStageInputIfAny(string command, string feed) =>
        "$__psbash_in = @(" + StageInput + "); if ($__psbash_in.Count -gt 0) { $__psbash_in | " + feed + command + " } else { " + command + " }";

    /// <summary>
    /// A pipe stage whose stdin is not the pipe (<c>… | cmd &lt; f</c>, <c>… | seq 3</c>): the block drains the upstream
    /// records (so the producer is not refused) and runs <paramref name="body"/> once, as bash does.
    /// </summary>
    public static string DrainStageInput(string body) => "& { $null = @(" + StageInput + "); " + body + " }";

    /// <summary>
    /// A here-text on a command that reads no stdin (<c>echo hi &lt;&lt;&lt; x</c>, <c>true &lt;&lt;EOF</c>): the body
    /// <paramref name="hereText"/> is evaluated (bash expands it) and discarded, then <paramref name="command"/> runs on its
    /// own. Piped into the command, PowerShell refused the records (no pipeline-input parameter) or rejected the script
    /// (an expression is no pipe element).
    /// </summary>
    public static string DiscardHereText(string hereText, string command) => "$null = " + hereText + "; " + command;

    /// <summary>
    /// A pipeline source that yields what is LEFT of the compound command's shared stdin
    /// (<c>$global:__BashStdIn</c>, a <c>Queue[object]</c> of the original records), one record at a
    /// time. Prepended (<c>feed | cmd</c>) to a stdin-reading command inside a stdin scope. Lazy:
    /// a consumer that stops the pipeline early (<c>head</c>) leaves the rest queued, and
    /// <c>read</c> / a later command advance the same cursor. Empty queue = empty input (EOF).
    /// Each record is taken with ONE atomic <c>TryDequeue</c> (<c>StdinCursor.TryDequeue</c> / <c>Queue.TryDequeue</c>): a
    /// background job reads the same cursor, and <c>Count -gt 0</c> then <c>Dequeue()</c> let it take the record in
    /// between, so <c>Dequeue</c> threw at end of input (guard: SharedStdinTakeGuardTests).
    /// </summary>
    public const string StdinFeed =
        "& { $__psbash_q = $global:__BashStdIn; $__psbash_r = $null; while ($__psbash_q -and $__psbash_q.TryDequeue([ref]$__psbash_r)) { $__psbash_r } }";

    /// <summary>
    /// Wrap <paramref name="body"/> so it runs with the incoming pipeline (<c>$input</c>) as ITS stdin:
    /// the previous queue is saved, a fresh one filled from <c>$input</c> (the records are kept as
    /// objects), and the previous queue is restored in a <c>finally</c> so a nested compound pipe stage
    /// never clobbers its parent's stdin. The result is a statement list for the inside of a
    /// <c>&amp; { … }</c> block — the block is what receives the pipeline.
    /// </summary>
    /// <param name="body">The statements that read the pipeline as their stdin.</param>
    /// <param name="saveVar">The variable that holds the previous queue. A DOT-SOURCED scope shares its caller's
    /// variables, so it needs a name of its own or a nested one overwrites the outer save.</param>
    /// <param name="source">The records that become the stdin: the incoming pipeline, or an array expression (a read loop's
    /// own <c>&lt; file</c> run inline, so a <c>return</c> in it still leaves the function).</param>
    public static string StdinScope(string body, string saveVar = "__psbash_stdin_prev", string source = StageInput) =>
        "$" + saveVar + " = Get-Variable -Name __BashStdIn -Scope Global -ValueOnly -ErrorAction SilentlyContinue; "
        + "$global:__BashStdIn = [System.Collections.Generic.Queue[object]]::new(); "
        + "foreach ($__psbash_stdin_line in " + source + ") { $global:__BashStdIn.Enqueue($__psbash_stdin_line) }; "
        + "try { " + body + " } finally { $global:__BashStdIn = $" + saveVar + " }";

    /// <summary>
    /// A <c>while read</c> loop's condition over the shared stdin: the next LINE (null at end of input), taken through the
    /// same cursor every other reader in the loop advances (<c>SharedStdinLine.Next</c>). At the end of input it leaves the
    /// unterminated last line in <see cref="ReadLoopRest"/>, which must exist (<c>[ref]</c>).
    /// </summary>
    public const string SharedStdinNextLine = "[PsBash.Cmdlets.SharedStdinLine]::Next($global:__BashStdIn, [ref]" + ReadLoopRest + ")";

    /// <summary>What the <c>read</c> that ends a loop over the shared stdin assigns. One name for every loop: it is read
    /// right after the call that set it, so a loop nested in the body cannot come between.</summary>
    public const string ReadLoopRest = "$__psbash_rest";

    /// <summary><see cref="SharedStdinNextLine"/> for a <c>read</c> without <c>-r</c>: continued lines joined, quoted characters protected (<c>ReadFields.Escape</c>).</summary>
    public const string SharedStdinNextEscapedLine = "[PsBash.Cmdlets.SharedStdinLine]::NextEscaped($global:__BashStdIn, [ref]" + ReadLoopRest + ")";

    /// <summary>The object that makes the lines of a read loop over records (<c>ReadLoopJoiner</c>); <paramref name="raw"/>: <c>read -r</c>.</summary>
    public static string NewReadLoopJoiner(bool raw) => "[PsBash.Cmdlets.ReadLoopJoiner]::new(" + (raw ? "$true" : "$false") + ")";

    /// <summary>
    /// The value(s) a <c>read</c> takes from <paramref name="line"/> (<c>ReadFields</c>): one string, or with
    /// <paramref name="count"/> above 1 an array. <paramref name="ifs"/> is the expression of an <c>IFS=</c> prefix, null
    /// for the shell's own <c>$IFS</c>.
    /// </summary>
    public static string ReadFields(string line, int count, bool escaped, string? ifs)
    {
        string flag = escaped ? "$true" : "$false";
        string tail = ifs is null ? ")" : ", " + ifs + ")";
        return count == 1
            ? "[PsBash.Cmdlets.ReadFields]::One(" + line + ", " + flag + tail
            : "[PsBash.Cmdlets.ReadFields]::Split(" + line + ", " + count + ", " + flag + tail;
    }

    /// <summary>
    /// The first statement of a background job run in a host process of its own whose shell offered it the compound's
    /// stdin: the job's stdin is that pipe (<c>BackgroundJobStdin.Adopt</c>; <paramref name="token"/> from
    /// <c>PipeHandoff</c>).
    /// </summary>
    public static string AdoptJobStdin(string token)
        => "$global:__BashStdIn = [PsBash.Cmdlets.BackgroundJobStdin]::Adopt(" + SingleQuote(token) + ")";

    private static readonly System.Text.RegularExpressions.Regex SharedStdinReaderPattern = new(
        @"__BashStdIn|\bInvoke-Bash(?:Read|Mapfile)\b(?!-)|\bResolve-BashCommand -Fed\b",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// True when text emitted INSIDE a stdin scope shows a reader of that stdin: a fed reader (<see cref="StdinFeed"/>), a
    /// <c>read</c> / <c>mapfile</c>, a read loop over it, or a run-time command name that may turn out to read it. This is
    /// the TEXT half of the emitter's stdin probe and must only be asked through it (PsEmitter.ProbeStdinScope, guarded by
    /// PsBuildStageStdinGuardTests): a command whose text shows no reader may still read -- a function, a program, eval /
    /// source text -- and only the probe knows about those. Asked alone, this said "reads nothing" for
    /// <c>while read a; do f; done</c> with <c>f() { read b; }</c>, and the loop streamed past f's read.
    /// </summary>
    public static bool ReadsSharedStdin(string emitted) => SharedStdinReaderPattern.IsMatch(emitted);

    /// <summary>
    /// <see cref="InputRedirectGuard"/> without its own scope, for a loop whose variables must stay in the caller's scope
    /// (a function's `local`s are plain PowerShell variables). Once the loop ran, a failure nested in its body that the
    /// body already handled is not the loop's own (<see cref="RedirectFailedVariable"/> is lowered, as in
    /// <see cref="SimpleInputRedirectGuard"/>).
    /// </summary>
    public static string InputRedirectGuardInline(string target, string ok, string? onFail = null, string? failTail = null) =>
        "$__psbash_ir = [string](Write-Output " + target + "); Invoke-BashTest -e $__psbash_ir; if ($global:LASTEXITCODE -eq 0) { " + ok
        + "; " + LowerRedirectFailure
        + " } else { " + InputRedirectFailure(failTail, onFail) + " }";
    /// <summary>
    /// A subshell's <c>&lt; file</c> that cannot be opened fails the command: bash reports
    /// <c>file: No such file or directory</c>, sets status 1 and never runs the body. The failure raises
    /// <see cref="RedirectFailedVariable"/>, as a failed output open does, for the ERR trap / errexit check that
    /// <see cref="RedirectFailureChecked"/> puts after the statement (a check inside this <c>&amp; { }</c> block could
    /// not leave a function or subshell). <paramref name="clearsNested"/>: no output redirect of this command reports
    /// on the flag after the body (Invoke-BashRedirect clears it when its own open worked), so a nested failure the body
    /// already handled (<c>{ { cat; } &lt; missing || :; } &lt; in</c>) is cleared here, not taken for this command's.
    /// </summary>
    public static string InputRedirectGuard(string target, string ok, string? failTail = null, bool clearsNested = true) =>
        "& { $__psbash_ir = [string](Write-Output " + target + "); Invoke-BashTest -e $__psbash_ir; if ($global:LASTEXITCODE -eq 0) { " + ok
        + (clearsNested ? "; " + LowerRedirectFailure : "")
        + " } else { " + InputRedirectFailure(failTail, RedirectFailedVariable + " = $true") + " } }";

    /// <summary>
    /// The failure branch of every input-redirect guard (<see cref="InputRedirectGuard"/>, <see cref="InputRedirectGuardInline"/>,
    /// <see cref="SimpleInputRedirectGuard"/>): a <c>&lt; file</c> that cannot be opened. bash reports it as a shell
    /// diagnostic (<c>s.sh: line 3: file: No such file or directory</c>, through <see cref="ShellDiagnosticLine"/>), sets
    /// status 1, and the command never runs. bash opens a command's redirects left to right, so the report goes where fd 2
    /// points when the <c>&lt;</c> is reached: <paramref name="failTail"/> is the redirect tail of the output redirects
    /// written BEFORE it, applied to the report alone (<c>cmd 2&gt;/dev/null &lt; f</c> is silent, <c>cmd &gt;out &lt; f</c>
    /// still creates <c>out</c>); null when there are none. <paramref name="onFail"/> runs last (the errexit exit).
    /// See docs/specs/error-handling.md "Redirect open errors".
    /// </summary>
    public static string InputRedirectFailure(string? failTail, string? onFail = null) =>
        RedirectFailure("$__psbash_ir + ': No such file or directory'", failTail, onFail);

    /// <summary>
    /// <c>cmd &lt;&amp;N</c>, <c>while ...; done &lt;&amp;N</c> (N &gt;= 3): the command's stdin is descriptor N, which must be
    /// open when bash applies the redirection; when it is not, bash reports <c>N: Bad file descriptor</c> where fd 2 points
    /// at that point of the list (<paramref name="failTail"/>, <see cref="RedirectFailure"/>: <c>cat 2&gt;/dev/null &lt;&amp;5</c>
    /// is silent), status 1, and the command never runs. It ran with an empty stdin and status 0, after a
    /// <c>5: invalid file descriptor</c> message. <paramref name="dotSourced"/> as <see cref="SimpleInputRedirectGuard"/> (a
    /// current-shell command) or <see cref="InputRedirectGuard"/> (a subshell); compounds also set <paramref name="clearsNested"/>.
    /// </summary>
    public static string DescriptorInputGuard(int fd, string ok, string? failTail, bool dotSourced, bool clearsNested)
    {
        string n = fd.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return (dotSourced ? ". { " : "& { ") + "Test-BashFd " + n + "; if ($global:LASTEXITCODE -eq 0) { " + ok
            + (clearsNested ? "; " + RedirectFailedVariable + " = $false" : "")
            + " } else { " + RedirectFailure(SingleQuote(n + ": Bad file descriptor"), failTail, RedirectFailedVariable + " = $true") + " } }";
    }

    /// <summary>
    /// A current-shell command's (simple or compound) <c>&lt; file</c> that cannot be opened: bash reports it, sets status 1
    /// and never runs it (<c>echo potato &lt; /missing || echo hello</c> prints only hello). Dot-sourced, so what it assigns
    /// (arrays, and <c>read x &lt; f</c> locals in a function — PowerShell variables) stays in the caller's scope,
    /// and still one pipeline element for a following <c>| …</c> or <c>|| …</c>.
    /// </summary>
    /// <para>The failure raises <see cref="RedirectFailedVariable"/>: a builtin whose own status errexit ignores
    /// (<c>true &lt; missing</c>) is checked on it (<see cref="RedirectFailureChecked"/>). The flag says only whether THIS
    /// redirect failed: <paramref name="clearsNested"/> (the command has no output file of its own, whose
    /// Invoke-BashRedirect would report on the flag after the command) lowers it once the command ran, so a failure inside
    /// its words that was already handled (<c>: "$(cat &lt; missing || true)" &lt; f</c>) is not taken for this one.
    /// REGRESSION: under set -e that ended the shell.</para>
    public static string SimpleInputRedirectGuard(string target, string ok, string? failTail = null, bool clearsNested = true) =>
        ". { $__psbash_ir = [string](Write-Output " + target + "); Invoke-BashTest -e $__psbash_ir; if ($global:LASTEXITCODE -eq 0) { " + ok
        + (clearsNested ? "; " + LowerRedirectFailure : "")
        + " } else { " + InputRedirectFailure(failTail, RedirectFailedVariable + " = $true") + " } }";

    /// <summary>
    /// A function body that reads stdin: when the function is called with a pipe (<c>echo x | f</c>,
    /// <c>f &lt;&lt;&lt; x</c>) that pipe is its stdin (<see cref="StdinScope"/>); called without one it keeps the
    /// stdin of its caller (the enclosing compound's queue, or the launcher's).
    /// </summary>
    public static string FunctionStdinScope(string body) =>
        "$__psbash_fin = $MyInvocation.ExpectingInput; "
        + "if ($__psbash_fin) { $__psbash_fprev = Get-Variable -Name __BashStdIn -Scope Global -ValueOnly -ErrorAction SilentlyContinue; "
        + "$global:__BashStdIn = [System.Collections.Generic.Queue[object]]::new(); "
        + "foreach ($__psbash_fl in " + StageInput + ") { $global:__BashStdIn.Enqueue($__psbash_fl) } }; "
        + "try { " + body + " } finally { if ($__psbash_fin) { $global:__BashStdIn = $__psbash_fprev } }";

    /// <summary>
    /// Like <see cref="StdinScope"/> but the stdin is a lazily-pulled background PRODUCER
    /// (<c>New-BashLazyStdin</c>) instead of the incoming pipeline: for an unbounded producer
    /// (<c>yes | { head -n1; }</c>) that a pipe could never hand over (the stage after a pipe starts only
    /// when its upstream has finished). The scope's <c>finally</c> closes the cursor, which stops the producer.
    /// A statement list: callers wrap it in <c>&amp; { … }</c>.
    /// </summary>
    public static string StdinScopeLazy(string producerCommand, string body) =>
        "$__psbash_stdin_prev = Get-Variable -Name __BashStdIn -Scope Global -ValueOnly -ErrorAction SilentlyContinue; "
        + "$global:__BashStdIn = New-BashLazyStdin " + SingleQuote(producerCommand) + "; "
        + "try { " + body + " } finally { try { $global:__BashStdIn.Close() } catch { }; $global:__BashStdIn = $__psbash_stdin_prev }";

    /// <summary>
    /// <c>cmd &lt; file</c> for a command whose emission is no pipe element (exec's <c>cmd; return</c>, eval / source text,
    /// <c>true</c>'s <c>$( )</c>): <paramref name="body"/> runs in this shell (dot-sourced) with the file as its stdin
    /// scope, a cursor that reads the file one record at a time as the readers in the body ask (<c>New-BashFileStdin</c>).
    /// Not a pipe into the block: a block after a pipe starts only once the file was read to its end, so
    /// <c>exec head -c 5 &lt; /dev/zero</c> never finished. The <c>finally</c> closes the file and restores the stdin
    /// before it. <paramref name="saveVar"/> is unique per scope (a dot-sourced scope shares its caller's variables).
    /// </summary>
    public static string FileStdinScope(string target, string body, string saveVar) =>
        ". { " + FileStdinScopeBody(target, body, saveVar) + " }";

    /// <summary>
    /// <see cref="FileStdinScope"/> as a statement list, for a compound command whose <c>&lt; $f</c> is known only at run
    /// time (a loop runs it inline, so a <c>return</c> in it still leaves the function). A target that turns out to be
    /// <c>/dev/stdin</c> keeps the stdin the command already has: <c>New-BashFileStdin</c> then returns nothing, and
    /// nothing is closed.
    /// </summary>
    public static string FileStdinScopeBody(string target, string body, string saveVar) =>
        OpenedStdinScope("New-BashFileStdin " + target, body, saveVar);

    /// <summary>The target of the input redirect being checked, inside every input-redirect guard's success branch.</summary>
    public const string InputRedirectPath = "$__psbash_ir";

    /// <summary>
    /// Run <paramref name="body"/> with the cursor <paramref name="open"/> returns as its stdin, closed afterwards. When
    /// <paramref name="open"/> returns nothing the enclosing stdin stays, and is not closed.
    /// </summary>
    private static string OpenedStdinScope(string open, string body, string saveVar) =>
        "$" + saveVar + " = Get-Variable -Name __BashStdIn -Scope Global -ValueOnly -ErrorAction SilentlyContinue; "
        + "$" + saveVar + "_in = " + open + "; "
        + "if ($null -ne $" + saveVar + "_in) { $global:__BashStdIn = $" + saveVar + "_in }; "
        + "try { " + body + " } finally { if ($null -ne $" + saveVar + "_in) { try { $" + saveVar + "_in.Close() } catch { } }; "
        + "$global:__BashStdIn = $" + saveVar + " }";

    /// <summary>
    /// <c>cmd &lt;&amp;N</c> / <c>cmd &lt;&amp;$fd</c> for a command or compound whose emission is no pipe element: a
    /// statement list (callers wrap it) that runs <paramref name="body"/> with descriptor <paramref name="fdWord"/> as its
    /// stdin scope. <c>New-BashFdStdin</c> reads the descriptor one line at a time as the readers ask (the rest stays
    /// unread, as in bash), passes the current stdin on for 0-2 and for a descriptor that is the shell's stdin (it then
    /// returns nothing, and nothing is closed), and gives an empty stdin for <c>-</c>. Never a raw <c>0&lt;&amp;N</c>, which
    /// PowerShell ended at its background operator.
    /// </summary>
    public static string DescriptorStdinScope(string fdWord, string body, string saveVar) =>
        OpenedStdinScope("New-BashFdStdin " + fdWord, body, saveVar);

    /// <summary>
    /// <c>cmd &lt; /dev/null</c>: run <paramref name="body"/> with an EMPTY stdin (end of input at once) instead
    /// of whatever stdin surrounds it — under the launcher's forwarded stdin "the surrounding stdin" is a live
    /// pipe, so simply dropping the redirect let <c>read</c>, <c>eval</c>'s commands and natives consume it.
    /// Dot-sourced so the command's side effects (<c>read</c>'s variable, <c>eval</c>'s functions) stay in
    /// the caller's scope; <paramref name="depth"/> makes the save variable unique per lexical nesting level
    /// (a dot-sourced block shares its caller's scope, so an inner scope must not overwrite the outer save).
    /// </summary>
    public static string EmptyStdinScope(string body, int depth)
    {
        var prev = "$__psbash_nullin_prev" + depth.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return ". { " + prev + " = Get-Variable -Name __BashStdIn -Scope Global -ValueOnly -ErrorAction SilentlyContinue; "
            + "$global:__BashStdIn = [System.Collections.Generic.Queue[object]]::new(); "
            + "try { " + body + " } finally { $global:__BashStdIn = " + prev + " } }";
    }

    /// <summary>
    /// A native program run with the surrounding shared stdin (<c>$global:__BashStdIn</c>) as its REAL
    /// process stdin. <c>Enter-BashNativeStdin</c> hands the program an OS pipe that a background pump fills
    /// from the shared stdin; <c>Exit-BashNativeStdin</c> (after the program exits) stops the pump and puts
    /// back everything the program did not read. Unlike piping the records into the program
    /// (<c>feed | prog</c>), the program starts at once and the command ends when the PROGRAM ends — a
    /// program that never reads stdin (<c>git --version</c>) is not held hostage by a stdin that never ends.
    /// <paramref name="name"/> is the literal command word: the pipe is only installed when it resolves to an
    /// application (a function or alias of that name runs as before).
    /// </summary>
    public static string NativeStdinScope(string name, string command) =>
        "& { $__psbash_native_stdin = Enter-BashNativeStdin " + SingleQuote(name) + "; try { " + command
        + " } finally { Exit-BashNativeStdin $__psbash_native_stdin } }";

    /// <summary>
    /// The pipe stage that turns the records flowing into a program into the bytes bash would write
    /// (<c>… | ConvertTo-BashNativeStdin 'prog' | prog</c>). PowerShell's own native pipe appends <c>\r\n</c>
    /// to every record; the stage hands a real program raw bytes instead, and a function / alias / cmdlet of
    /// that name its text as before. <paramref name="name"/> is the literal command word.
    /// </summary>
    public static string NativeStdinFeed(string name) => "ConvertTo-BashNativeStdin " + SingleQuote(name);
}
