using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// Binary cmdlet replacement for the psm1 <c>Invoke-BashPushd</c> function
/// (REFACTOR-2 dir-stack batch). Implements the bash <c>pushd</c> builtin:
/// push current directory onto the location stack and chdir to a new path,
/// or with <c>+N</c> rotate the Nth stack entry to the top.
///
/// Behavioral parity oracle: the original psm1 function. The oracle uses
/// PowerShell's built-in location stack (the same one <c>Push-Location</c> /
/// <c>Pop-Location -Stack</c> / <c>Get-Location -Stack</c> manage), NOT a
/// separate <c>$global:BashDirStack</c> array. The cmdlet preserves that
/// identity exactly by delegating to those same cmdlets via parameter-bound
/// <see cref="CommandInvocationIntrinsics.InvokeScript(string, object[])"/>
/// (AOT-safe; no <see cref="ScriptBlock"/> construction). Sharing the
/// runspace location stack means <c>cd</c>, <c>Set-Location</c>, and bash
/// <c>pushd</c>/<c>popd</c>/<c>dirs</c> all see the same stack — exactly
/// what the oracle did.
///
/// <para>Flag surface: a single <c>+N</c> positional, or a single directory
/// path operand, or no operands (defaults to "."). No PowerShell common
/// parameter prefix collision — all tokens flow through <c>Arguments</c>.</para>
///
/// <para><c>--help</c> delegates to psm1 <c>Show-BashHelp</c> via parameter-bound
/// <see cref="CommandInvocationIntrinsics.InvokeScript(string, object[])"/>.</para>
///
/// <para><b>Every location change also writes <see cref="Environment.CurrentDirectory"/></b>
/// — see <see cref="SyncProcessWorkingDirectory"/>. Delegating to
/// <c>Push-Location</c> alone moved half of a bash working directory, which is a
/// silent-wrong-output bug, not an inconsistency: see that method's remarks.</para>
/// </summary>
[Cmdlet(VerbsLifecycle.Invoke, "BashPushd")]
public sealed class InvokeBashPushdCommand : BashCmdlet
{
    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    protected override void ProcessRecord()
    {
        var args = Arguments ?? Array.Empty<string>();

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "pushd", args)) return;
        if (Array.IndexOf(args, "--help") >= 0)
        {
            foreach (var line in InvokeCommand.InvokeScript(
                         "param($n) Show-BashHelp $n", "pushd"))
            {
                WriteObject(line);
            }
            return;
        }

        // Option / operand validation (bash): `--` ends options, only `-n` is a valid option, one operand at most.
        var operands = new List<string>();
        bool optionsDone = false;
        foreach (var a in args)
        {
            if (!optionsDone && a == "--") { optionsDone = true; continue; }
            if (!optionsDone && a.Length > 1 && a[0] == '-' && !char.IsAsciiDigit(a[1]))
            {
                if (a == "-n") continue;
                FileSystemHelpers.WriteBashError(this, $"pushd: {a}: invalid option");
                FileSystemHelpers.WriteBashError(this, "pushd: usage: pushd [-n] [+N | -N | dir]");
                FileSystemHelpers.SetLastExitCode(this, 2);
                return;
            }
            operands.Add(a);
        }
        if (operands.Count > 1)
        {
            FileSystemHelpers.WriteBashError(this, "pushd: too many arguments");
            FileSystemHelpers.SetLastExitCode(this, 1);
            return;
        }
        args = operands.ToArray();
        if (RefusesToKeep(this)) return;

        // +N rotation: oracle's `^\+(\d+)$` match.
        if (args.Length > 0 && System.Text.RegularExpressions.Regex.IsMatch(args[0], @"^\+(\d+)$"))
        {
            var m = System.Text.RegularExpressions.Regex.Match(args[0], @"^\+(\d+)$");
            var n = BashRuntime.ParseCountClamped(m.Groups[1].Value);

            // Replicate the oracle slice byte-for-byte: get stack, pick Nth,
            // pop (N+1) entries, push the target. The delegation script reads
            // its arg via $args[0] so user input cannot reach the script body.
            var before = LogicalLocation(this);
            if (!TryEnterStackEntry(this, "pushd", n)) return;
            InvokeCommand.InvokeScript(
                @"param($n)
                $stack = @(Get-Location -Stack)
                if ($n -ge 0 -and $n -lt $stack.Count) {
                    $target = $stack[$n]
                    for ($i = 0; $i -le $n; $i++) { Pop-Location -Stack -ErrorAction SilentlyContinue }
                    Push-Location -LiteralPath $target.Path
                }",
                n);
            SyncProcessWorkingDirectory(this, before);
            InvokeBashDirsCommand.PrintStack(this);
            return;
        }

        // Default: push current location and chdir to the given path (or '.').
        // The path is bound as a parameter so one containing
        // ; / $() / scriptblock chars stays a literal path (Directive 12).
        var path = args.Length > 0 ? args[0] : ".";
        // A bare `/tmp` (or `/tmp/x` built at run time) is the temp dir, as for `cd`; the emitter only rewrites literal `/tmp/…` words.
        string target = path.StartsWith('/') ? BashRuntime.MapPath(path) : path;
        string full = System.IO.Path.GetFullPath(target, SessionDirectory.Of(SessionState));
        if (!System.IO.Directory.Exists(full))
        {
            FileSystemHelpers.WriteBashError(this, $"pushd: {path}: " + (System.IO.File.Exists(full) ? "Not a directory" : "No such file or directory"));
            FileSystemHelpers.SetLastExitCode(this, 1);
            return;
        }
        if (WorkingDirectory.TryEnter(full) is { } refused)
        {
            FileSystemHelpers.WriteBashError(this, $"pushd: {path}: {refused}");
            FileSystemHelpers.SetLastExitCode(this, 1);
            return;
        }
        try
        {
            var before = LogicalLocation(this);
            if (SessionDirectory.NeedsStand(full))
            {
                // The location cannot go there: this folder goes on the stack, then the move as the emitted `cd` makes it.
                InvokeCommand.InvokeScript("Push-Location -ErrorAction SilentlyContinue"); // it pushes, and complains where this folder is gone
                SessionDirectory.StandIn(SessionState, full);
                PublishMove(before, full);
            }
            else
            {
                // The full path, as it is written: PowerShell reads no relative one where its location is gone, and -Path is a
                // pattern (`pushd 'd[1]'` entered d1, `pushd '~'` the home directory).
                InvokeCommand.InvokeScript("param($p) Push-Location -LiteralPath $p -ErrorAction Stop", full);
                SyncProcessWorkingDirectory(this, before);
            }
            InvokeBashDirsCommand.PrintStack(this);
        }
        catch (Exception ex) when (ex is System.Management.Automation.RuntimeException or InvalidOperationException)
        {
            // Surface a bash-style error rather than a raw PS exception.
            FileSystemHelpers.WriteBashError(this, $"pushd: {path}: {ex.Message}");
            FileSystemHelpers.SetLastExitCode(this, 1);
        }
    }

    /// <summary>
    /// The stack is PowerShell's and holds its locations. A folder the location could not enter would go on it as the one
    /// before, and <c>popd</c> would return there: refused, status 1, nothing moved.
    /// </summary>
    private static bool RefusesToKeep(PSCmdlet cmdlet)
    {
        if (SessionDirectory.Ahead(cmdlet.SessionState) is not { } folder) return false;
        FileSystemHelpers.WriteBashError(cmdlet, $"pushd: {folder}: cannot be kept on the directory stack: its name holds a backslash");
        FileSystemHelpers.SetLastExitCode(cmdlet, 1);
        return true;
    }

    /// <summary>
    /// Moves the process to entry <paramref name="n"/> of the directory stack before the stack itself changes. False
    /// when the OS refused it: reported, status 1, and the stack and every notion of the directory stay as they were.
    /// </summary>
    internal static bool TryEnterStackEntry(PSCmdlet cmdlet, string builtin, int n)
    {
        var entry = cmdlet.InvokeCommand.InvokeScript(
            "param($n) @(Get-Location -Stack | ForEach-Object { $_.ProviderPath } | Where-Object { $_ })[$n]", n);
        if (entry.Count == 0 || entry[0]?.BaseObject is not string path || WorkingDirectory.TryEnter(path) is not { } refused) return true;
        FileSystemHelpers.WriteBashError(cmdlet, $"{builtin}: {PsBash.Core.BashPath.ToShell(path)}: {refused}");
        FileSystemHelpers.SetLastExitCode(cmdlet, 1);
        return false;
    }

    /// <summary>
    /// Copy the PowerShell current location into <see cref="Environment.CurrentDirectory"/>
    /// after any successful location change. Shared by <see cref="InvokeBashPopdCommand"/>.
    ///
    /// <para><b>Why this is required, not tidy.</b> A bash command's working directory is
    /// BOTH the PowerShell location (what <c>SessionState.Path</c>-based cmdlets resolve
    /// against) and <c>[System.Environment]::CurrentDirectory</c> (what every raw .NET
    /// path API resolves against, including <see cref="Path.GetFullPath(string)"/> in the
    /// fused streaming lane's <c>CatFileStage</c>). The host keeps the two equal by
    /// construction: <c>SdkRunspace</c> seeds the runspace location FROM
    /// <c>CurrentDirectory</c> at creation, and the emitter's <c>cd</c> writes BOTH on
    /// every change (<c>docs/specs/emitter-strategy.md</c> §4 <c>EmitCd</c>).
    /// <c>pushd</c>/<c>popd</c> wrote only the first, so a relative operand read through
    /// the .NET side resolved against the PRE-<c>pushd</c> directory — streaming a
    /// different file at exit code 0, with no error anywhere. Restoring the invariant
    /// here fixes every present and future reader of <c>CurrentDirectory</c>, rather than
    /// making one consumer defensive against a working directory that is half-moved.</para>
    ///
    /// <para><c>dirs</c> is deliberately NOT included: none of its paths move the
    /// location. <c>-c</c> drains the stack with <c>Pop-Location -Stack</c>, which never
    /// pops anything — <c>-Stack</c> prefix-matches the <c>-StackName</c> PARAMETER and
    /// binds "missing an argument". That failure is a <c>ParameterBindingException</c>
    /// thrown at bind time, which ESCAPES <c>-ErrorAction SilentlyContinue</c> (the
    /// preference applies to the cmdlet's own error records, not to binder failures) — so
    /// it surfaces, it is not swallowed. Either way the location does not move and
    /// <c>dirs</c> needs no cwd sync; the earlier "silent no-op, swallowed" wording named
    /// the wrong mechanism. Probed in
    /// <c>InvokeBashPushdCommandTests</c>. An oracle-inherited quirk, not something to fix
    /// under a cwd-sync change.</para>
    ///
    /// <para>Best-effort by design. <c>CurrentFileSystemLocation</c> throws when the
    /// session is on a non-filesystem provider (<c>HKLM:</c>), and there is no meaningful
    /// process working directory for such a location; the assignment itself can race a
    /// directory deleted underneath us. Neither is worth failing a <c>pushd</c> that
    /// already succeeded, and neither can be reported on the bash side, so both leave the
    /// previous value in place.</para>
    /// </summary>
    /// <param name="cmdlet">The cmdlet that moved the location.</param>
    /// <param name="previousLocation">The location before the move, from <see cref="LogicalLocation"/>: <c>$OLDPWD</c>
    /// is the directory as <c>pwd</c> showed it. The process working directory is physical, so on macOS it read
    /// <c>/var/folders/...</c> back as <c>/private/var/folders/...</c> (a resolved symlink) where bash keeps the logical path.</param>
    internal static void SyncProcessWorkingDirectory(PSCmdlet cmdlet, string? previousLocation)
    {
        try
        {
            var path = cmdlet.SessionState.Path.CurrentFileSystemLocation?.Path;
            if (!string.IsNullOrEmpty(path) && Directory.Exists(path)
                && SessionDirectory.Enter(path, cmdlet.SessionState) is null)
            {
                // The same three writes the emitter's `cd` makes: `pwd` reads __PsBashCwd, `$PWD`/`$OLDPWD` read the env store
                // and hold the script-visible shell form (C:/x, docs/specs/paths.md).
                cmdlet.SessionState.PSVariable.Set("global:__PsBashCwd", path);
                PublishMove(previousLocation, path);
            }
        }
        catch
        {
            // Non-filesystem provider or a vanished directory — keep the old value.
        }
    }

    /// <summary><c>$OLDPWD</c> and <c>$PWD</c> after a move.</summary>
    internal static void PublishMove(string? previousLocation, string path)
    {
        if (!string.IsNullOrEmpty(previousLocation) && !string.Equals(previousLocation, path, StringComparison.Ordinal))
        {
            BashVariableStore.Set("OLDPWD", PsBash.Core.BashPath.ToShell(previousLocation));
        }
        BashVariableStore.Set("PWD", PsBash.Core.BashPath.ToShell(path));
    }

    /// <summary>The session's folder as <c>pwd</c> shows it: the location as PowerShell holds it (logical, symlinks unresolved),
    /// or the folder it could not enter; null on a non-filesystem provider.</summary>
    internal static string? LogicalLocation(PSCmdlet cmdlet)
    {
        try { return SessionDirectory.Ahead(cmdlet.SessionState) ?? cmdlet.SessionState.Path.CurrentFileSystemLocation?.Path; }
        catch { return null; }
    }
}
