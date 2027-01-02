using System.Globalization;
using System.Collections.Generic;
using System.IO;
using System.Management.Automation;
using PsBash.Core;

namespace PsBash.Cmdlets;

/// <summary>
/// Shared utilities for the file-system mutator cmdlets — mkdir, rmdir, cp,
/// mv, rm — migrated from PsBash.psm1 in REFACTOR-2. Each method reproduces a
/// helper the psm1 oracle used (<c>Resolve-BashGlob</c>, <c>Get-BashItem</c>,
/// <c>Write-BashError</c>) so the cmdlets stay off the script-level helper
/// surface on their hot path.
/// </summary>
internal static partial class FileSystemHelpers
{
    /// <summary>
    /// <paramref name="record"/> on the cmdlet's error stream, never terminating: bash stderr does not stop a command,
    /// and <c>set -e</c> is modelled by the transpiler, not by <c>$ErrorActionPreference</c>. Also for a record
    /// forwarded from a nested invocation (<c>command time true</c> under <c>set -o errexit</c> stopped on the
    /// report <c>time</c> wrote).
    /// </summary>
    public static void WriteErrorRecord(PSCmdlet cmdlet, ErrorRecord record)
    {
        // Temporarily override $ErrorActionPreference to Continue so the
        // runtime treats WriteError as non-terminating regardless of what
        // the caller (Pester sets Stop inside It blocks) had configured.
        // The ErrorRecord still lands in the cmdlet's error stream — the
        // override only affects whether the pipeline terminates. Restore
        // the prior preference in a finally so we don't leak our setting
        // beyond the call. Bash's contract is non-terminating; the
        // transpiler models set -e explicitly via $global:__BashErrexit.
        object? prevEap = null;
        bool restoreEap = false;
        try
        {
            prevEap = cmdlet.SessionState.PSVariable.GetValue("ErrorActionPreference");
            cmdlet.SessionState.PSVariable.Set("ErrorActionPreference", "Continue");
            restoreEap = true;
        }
        catch { /* ignore — write below will still try */ }

        try
        {
            cmdlet.WriteError(record);
        }
        catch (Exception ex) when (!IsPipelineStop(ex))
        {
            // Defensive — should not throw with EAP=Continue, but if any
            // host swaps the runtime semantics we keep going. A downstream stop
            // (`cmd 2>&1 | head -1`) is NOT swallowed: it must unwind the producer.
        }
        finally
        {
            if (restoreEap)
            {
                try { cmdlet.SessionState.PSVariable.Set("ErrorActionPreference", prevEap); }
                catch { /* ignore */ }
            }
        }

        // The ErrorRecord above is the ONLY channel. Do not also call the psm1
        // Write-BashError here: in Bash error mode it writes through
        // $Host.UI.WriteErrorLine, which PowerShell redirection cannot see — so
        // `cat missing 2>/dev/null` still printed, and an unredirected error
        // printed twice (host line inline + the record SdkWorker delivers).
        // The host renders the record itself, inline (SdkWorker streams
        // Streams.Error as records arrive).
    }

    /// <summary>
    /// True when <paramref name="ex"/> is the engine's pipeline-stop signal: a
    /// <see cref="System.Management.Automation.PipelineStoppedException"/>: what the
    /// commands before <c>Invoke-BashHead</c> / <c>Select-Object -First</c> see when
    /// it stops them (the engine turns its internal <c>StopUpstreamCommandsException</c>,
    /// a FlowControlException, into this). Only a steppable pipeline's host sees the
    /// raw request (<see cref="UpstreamStop.RequestedBy"/>; InvokeBashPipeStageCommand).
    /// <para>
    /// A producer cmdlet's catch-all around its <c>WriteObject</c> loop MUST
    /// rethrow this instead of formatting it as a read error. When a downstream
    /// consumer stops the pipeline early — <c>cat file | head -n 5</c>,
    /// <c>rm -v * | head -1</c> — the stop unwinds through the producer's
    /// <c>WriteObject</c>; swallowing it emits a spurious
    /// <c>"cat: file: The pipeline has been stopped"</c> and sets exit 1, which
    /// is wrong (the consumer asked to stop; that is success, not an error).
    /// Guard every such catch with <c>if (FileSystemHelpers.IsPipelineStop(ex)) throw;</c>.
    /// </para>
    /// </summary>
    public static bool IsPipelineStop(Exception ex)
        => ex is System.Management.Automation.PipelineStoppedException
           || ex.InnerException is System.Management.Automation.PipelineStoppedException;

