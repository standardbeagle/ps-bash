using System.Management.Automation;

namespace PsBash.Cmdlets;

/// <summary>
/// How a child's output becomes pipeline records, decided by what takes it. The one place this is chosen; the rule is
/// <c>docs/specs/stdio-messaging.md</c> section 5.
/// <para>
/// A command that reads text gets lines without their CR, as before. What writes bytes, a file or another program, gets every
/// byte: the CR and a byte-order mark stand beside the line's text (<see cref="PsBash.Core.StdoutRecord.BesideProperty"/>),
/// so a reader further down still meets the text alone.
/// </para>
/// </summary>
/// <param name="KeepsBytes">Lines carry their CR, and the first one the byte-order mark, beside the text.</param>
/// <param name="Whole">The next stage only writes: each piece read is one record of exact bytes, not cut into lines.</param>
/// <param name="ExactStderr">stderr goes to a file or down the pipe on its own (<c>2&gt; f</c>): its CRs stay.</param>
public readonly record struct ChildOutputForm(bool KeepsBytes = false, bool Whole = false, bool ExactStderr = false)
{
    /// <summary>The form for output <paramref name="cmdlet"/> writes. <paramref name="exact"/>: the script sends it somewhere
    /// as bytes; without it only what the next stage says counts, and output that goes straight on is as before.</summary>
    internal static ChildOutputForm For(PSCmdlet cmdlet, bool exact)
    {
        var next = StderrMerge.NextStage(cmdlet);
        return new ChildOutputForm(exact || next is not null, OnlyWrites(next), StderrMerge.Redirected(cmdlet));
    }

    /// <summary>True when the stage <paramref name="cmdlet"/> feeds writes the bytes or passes them on.</summary>
    internal static bool WrittenAsBytes(PSCmdlet cmdlet)
        => StderrMerge.NextStage(cmdlet) is { } next && (OnlyWrites(next) || next is InvokeBashCatCommand or InvokeBashTeeCommand or ConvertToBashNativeStdinCommand);

    private static bool OnlyWrites(Cmdlet? next) => next is InvokeBashRedirectCommand redirect && redirect.WritesStdoutToFile();
}
