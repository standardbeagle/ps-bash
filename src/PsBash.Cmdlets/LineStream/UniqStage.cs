namespace PsBash.Cmdlets;

/// <summary>
/// <c>uniq</c> pipeline mode for the fused streaming lane (S2 of the fan-out epic).
///
/// <para><b>This stage IS lazy</b>, including <c>-c</c>. The slice brief assumed
/// <c>uniq -c</c> is blocking like <c>sort</c>; it is not, and neither is the real
/// cmdlet — <c>uniq</c> only ever needs the CURRENT RUN of adjacent equal lines
/// (previous line, previous key, run count), so the buffer is three fields, not the
/// input. A run's representative is emitted as soon as the run ends, and the final
/// run is flushed at end of input. <c>… | uniq | head -n 3</c> therefore still
/// early-exits its producer, exactly like the other streaming cores. (The blocking
/// caveat in this wave belongs to <see cref="SortStage"/> alone.)</para>
///
/// <para><b>One home with <see cref="InvokeBashUniqCommand"/></b>: which lines are equal, which runs are
/// printed and as what is <see cref="UniqRuns"/>, for both; the byte-parity tests diff both paths over the
/// certified argv.</para>
///
/// <para><b>Certified argv subset:</b> every argv the cmdlet accepts with no file operands and
/// no <c>-D</c>/<c>--all-repeated</c> — <c>-c -d -u -i -f N -s N -w N</c> (bundled, joined, long,
/// abbreviated, obsolete <c>-N</c>). The cmdlet's own <see cref="InvokeBashUniqCommand.Plan"/>
/// resolves and validates the argv for both lanes. DECLINED: file operands, <c>-D</c> /
/// <c>--all-repeated</c> (group-separator methods live in the cmdlet), a bad number, an
/// <c>-z</c> / <c>--group</c> (NUL records, group separators), <c>--help</c> / <c>--version</c>, unknown flags.</para>
/// </summary>
internal sealed class UniqStage : ILineStreamStage
{
    private readonly InvokeBashUniqCommand.UniqArgs _plan;

    private UniqStage(InvokeBashUniqCommand.UniqArgs plan) => _plan = plan;

    /// <summary>uniq's certified subset has no non-zero exit path (a file-read failure
    /// is the cmdlet's only exit-1, and file mode is declined).</summary>
    public int ExitCode => 0;

    /// <summary>Argv gate: the cmdlet's own resolver decides, so this core can NEVER accept an argv
    /// the cmdlet would reject or read differently. Declined: file operands (file mode), scan or
    /// value errors, --help/--version, and -D/--all-repeated (its group-separator methods are the
    /// cmdlet's).</summary>
    internal static ILineStreamStage? TryCreate(string[] argv)
    {
        var plan = InvokeBashUniqCommand.Plan(argv);
        // -z (NUL records) and --group are the cmdlet's: the fused lane carries \n-terminated lines only.
        if (plan.Declined || plan.Operands.Count > 0 || plan.AllRepeated || plan.Zero || plan.GroupMethod is not null) return null;
        return new UniqStage(plan);
    }

    /// <summary>
    /// Lazy adjacent dedup. State is the current run only (<see cref="UniqRuns"/>) — no buffering of the
    /// input, so a downstream early-exit still propagates upstream.
    /// </summary>
    public IEnumerable<string> Run(IEnumerable<string> input)
    {
        var runs = new UniqRuns(_plan);
        foreach (var item in input)
        {
            // Same record expansion as the cmdlet's ProcessRecord (BashRuntime.SplitRecord).
            // Fused producers yield one bare line, so this is one piece in the normal case.
            foreach (var line in LineStreamRecord.SubLines(item))
            {
                if (runs.StartsRun(line, out var ended) && TryText(runs, ended, out var text)) yield return text!;
            }
        }

        if (TryText(runs, runs.Current, out var last)) yield return last!;
    }

    private static bool TryText(UniqRuns runs, UniqRun? ended, out string? text)
    {
        text = ended is { } run && runs.IsPrinted(run) ? runs.Text(run) : null;
        return text is not null;
    }
}