    /// <summary>
    /// Sets the bash-visible exit code via the global LASTEXITCODE. The psm1
    /// mutator oracles all do this on the last error in a multi-operand run;
    /// we mirror it exactly.
    /// </summary>
    public static void SetLastExitCode(PSCmdlet cmdlet, int code)
    {
        cmdlet.SessionState.PSVariable.Set(new PSVariable("global:LASTEXITCODE", code));
        if (cmdlet is BashCmdlet own) own.OwnStatus = code; // re-asserted after the stages ahead of it (BashCmdlet)
        InvokeBashPipeStageCommand.NoteStatus(code); // the stage's own status (PIPESTATUS when a later stage stops it)
    }

    /// <summary>
    /// Puts back a status that is NOT <paramref name="cmdlet"/>'s own (the variable only: nothing records it, so
    /// <see cref="BashCmdlet"/> never re-asserts it): the status from before a trap ran, or the one a pipeline's first
    /// stage began with, which the later stages' starts reset before the stage's commands ran.
    /// </summary>
    public static void RestoreShellStatus(PSCmdlet cmdlet, object? status)
        => cmdlet.SessionState.PSVariable.Set("global:LASTEXITCODE", status);

    /// <summary>
    /// The status of a statement that is no cmdlet's (a function definition, run from emitted code through a static
    /// helper): the variable only, since there is no <see cref="BashCmdlet"/> to record and re-assert it.
    /// </summary>
    public static void SetStatementStatus(SessionState session, int code)
        => session.PSVariable.Set("global:LASTEXITCODE", code);

    /// <summary>
    /// <paramref name="cmdlet"/> ran another command (<c>command ls</c>, <c>env prog</c>, <c>flock f cmd</c>) and that
    /// command's status is now the cmdlet's own. A wrapper sets 0 as it starts and the command it runs sets
    /// <c>$LASTEXITCODE</c> as ITSELF (a native, a script, another cmdlet's instance), so the wrapper's recorded status
    /// stayed that 0, and <see cref="BashCmdlet"/> re-asserted it over the command's (<c>echo x | command ls /nosuch</c>
    /// gave 0, GNU 2). Call this right after the nested command returns.
    /// </summary>
    public static void AdoptLastExitCode(PSCmdlet cmdlet)
    {
        if (cmdlet.SessionState.PSVariable.GetValue("global:LASTEXITCODE") is { } v
            && LanguagePrimitives.TryConvertTo<int>(v, out int code))
            SetLastExitCode(cmdlet, code);
    }

    /// <summary>
    /// A WORD failed to expand (<c>$((1/0))</c>): in a line scope the line is discarded (below); otherwise status 1, and <c>$global:__BashExpansionFailed</c> is set to the
    /// word's source position (<c>line:column</c>) so the command it belongs to can abandon itself -- echo through
    /// <see cref="TakeExpansionFailed"/>, a hoisted word through the emitter's <c>PsBuild.AbandonIfExpansionFailed</c>.
    /// </summary>
    public static void MarkExpansionFailed(PSCmdlet cmdlet) => MarkExpansionFailed(cmdlet, inSubscript: false);

