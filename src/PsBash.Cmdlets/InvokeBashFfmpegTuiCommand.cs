using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// <c>avtui</c> — an interactive media gallery: every video / audio / image in a directory, probed (in parallel) and
/// listed, with single-key capture. <c>↑↓</c> / <c>j k</c> move, Enter expands a row's full probe detail, <c>s</c>
/// grabs a still from the middle of the focused clip, <c>g</c> builds a demo GIF, <c>c</c> a browser-safe MP4,
/// <c>r</c> rescans, <c>q</c> quits — and each new artifact appears in the list as soon as it is written. A capture
/// never replaces a file: it takes the first free name (<c>clip-demo.mp4</c>, <c>clip-demo-2.mp4</c>, …). Coloured by
/// the <c>av</c> stylesheet through the same Strata + Spectre loop as <c>Show-Styled</c>. Strata-gated (ships only
/// with the styling cmdlets).
/// </summary>
/// <remarks>Like <c>gtui</c>, it does not open unless stdin and stdout are the terminal: it says why on stderr and
/// exits 1 (<see cref="TuiList.WhyNotInteractive(PSCmdlet, bool)"/>).</remarks>
[Cmdlet(VerbsLifecycle.Invoke, "BashFfmpegTui")]
public sealed class InvokeBashFfmpegTuiCommand : BashCmdlet
{
    private readonly CancellationTokenSource _stop = new();

    /// <summary>The directory (or single file) to open. Omitted → the current directory.</summary>
    [Parameter(Position = 0, ValueFromRemainingArguments = true)]
    public string[]? Arguments { get; set; }

    protected override void StopProcessing() => _stop.Cancel();

    /// <inheritdoc/>
    protected override void EndProcessing()
    {
        var args = Arguments ?? Array.Empty<string>();
        if (args.Any(a => a is "--help" or "-h"))
        {
            foreach (var line in Media.AvGallery.Usage.Split('\n'))
            {
                WriteObject(line);
            }

            FileSystemHelpers.SetLastExitCode(this, 0);
            return;
        }

        string? cwd = null;
        try { cwd = SessionDirectory.StartOf(SessionState); }
        catch { /* provider path unavailable: names start from SessionDirectory.Of */ }

        var operand = args.FirstOrDefault(a => !a.StartsWith('-'));
        var target = operand is null
            ? cwd ?? SessionDirectory.Of(SessionState)
            : Path.IsPathRooted(operand) ? operand : Path.Combine(cwd ?? SessionDirectory.Of(SessionState), operand);

        if (!File.Exists(target) && !Directory.Exists(target))
        {
            FileSystemHelpers.WriteBashError(this, $"avtui: {operand ?? target}: No such file or directory");
            return;
        }

        if (TuiList.WhyNotInteractive(this, viewsPipelineInput: false) is { } why)
        {
            FileSystemHelpers.WriteBashError(this,
                $"avtui: needs an interactive terminal ({why}). For a static view: psav probe *.mp4 | Format-Styled av");
            return;
        }

        string? folder;
        try { folder = SessionDirectory.ForProgram(SessionState); }
        catch (SessionDirectory.FolderGoneException ex)
        {
            FileSystemHelpers.WriteBashError(this, "avtui: " + ex.Message);
            FileSystemHelpers.SetLastExitCode(this, SessionDirectory.FolderGoneException.Status);
            return;
        }

        StyledInteractiveSession.RunMediaGallery(target, folder, _stop.Token);
        FileSystemHelpers.SetLastExitCode(this, 0);
    }

    protected override void DisposeResources() => _stop.Dispose();
}
