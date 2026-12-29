using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>cd</c> for <b>module mode</b> (<c>Import-Module PsBash</c> in a plain pwsh): delegates to
/// <c>Set-Location</c> and then writes <see cref="Environment.CurrentDirectory"/> too, so both
/// halves of the working directory move together.
/// </summary>
/// <remarks>
/// <para><b>Why this exists at all.</b> The psm1 used to alias <c>cd</c> straight to
/// <c>Set-Location</c>, which moves only the PowerShell location. A bash working directory is
/// BOTH that and the process working directory — the root every .NET path API resolves against.
/// Leaving the second behind is a silent-wrong-output bug, not an inconsistency: under
/// <c>Import-Module PsBash</c>, <c>cd sub; cat data.txt | grep x | sort</c> read the OUTER
/// <c>data.txt</c> at exit 0. That was the third instance of the same failure
/// (<c>pushd</c> and the emitter's subshell <c>Pop-Location</c> were the first two), and it is
/// why <c>InvokeBashPushdCommand.SyncProcessWorkingDirectory</c> is shared rather than re-derived
/// per caller.</para>
/// <para>The transpiled <c>ps-bash</c> lane does not come through here — the emitter writes both
/// halves itself (<c>docs/specs/emitter-strategy.md</c> §4 <c>EmitCd</c>). This is the module-mode
/// path only.</para>
/// <para><b>Semantics are Set-Location's, unchanged.</b> Arguments are splatted through verbatim,
/// so <c>cd</c> (home), <c>cd -</c> / <c>cd +</c>, <c>cd ~</c>, and named forms like
/// <c>cd -LiteralPath 'weird[1]'</c> all behave exactly as they did when <c>cd</c> was the bare
/// alias. A failed move (missing directory) writes the bash-style error
/// (<c>cd: OPERAND: No such file or directory</c>) through the cmdlet, sets the status to 1
/// (<c>$?</c> false, <c>$LASTEXITCODE</c> 1, as bash's <c>cd</c> does), and, having not moved,
/// syncs nothing.</para>
/// </remarks>
[Cmdlet(VerbsLifecycle.Invoke, "BashCd")]
public sealed class InvokeBashCdCommand : BashCmdlet
{
    /// <summary>The operands, forwarded to <c>Set-Location</c> unchanged.</summary>
    [Parameter(ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    /// <inheritdoc/>
    protected override void ProcessRecord()
    {
        var args = Arguments ?? Array.Empty<string>();

        FileSystemHelpers.SetLastExitCode(this, 0);
        if (FileSystemHelpers.TryHandleVersion(this, "cd", args)) return;

        // Splatted as a BOUND parameter, never concatenated into the script text, so a path
        // containing ; / $() / scriptblock characters stays a literal path (Directive 12).
        var before = InvokeBashPushdCommand.LogicalLocation(this);
        // No operand is the home folder; a `~` that arrives as text in transpiled bash is a folder of that name.
        var operand = args.Length == 0 ? "~" : Array.Find(args, a => a is "-" || a.Length > 0 && a[0] != '-' && a != "+");
        if ((args.Length == 0 ? ProviderPaths.HomeAside(SessionState) : operand is null ? null : Unreachable(operand)) is { } full)
        {
            Move(operand!, full, before);
            return;
        }
        var here = SessionDirectory.Here(SessionState);

        // Capture Set-Location's error stream instead of letting it print PowerShell's own
        // error: a failed move is a non-terminating error of the inner script, so without
        // this the cmdlet reported success ($? true, $LASTEXITCODE 0) for a cd that went
        // nowhere (issue #30). The captured record becomes the bash-style error below.
        var failures = new List<ErrorRecord>();
        try
        {
            foreach (var record in InvokeCommand.InvokeScript(
                         "param($a) Set-Location @a" + InnerCommand.ErrorCapture(this), new object[] { args }))
            {
                if (record?.BaseObject is ErrorRecord error) failures.Add(error);
            }
        }
        catch (Exception ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            // A terminating failure (for example -ErrorAction Stop among the operands).
            failures.Add(new ErrorRecord(ex, "BashCdFailed", ErrorCategory.NotSpecified, operand));
        }
        if (failures.Count > 0)
        {
            FileSystemHelpers.WriteBashError(this, FailureMessage(operand, failures[0]));
            return;
        }

        // Only reached when the move succeeded. Set-Location also enters a
        // directory the OS refuses as a working directory: go back, or relative names would mean two places.
        if (before is not null && InvokeBashPushdCommand.LogicalLocation(this) is { } now && WorkingDirectory.TryEnter(now) is { } refused)
        {
            SessionDirectory.GoBack(SessionState, here);
            FileSystemHelpers.WriteBashError(this, $"cd: {PsBash.Core.BashPath.ToShell(now)}: {refused}");
            FileSystemHelpers.SetLastExitCode(this, 1);
            return;
        }
        InvokeBashPushdCommand.SyncProcessWorkingDirectory(this, before);
    }

    /// <summary>
    /// The folder <paramref name="operand"/> means when <c>Set-Location</c> would go to another one: its name holds a
    /// <c>\</c>, or it is relative to (<c>-</c>: is, or leads out of) a folder the location could not enter. Else null.
    /// </summary>
    private string? Unreachable(string operand)
    {
        if (operand != "-") return ProviderPaths.Misreads(SessionState, operand) ? ProviderPaths.Unresolved(SessionState, operand) : null;
        var old = BashVariableStore.Get("OLDPWD");
        return !string.IsNullOrEmpty(old) && (SessionDirectory.NeedsStand(old) || SessionDirectory.Ahead(SessionState) is not null) ? old : null;
    }

    private void Move(string operand, string full, string? before)
    {
        string? refused = !Directory.Exists(full) ? File.Exists(full) ? "Not a directory" : "No such file or directory"
            : SessionDirectory.Enter(full, SessionState);
        if (refused is not null)
        {
            FileSystemHelpers.WriteBashError(this, $"cd: {operand}: {refused}");
            FileSystemHelpers.SetLastExitCode(this, 1);
            return;
        }
        if (SessionDirectory.NeedsStand(full)) SessionState.PSVariable.Set("global:__PsBashCwd", full);
        else
        {
            SessionState.Path.SetLocation(WildcardPattern.Escape(full));
            SessionState.PSVariable.Set("global:__PsBashCwd", full);
        }
        InvokeBashPushdCommand.PublishMove(before, full);
    }

    /// <summary>The bash-style diagnostic for a failed move: <c>cd: OPERAND: REASON</c>, with the
    /// reason bash gives for the common cases and Set-Location's own message otherwise.</summary>
    private string FailureMessage(string? operand, ErrorRecord failure)
    {
        if (operand is "-") return "cd: OLDPWD not set";
        if (operand is not null and not "+")
        {
            string? full = null;
            try { full = SessionState.Path.GetUnresolvedProviderPathFromPSPath(operand); }
            catch { /* a provider path with no filesystem spelling: fall through to the message */ }
            if (full is not null && !Directory.Exists(full))
                return $"cd: {operand}: {(File.Exists(full) ? "Not a directory" : "No such file or directory")}";
        }
        var message = failure.Exception?.Message ?? failure.ToString();
        return operand is null ? $"cd: {message}" : $"cd: {operand}: {message}";
    }
}