    /// <summary>
    /// <see cref="MarkExpansionFailed(PSCmdlet)"/> for an arithmetic error that may lie in an array subscript
    /// (<c>${a[1/0]}</c>, <c>a[1/0]=x</c>, <c>$(( a[1/0] ))</c>). Under <c>bash -c</c> bash ends the shell for that one,
    /// status 1 (a <c>( )</c> or <c>$( )</c> ends only itself), where <c>$((1/0))</c> drops only its line; a script or
    /// stdin drops the line for both. The error is already reported.
    /// </summary>
    public static void MarkExpansionFailed(PSCmdlet cmdlet, bool inSubscript)
    {
        // Not a terminating error: that ended only the statement where no line scope re-threw it (`(( a[1/0] ))`).
        if (inSubscript && ShellReader.DashC) throw ShellSignalTraps.EndShell(cmdlet, 1);
        // Inside a line scope (PsBuild.DiscardLineScope) bash's DISCARD: the rest of the input line is dropped (a loop, a
        // function and the line that called it), status 1; a subshell's scope stops it. The error is already reported.
        if (BashLineDiscard.Armed)
            cmdlet.ThrowTerminatingError(new ErrorRecord(BashParamErrorException.Discard("", "expansion error"),
                "BashExpansionDiscard", ErrorCategory.InvalidResult, null));
        cmdlet.SessionState.PSVariable.Set(new PSVariable("global:LASTEXITCODE", 1));
        var at = cmdlet.MyInvocation;
        cmdlet.SessionState.PSVariable.Set("global:__BashExpansionFailed",
            at.ScriptLineNumber.ToString(CultureInfo.InvariantCulture) + ":" + at.OffsetInLine.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// True when a word of THIS command failed to expand: the mark's position lies inside the command's own
    /// statement text. The mark is cleared either way, so one left by an earlier command (which did not look at
    /// it: <c>true $((1/0))</c>) can never make a later command abandon itself.
    /// </summary>
    public static bool TakeExpansionFailed(PSCmdlet cmdlet)
    {
        object? mark = cmdlet.SessionState.PSVariable.GetValue("global:__BashExpansionFailed");
        if (mark is null or false) return false;
        var me = cmdlet.MyInvocation;
        bool mine = IsMarkInStatement(mark, me);
        // Every element of a pipeline begins before the first one ends, so `echo "$((1/0))" 2>>f` (echo | Invoke-BashRedirect)
        // has the redirect look first. A later element leaves a mark it does not own for the earlier one to take.
        if (mine || me.PipelinePosition <= 1)
            cmdlet.SessionState.PSVariable.Set("global:__BashExpansionFailed", false);
        return mine;
    }

    private static bool IsMarkInStatement(object mark, InvocationInfo me)
    {
        if (mark is not string where) return false;
        int colon = where.IndexOf(':');
        if (colon < 0 || !int.TryParse(where.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out int line)
            || !int.TryParse(where.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int column))
            return false;
        string statement = me.Statement ?? "";
        int firstLineLength = statement.IndexOf('\n') is var nlAt and >= 0 ? nlAt : statement.Length;
        if (line == me.ScriptLineNumber) return column >= me.OffsetInLine && column < me.OffsetInLine + firstLineLength;
        // A statement written over several lines: the word is on one of its later lines.
        int extraLines = statement.AsSpan().Count('\n');
        return line > me.ScriptLineNumber && line <= me.ScriptLineNumber + extraLines;
    }

    /// <summary>
    /// True when <paramref name="path"/> denotes the platform null device — bash's
    /// <c>/dev/null</c> (also the Windows provider-resolved form <c>X:\dev\null</c> that
    /// <c>GetUnresolvedProviderPathFromPSPath</c> produces) or the Windows <c>NUL</c> device.
    /// As a command OPERAND the null device is an empty file: <see cref="BashFileSystem.OpenRead"/>
    /// serves it from the OS-native device, and the existence pre-checks in grep/wc treat it as
    /// present rather than emitting "No such file or directory".
    /// </summary>
    public static bool IsNullDevice(string? path) => DevicePath.IsNull(path);

    /// <summary>
    /// True when <paramref name="operand"/> names the command's own standard input: <c>-</c>, or the device names
    /// <c>/dev/stdin</c> / <c>/dev/fd/0</c> (<see cref="DevicePath"/>). A cmdlet's stdin is its pipeline input, so it
    /// is read by the cmdlet, never opened: <see cref="BashFileSystem.OpenRead"/> refuses the device name.
    /// </summary>
    public static bool IsStdinOperand(string? operand) =>
        operand == "-" || DevicePath.Classify(operand) == DeviceKind.Stdin;

    /// <summary>
    /// True when <paramref name="cmdlet"/>'s standard input is the terminal: nothing upstream feeds it (no pipeline,
    /// no stdin scope — <c>&lt; file</c>, <c>&lt; /dev/null</c> and the launcher's forwarded stdin each install one)
    /// and the console is not redirected (<c>[ -t 0 ]</c>'s own test; <c>PSBASH_NO_TTY</c> forces false). A command
    /// that reads stdin when given no operand treats "no record arrived" as EMPTY input unless this holds:
    /// <c>gzip &lt;/dev/null</c> is a 20-byte member and <c>md5sum &lt;/dev/null</c> the empty input's digest.
    /// </summary>
    internal static bool StdinIsTerminal(PSCmdlet cmdlet) =>
        !cmdlet.MyInvocation.ExpectingInput
        && SharedStdin.Get(cmdlet.SessionState) is null
        && !Console.IsInputRedirected
        && !BashRuntime.IsHostConfigTruthy(StdinLineSource.NoTtyEnvVar);

    /// <summary>
    /// Is this command's stdout "a terminal" (<c>isatty(1)</c>)? The host's own stdout is always a pipe, so the signal is
    /// the launcher's PTY hand-off (<c>PSBASH_PTY_ATTACHED</c>), and only for the LAST stage of the pipeline (a stage
    /// feeding another writes to a pipe). Known limit: a command substitution's last stage under a PTY still counts.
    /// </summary>
    internal static bool StdoutIsTerminal(PSCmdlet cmdlet) =>
        BashRuntime.IsHostConfigTruthy("PSBASH_PTY_ATTACHED")
        && cmdlet.MyInvocation.PipelinePosition >= cmdlet.MyInvocation.PipelineLength;

    /// <summary>
    /// Applies a compiled chmod mode (<see cref="FileModeSpec"/>) to a directory. Unix sets the exact
    /// permission bits (<see cref="File.SetUnixFileMode(string, UnixFileMode)"/>, which also carries
    /// setuid/setgid/sticky). Windows has no mode bits and no faithful ACL mapping, so only the
    /// representable part is honoured: a mode WITHOUT the owner-write bit sets the read-only
    /// attribute, one with it clears it. <see cref="DeleteDirectoryForce"/> / <see cref="ClearReadOnly"/>
    /// already cope with a read-only directory.
    /// </summary>
    public static void ApplyDirectoryMode(string path, int mode)
    {
        if (OperatingSystem.IsWindows())
        {
            var attrs = File.GetAttributes(path);
            var wanted = FileModeSpec.OwnerCanWrite(mode)
                ? attrs & ~FileAttributes.ReadOnly
                : attrs | FileAttributes.ReadOnly;
            if (wanted != attrs) File.SetAttributes(path, wanted);
        }
        else
        {
            File.SetUnixFileMode(path, (UnixFileMode)mode);
        }
    }

    // ───────────────────────── Reparse-point-safe enumeration (OS interface) ─────────────────────────
    //
    // The ONE place that knows how to walk a tree WITHOUT following directory symlinks /
    // junctions. Recursing into a reparse point is a destructive escape out of the tree being
    // walked (cp -r would copy / tar -c would pack / find -delete would remove the link
    // TARGET's contents) and a self- or ancestor-referential link recurses unbounded. The
    // delete path (ForceDeleteDirectoryRecursive) already treats reparse points as leaves;
    // cp -r / find / tar -c route their recursive walk through EnumerateNoFollow so they do too.

    private static readonly EnumerationOptions _noFollowEnumOptions = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        ReturnSpecialDirectories = false,
        RecurseSubdirectories = false,
    };

    /// <summary>True when <paramref name="path"/> is a directory symlink / junction (reparse point).</summary>
    public static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return false; }
    }

    /// <summary>
    /// Depth-first pre-order enumeration of <paramref name="root"/>'s descendants that treats a
    /// directory reparse point (junction / symlink) as a LEAF: the link entry is yielded but is
    /// NEVER descended into. Mirrors GNU find's default (no <c>-follow</c>) and the leaf treatment
    /// in <see cref="ForceDeleteDirectoryRecursive"/>. <paramref name="maxDepth"/> is the maximum
    /// relative depth below <paramref name="root"/> (root's direct children are depth 1);
    /// <see cref="int.MaxValue"/> = unlimited. Per-directory enumeration errors are swallowed
    /// (best-effort), matching the callers' prior behaviour.
    /// </summary>
    public static IEnumerable<FileSystemInfo> EnumerateNoFollow(DirectoryInfo root, int maxDepth = int.MaxValue)
        => EnumerateNoFollowCore(root, 1, maxDepth);

    /// <summary>
    /// One directory's entries (files, subdirectories, links; no <c>.</c>/<c>..</c>), in the OS's own listing
    /// order, with per-directory enumeration errors swallowed (best-effort: an unreadable directory lists as empty).
    /// The shared listing step of <see cref="EnumerateNoFollow"/> and of walkers that decide per entry whether to
    /// descend (<c>find -prune</c>).
    /// </summary>
    public static List<FileSystemInfo> ListChildrenNoFollow(DirectoryInfo dir)
    {
        try { return new List<FileSystemInfo>(dir.EnumerateFileSystemInfos("*", _noFollowEnumOptions)); }
        catch { return new List<FileSystemInfo>(); }
    }

    /// <summary>The real directories (no links) from <paramref name="index"/> on: what a depth-first walk enters next.</summary>
    internal static IEnumerable<string> DirectoriesFrom(IReadOnlyList<FileSystemInfo> entries, int index)
    {
        for (int i = index; i < entries.Count; i++)
            if (entries[i] is DirectoryInfo d && (d.Attributes & FileAttributes.ReparsePoint) == 0) yield return d.FullName;
    }

    /// <summary>
    /// <c>--no-index</c>: make a listed entry answer from the file itself. A Windows listing's size and times can lag
    /// (an open writer, another hard link); elsewhere every answer already comes from the file.
    /// </summary>
    internal static void AskFile(FileSystemInfo entry)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { entry.Refresh(); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static IEnumerable<FileSystemInfo> EnumerateNoFollowCore(DirectoryInfo dir, int depth, int maxDepth)
    {
        var children = ListChildrenNoFollow(dir);

        foreach (var child in children)
        {
            yield return child;
            if (depth < maxDepth
                && child is DirectoryInfo sub
                && (sub.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                foreach (var descendant in EnumerateNoFollowCore(sub, depth + 1, maxDepth))
                    yield return descendant;
            }
        }
    }

    /// <summary>After a link failed with <paramref name="ex"/>: when Windows lacked the symlink privilege, says which
    /// setting grants it, once per command (<paramref name="warned"/>).</summary>
    internal static void WarnSymlinkPrivilege(PSCmdlet cmdlet, Exception ex, ref bool warned)
    {
        if (warned || !FileLinks.IsSymlinkPrivilegeMissing(ex)) return;
        warned = true;
        if (PsBash.Core.SystemWarnings.SymlinkPrivilegeLine() is { } line) WriteStderr(cmdlet, line);
    }
}
