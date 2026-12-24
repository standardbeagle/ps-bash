using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>gtui</c> — an interactive git-status pane (the first lazygit-style TUI for ps-bash). Navigate changed files
/// with ↑↓ / j k (PgUp/PgDn, Home/End), <c>s</c> stages a file's changes, <c>u</c> unstages it, Space toggles (the
/// view refreshes after each and the focus stays on the file), Enter expands a row's detail, <c>r</c> refreshes,
/// <c>q</c> / Esc / Ctrl+C quits. Coloured by the <c>git</c> stylesheet through the same Strata + Spectre interactive
/// loop as <c>Show-Styled</c>. Mutating actions are limited to staging (see <see cref="GitTuiModel"/>) — use native
/// <c>git</c> for commits / rebases / pushes. Strata-gated (ships only with the styling cmdlets).
/// </summary>
/// <remarks>
/// It needs the terminal on both sides (<see cref="TuiList.WhyNotInteractive(PSCmdlet, bool)"/>): with stdin or stdout
/// not a terminal (<c>gtui | cat</c>, <c>x=$(gtui)</c>, <c>gtui &lt; /dev/null</c>, <c>ps-bash -c gtui</c>) it does
/// not open, says why on stderr and exits 1.
/// </remarks>
[Cmdlet(VerbsLifecycle.Invoke, "BashGitTui")]
public sealed class InvokeBashGitTuiCommand : BashCmdlet
{
    private readonly CancellationTokenSource _stop = new();

    /// <summary><c>--help</c> / <c>-h</c>; gtui takes no other argument.</summary>
    [Parameter(Position = 0, ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    protected override void StopProcessing() => _stop.Cancel();

    protected override void EndProcessing()
    {
        var args = Arguments ?? Array.Empty<string>();
        if (args.Any(a => a is "--help" or "-h"))
        {
            foreach (var line in GitTuiModel.Usage.Split('\n'))
            {
                WriteObject(line);
            }

            FileSystemHelpers.SetLastExitCode(this, 0);
            return;
        }

        if (args.Length > 0)
        {
            FileSystemHelpers.WriteStderr(this, $"gtui: unexpected argument '{args[0]}' (try: gtui --help)");
            FileSystemHelpers.SetLastExitCode(this, 2);
            return;
        }

        if (TuiList.WhyNotInteractive(this, viewsPipelineInput: false) is { } why)
        {
            FileSystemHelpers.WriteBashError(this,
                $"gtui: needs an interactive terminal ({why}). For a static view: psgit status | Format-Styled git");
            return;
        }

        string? cwd;
        try { cwd = SessionDirectory.ForProgram(SessionState); }
        catch (SessionDirectory.FolderGoneException ex)
        {
            FileSystemHelpers.WriteBashError(this, "gtui: " + ex.Message);
            FileSystemHelpers.SetLastExitCode(this, SessionDirectory.FolderGoneException.Status);
            return;
        }

        StyledInteractiveSession.RunGitStatus(cwd, _stop.Token);
        FileSystemHelpers.SetLastExitCode(this, 0);
    }

    protected override void DisposeResources() => _stop.Dispose();
}
