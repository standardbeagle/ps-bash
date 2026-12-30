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
/// so <c>cd</c> (home), <c>cd -</c> / <c>cd +</c> and <c>cd ~</c> behave exactly as they did when <c>cd</c> was the
/// bare alias. A parameter name does not: it arrives as text, so <c>cd -LiteralPath x</c> is two operands and fails.</para>
/// <para><b>A failed move is bash's.</b> One diagnostic (<c>cd: nope: No such file or directory</c>), status 1, <c>$?</c>
/// false, and neither half moved. REGRESSION (issue #30): it printed PowerShell's error and left the status at 0.</para>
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
        try
        {
            // Stop: a missing folder is a non-terminating error, which the caller's $ErrorActionPreference could even hide.
            InvokeCommand.InvokeScript("param($a) Set-Location @a -ErrorAction Stop", new object[] { args });
        }
        catch (RuntimeException ex) when (!FileSystemHelpers.IsPipelineStop(ex))
        {
            FileSystemHelpers.WriteBashError(this, "cd: " + WhyNotMoved(args, operand, ex));
            return;
        }

        // Set-Location also enters a directory the OS refuses as a working directory: go back, or relative names would
        // mean two places.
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

    /// <summary>bash's words for the <paramref name="failure"/> of <c>Set-Location</c>; its own where bash has none.</summary>
    private string WhyNotMoved(string[] args, string? operand, RuntimeException failure)
    {
        switch (failure.ErrorRecord.Exception)
        {
            // `cd -` names the folder it could not go back to.
            case ItemNotFoundException gone when operand is null or "-":
                return $"{PsBash.Core.BashPath.ToShell(gone.ItemName)}: No such file or directory";
            case ItemNotFoundException:
                return $"{operand}: {(File.Exists(ProviderPaths.Unresolved(SessionState, operand!)) ? "Not a directory" : "No such file or directory")}";
            case System.Management.Automation.DriveNotFoundException when operand is not null:
                return $"{operand}: No such file or directory";
            case var _ when failure is ParameterBindingException && args.Length > 1 && !args[0].StartsWith('-'):
                return "too many arguments";
            case var other:
                return operand is null ? other.Message : $"{operand}: {other.Message}";
        }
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
}
