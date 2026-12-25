namespace PsBash.Core;

/// <summary>
/// THE bytes of one stdout pipeline record — the single rule every place a record becomes bytes or lines shares:
/// the host renderer (SdkWorker), a background job's output (BashJobOutput), the fused lane's batch renderer,
/// <c>&gt; file</c> / <c>tee</c>, <c>$(…)</c> (ConvertTo-BashCapture), <c>source &lt;(…)</c>, a child's stdin, and every
/// line reader (<c>BashRuntime.SplitRecord</c> / <c>LineAssembler</c> / <c>RecordStreamText</c>). SMA-free on purpose: the
/// host (via Core) and the cmdlets both reference this assembly; <c>BashRuntime.RecordBytes</c> is the record-level
/// wrapper the cmdlets call.
/// <para>
/// A plain record is a LINE: its text plus the newline the record boundary stands for — ALWAYS, even when the text
/// itself already ends in <c>\n</c> (<c>jq -r</c> of <c>"a\n"</c>, <c>basename $'a\n'</c> emit the plain record
/// <c>"a\n"</c>, which is <c>a\n\n</c> in bash). A record marked <see cref="ExactBytesProperty"/> (<c>printf</c>,
/// <c>echo -n</c>, an unterminated piece) is exactly its text, no boundary added. REGRESSION: the renderer appended
/// the boundary always while the readers skipped it for a plain text ending in <c>\n</c>, so <c>jq -r . | wc -l</c> was
/// 1 where the screen showed (and bash counts) 2 (spec <c>runtime-functions.md</c> §Partial lines).
/// </para>
/// </summary>
public static class StdoutRecord
{
    /// <summary>The note property that marks a record as carrying its exact bytes (no record boundary appended).</summary>
    public const string ExactBytesProperty = "NoTrailingNewline";

    /// <summary>
    /// The note property of a line of a named file (<c>cat f</c>, <c>head f</c>, <c>grep x f</c>, <c>sed … f</c>) that has more bytes
    /// than its text: <see cref="Mark"/> when it is the first line of a file with a UTF-8 byte-order mark, <see cref="Cr"/>
    /// when it ends in CRLF, or both.
    /// <para>
    /// <b>Rule.</b> A command that reads text (<c>grep '^x'</c>, <c>$(cat f)</c>, <c>while read</c>) meets the text alone; whatever
    /// WRITES the record's bytes, to a file, a program or the host's output, writes them too (<see cref="Written"/>). Spec:
    /// intentional-differences.md, "Byte-order mark" and "CRLF line endings".
    /// </para>
    /// </summary>
    public const string BesideProperty = "BesideText";

    public const int Mark = 1, Cr = 2;

    /// <summary>The bytes to write for a record with <paramref name="beside"/> its text (0: none).</summary>
    public static string Written(string text, bool exact, int beside, string eol = "\n")
    {
        if ((beside & Cr) != 0) text = exact && text.EndsWith('\n') ? text[..^1] + "\r\n" : text + "\r";
        string bytes = Bytes(text, exact, eol);
        return (beside & Mark) != 0 ? "\uFEFF" + bytes : bytes;
    }

    /// <summary>The bytes of a record whose text is <paramref name="text"/>: the text verbatim when it is
    /// <paramref name="exact"/>, otherwise the text plus the line boundary <paramref name="eol"/>.</summary>
    public static string Bytes(string text, bool exact, string eol = "\n") => exact ? text : text + eol;
}
