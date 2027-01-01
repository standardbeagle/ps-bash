using System.Management.Automation;
using System.Text;

namespace PsBash.Cmdlets;

// Pipeline records: their text, their bytes, their lines.
public static partial class BashRuntime
{
    // ---- Raw (escaped-byte) text I/O for the psm1 helpers --------------------------------------
    // The psm1 cannot reliably resolve [PsBash.Core.RawBytes] (Transpiler.dll may not be loaded when a
    // psm1 function runs, see NormalizeWindowsPath), so it reaches the codec through these.

    /// <summary>The escaped-byte UTF-8 <see cref="System.Text.Encoding"/> (<see cref="PsBash.Core.RawBytes"/>).</summary>
    public static System.Text.Encoding RawEncoding => PsBash.Core.RawBytes.Encoding;

    /// <summary>Write (or append) <paramref name="text"/> as its exact bytes: markers back to single bytes.</summary>
    public static void WriteRawText(string path, string text, bool append = false)
    {
        FileSystemHelpers.ThrowIfNotWritableName(path);
        var bytes = PsBash.Core.RawBytes.GetBytes(text);
        if (append)
        {
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            fs.Write(bytes, 0, bytes.Length);
        }
        else
        {
            File.WriteAllBytes(path, bytes);
        }
        WorkspaceCache.NotifyWrite(path);
    }

    /// <summary>Read a whole file as text: BOM-tolerant, invalid UTF-8 bytes as escaped-byte markers.</summary>
    public static string ReadRawText(string path) => BashFileSystem.ReadAllTextRaw(path);

    /// <summary>
    /// Builds a BashObject, reproducing the psm1 <c>New-BashObject</c> contract:
    /// <list type="bullet">
    /// <item>Fast path — default <c>PsBash.TextOutput</c> type with no
    /// <paramref name="noTrailingNewline"/> returns a bare <see cref="string"/>
    /// (avoids the PSObject allocation for the common line-by-line case).</item>
    /// <item>Slow path — a typed object or a no-trailing-newline marker returns
    /// a <see cref="PSObject"/> carrying <c>PSTypeName</c>, <c>BashText</c>, and
    /// optional <c>NoTrailingNewline</c> / <c>Command</c> note properties.</item>
    /// </list>
    /// Normalizes a single trailing <c>\n</c> off BashText for the implicit-
    /// newline path only. A <paramref name="noTrailingNewline"/> object means
    /// "the serializer must emit these bytes EXACTLY — it adds no record
    /// boundary"; stripping there would silently delete output the producer
    /// emitted on purpose (<c>printf '%s\n' b</c> builds <c>"b\n"</c> and passes
    /// the flag so no extra newline is appended — the <c>"\n"</c> it already
    /// contains must survive; the old unconditional strip turned it into
    /// <c>"b"</c>, dropping the newline whenever another frame followed).
    /// </summary>
    public static object NewBashObject(
        string bashText,
        string typeName = "PsBash.TextOutput",
        bool noTrailingNewline = false,
        string? command = null)
    {
        if (!noTrailingNewline)
            bashText = NormalizeBashText(bashText);

        if (typeName == "PsBash.TextOutput" && !noTrailingNewline)
        {
            return bashText;
        }

        var obj = new PSObject();
        obj.TypeNames.Insert(0, typeName);
        obj.Properties.Add(new PSNoteProperty("BashText", bashText));
        if (noTrailingNewline)
        {
            obj.Properties.Add(new PSNoteProperty("NoTrailingNewline", true));
        }
        if (command != null)
        {
            obj.Properties.Add(new PSNoteProperty("Command", command));
        }
        return obj;
    }

    /// <summary>
    /// <c>ToString()</c> of every <c>PsBash.*</c> output type: its <c>BashText</c>. The psm1 registers this
    /// as a type-level <c>CodeMethod</c> (Update-TypeData), once in every runspace it is imported into.
    /// It was a <c>ScriptMethod</c>, <c>{ $this.BashText }</c>, and that leaked whole runspaces: the script
    /// block literal is bound to the importing runspace's session state, the type table holds the script
    /// block, and PowerShell's process-wide call-site rule caches (<c>PSGetMemberBinder</c> /
    /// <c>PSInvokeMemberBinder</c>) capture the type table of the runspace a rule was built in. A host
    /// discards a runspace per command, so each discarded one stayed reachable with its every function,
    /// alias and variable — a warm host grew past 1.5 GB of live heap over a differential run (94 runspaces
    /// alive) and its memory guard then stopped every command. A static method holds no session state.
    /// Reads the property directly: <see cref="GetBashText"/> falls back to <c>ToString()</c>.
    /// </summary>
    public static string BashTextToString(PSObject instance)
        => instance?.Properties["BashText"]?.Value?.ToString() ?? string.Empty;

    /// <summary>
    /// Splits <paramref name="text"/> on <c>\n</c> and returns one BashObject
    /// per line, matching the psm1 <c>Emit-BashLine</c> contract: bash stdout is
    /// a byte stream and <c>\n</c> is a record boundary. The final line is
    /// marked <c>NoTrailingNewline</c> when the source text had no trailing
    /// newline. Empty input yields an empty sequence.
    /// </summary>
    public static IEnumerable<object> EmitBashLines(string? text, string? command = null)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        bool hasTrailingNewline = text![^1] == '\n';
        string stripped = hasTrailingNewline
            ? text.Substring(0, text.Length - 1)
            : text;
        string[] lines = stripped.Split('\n');

        for (int i = 0; i < lines.Length; i++)
        {
            bool isLast = i == lines.Length - 1;
            bool noNl = isLast && !hasTrailingNewline;
            yield return NewBashObject(lines[i], "PsBash.TextOutput", noNl, command);
        }
    }

    /// <summary>
    /// Extracts the string payload of any pipeline object, matching the psm1
    /// <c>Get-BashText</c>: <c>null</c> -&gt; empty, <see cref="string"/> -&gt;
    /// itself, an object exposing a <c>BashText</c> property -&gt; that value,
    /// otherwise the object's <c>ToString()</c>.
    /// </summary>
    /// <summary>
    /// The exact bytes-as-text a stdout record contributes to a file (<c>tee</c>,
    /// <c>&gt; file</c>): <see cref="WrittenBytes"/>.
    /// </summary>
    public static string RecordFilePayload(PSObject record) => WrittenBytes(record);

    /// <summary>
    /// True when <paramref name="item"/> carries its EXACT bytes (<c>NoTrailingNewline</c>: <c>printf</c>, <c>echo -n</c>,
    /// a piece): no record boundary is appended to its text. The one reader of that flag in PsBash.Cmdlets
    /// (guard <c>RecordBytesGuardTests</c>).
    /// </summary>
    public static bool IsExactBytes(object? item)
        => item is PSObject pso && pso.Properties[PsBash.Core.StdoutRecord.ExactBytesProperty]?.Value is true;

    /// <summary>
    /// THE bytes of a stdout record (<see cref="PsBash.Core.StdoutRecord.Bytes"/>): its text plus the line boundary
    /// <paramref name="eol"/> — always, even when the text already ends in <c>\n</c> — unless it carries its exact bytes
    /// (<see cref="IsExactBytes"/>). The renderer, <c>$(…)</c>, files, a child's stdin and every line reader use this
    /// rule, so <c>cmd</c>, <c>cmd | cat</c>, <c>cmd &gt; f</c> and <c>$(cmd)</c> cannot disagree (spec
    /// <c>runtime-functions.md</c> §Partial lines).
    /// </summary>
    public static string RecordBytes(object? item, string eol = "\n")
        => PsBash.Core.StdoutRecord.Bytes(GetBashText(item), IsExactBytes(item), eol);

    /// <summary><see cref="RecordBytes"/> as they are WRITTEN, to a file, a program or the host's output: with what the
    /// file's line had beside its text (<see cref="PsBash.Core.StdoutRecord.BesideProperty"/>).</summary>
    internal static string WrittenBytes(object? item, string eol = "\n")
        => Beside(item) is not 0 and int beside
            ? PsBash.Core.StdoutRecord.Written(GetBashText(item), IsExactBytes(item), beside, eol)
            : RecordBytes(item, eol);

    /// <summary>What the record's line had beside its text; 0 for a plain string and for every other record.</summary>
    internal static int Beside(object? item)
        => item is PSObject { BaseObject: not string } pso && pso.Properties[PsBash.Core.StdoutRecord.BesideProperty]?.Value is int beside ? beside : 0;

    internal static bool HasMark(object? item) => (Beside(item) & PsBash.Core.StdoutRecord.Mark) != 0;

    /// <summary>Takes the byte-order mark of a file's <paramref name="first"/> line and the CR of a terminated CRLF line out of
    /// <paramref name="text"/>; what was taken, for <see cref="WithBeside"/>.</summary>
    internal static int TakeBeside(ref string text, bool first, bool terminated)
    {
        int beside = 0;
        if (first && text.Length > 0 && text[0] == '\uFEFF') { text = text[1..]; beside |= PsBash.Core.StdoutRecord.Mark; }
        if (terminated && text.Length > 0 && text[^1] == '\r') { text = text[..^1]; beside |= PsBash.Core.StdoutRecord.Cr; }
        return beside;
    }

    /// <summary><paramref name="record"/>, a fresh one, with what its line had beside the text.</summary>
    internal static object WithBeside(object record, int beside)
    {
        if (beside == 0) return record;
        var pso = record as PSObject;
        if (pso is null || pso.BaseObject is string)
        {
            pso = new PSObject();
            pso.TypeNames.Insert(0, "PsBash.TextOutput");
            pso.Properties.Add(new PSNoteProperty("BashText", GetBashText(record)));
        }
        pso.Properties.Add(new PSNoteProperty(PsBash.Core.StdoutRecord.BesideProperty, beside));
        return pso;
    }

    // ---- Pipeline record kinds (docs/specs/runtime-functions.md "Pipeline record kinds") ----
    // FILTERS (output line == an input line) pass the upstream object through; TRANSFORMERS
    // emit fresh text. These helpers are the ONE definition of "does this record end in a
    // newline" so no cmdlet re-derives the sed-R21 rule.

    /// <summary>
    /// True when <paramref name="item"/> is a record whose bytes end WITHOUT a newline: it is
    /// marked <c>NoTrailingNewline</c> (printf / <c>echo -n</c>) AND its BashText does not
    /// itself end in <c>\n</c> (<c>printf '%s\n'</c> embeds the terminator and passes the
    /// flag only so none is appended). A record may be multi-line (<c>printf 'b\na'</c> is one
    /// object); then only its LAST line is unterminated.
    /// </summary>
    public static bool IsUnterminated(object? item)
        => IsExactBytes(item) && !GetBashText(item).EndsWith('\n');

    /// <summary>
    /// A fresh text record: a bare string (rendered with a record boundary), or — when
    /// <paramref name="unterminated"/> — a <c>NoTrailingNewline</c> object whose bytes are
    /// emitted EXACTLY. The one way a TRANSFORMER (or a filter splitting a multi-line record)
    /// emits a line; never carries the upstream object's type or flag.
    /// </summary>
    public static object TextRecord(string text, bool unterminated)
        => unterminated
            ? NewBashObject(text, "PsBash.TextOutput", noTrailingNewline: true)
            : NewBashObject(text);

    /// <summary>
    /// A record standing for exactly <paramref name="bytes"/> (a stream slice that may end in a newline, in
    /// several, or in none). Bytes ending in ONE newline become a plain line record without it (the record boundary,
    /// <see cref="RecordBytes"/>, puts it back); anything else — no final newline, or a final EMPTY line
    /// (<c>"x\n\n"</c>) — is kept as exact bytes. (The plain record <c>"x\n"</c> has the same bytes, but a producer never
    /// makes one: readers not yet on <see cref="RecordBytes"/> — wc, awk — still take its final <c>\n</c> as its own.)
    /// Never hand-build a record from a byte slice: a bare string that still ends in its own <c>\n</c> stands for one
    /// newline MORE than the slice had.
    /// </summary>
    public static object BytesRecord(string bytes)
        => bytes.Length > 0 && bytes[^1] == '\n' && (bytes.Length == 1 || bytes[^2] != '\n')
            ? NewBashObject(bytes[..^1])
            : NewBashObject(bytes, "PsBash.TextOutput", noTrailingNewline: true);

    /// <summary>
    /// The lines of a (possibly multi-line) record, each with whether it is unterminated: only
    /// the LAST line of an <see cref="IsUnterminated"/> record is. The one splitter every
    /// transformer uses so a stdin record (<c>printf 'b\na'</c>) and a file line
    /// (<c>TextLine.HasTrailingNewline == false</c>) carry the missing final newline the same way.
    /// </summary>
    public static IEnumerable<(string Text, bool Unterminated)> RecordLines(object? item)
    {
        var pieces = SplitRecord(item, out bool unterminated);
        for (int p = 0; p < pieces.Length; p++)
            yield return (pieces[p], unterminated && p == pieces.Length - 1);
    }

    /// <summary>
    /// THE record → lines splitter (spec <c>runtime-functions.md</c> §Partial lines): the lines of the record's
    /// bytes (<see cref="RecordBytes"/>), computed without building them. A plain record is its text plus the
    /// boundary newline, so its lines are its text split on <c>\n</c> (<c>"a\n"</c> = <c>a</c>, <c>""</c>; <c>""</c> =
    /// one empty line); an exact-bytes record is <see cref="SplitBytes"/> of its text. <paramref name="unterminated"/>
    /// = true when the LAST line has no newline (<see cref="IsUnterminated"/>). Never <c>TrimEnd('\n')</c> record text:
    /// that eats the trailing empty lines (<c>printf 'a\n\n' | grep -c ''</c> counted 1, bash 2). Guards:
    /// <c>RecordSplitGuardTests</c>, <c>RecordBytesGuardTests</c>. The CR of a CRLF line ending is dropped
    /// (<see cref="PsBash.Core.CrLf"/>): a line reader sees Windows text as its LF copy. A byte copier (<c>cat</c>) uses
    /// <see cref="SplitRecordExact"/>.
    /// </summary>
    public static string[] SplitRecord(object? item, out bool unterminated)
        => PsBash.Core.CrLf.TrimLineEnds(SplitRecordExact(item, out unterminated), unterminated);

    /// <summary>
    /// The lines a <c>while read</c> loop fed a record list (<c>done &lt; f</c>, a here-string) binds, one per pass: the
    /// record's text (its <c>BashText</c>, else the value as a string), ONE trailing newline dropped (<c>a\n\n</c> keeps its
    /// empty last line), split on LF, and the CR of every CRLF ending dropped (<see cref="PsBash.Core.CrLf"/>). The CR that
    /// ends an unterminated tail (<c>printf 'x\r'</c>) is data. <paramref name="unterminated"/> = no newline ends the last
    /// one: it goes on in the next record, or <c>read</c> fails on it (<see cref="ReadLoopJoiner"/>, the one caller).
    /// </summary>
    internal static string[] ReadLoopLines(PSObject? record, out bool unterminated)
    {
        string text = record?.Properties["BashText"] is { } bt
            ? bt.Value?.ToString() ?? ""
            : record is null ? "" : LanguagePrimitives.ConvertTo<string>(record.BaseObject);
        text = ReadFields.WithoutNul(text);
        bool endsNl = text.EndsWith('\n');
        var lines = (endsNl ? text[..^1] : text).Split('\n');
        unterminated = !endsNl && IsExactBytes(record);
        return PsBash.Core.CrLf.TrimLineEnds(lines, unterminated);
    }

    /// <summary>
    /// <see cref="SplitRecord"/> keeping every CR: the lines of the record's exact bytes. For a command that copies bytes
    /// (<c>cat</c>, <c>cat -v</c> showing <c>^M</c>), never for one that reads lines.
    /// </summary>
    public static string[] SplitRecordExact(object? item, out bool unterminated)
    {
        string text = GetBashText(item);
        if (IsExactBytes(item)) return SplitBytes(text, out unterminated);
        unterminated = false;
        return text.Split('\n');
    }

    /// <summary>
    /// The lines of a byte-stream text: a final <c>\n</c> ends the last line (it does not start an empty one),
    /// every earlier <c>\n</c> ends a line, so <c>"a\n\n"</c> is <c>a</c> and <c>""</c>. No bytes is no line
    /// (<c>printf ''</c>). <paramref name="unterminated"/> = the bytes do not end in <c>\n</c>.
    /// </summary>
    public static string[] SplitBytes(string bytes, out bool unterminated)
    {
        unterminated = bytes.Length == 0 || bytes[^1] != '\n';
        if (bytes.Length == 0) return Array.Empty<string>();
        return (unterminated ? bytes : bytes[..^1]).Split('\n');
    }

    /// <summary>
    /// The record a passed-through FILTER may emit when the command always terminates its
    /// last line (grep, sort, uniq, shuf …): the original object, unless it carries the
    /// missing-newline flag, in which case a fresh terminated text record — the stale flag
    /// would glue it to whatever follows (<c>printf 'b\na' | sort</c> must end <c>b\n</c>).
    /// </summary>
    public static object PassTerminated(object item)
        => IsUnterminated(item) ? NewBashObject(GetBashText(item)) : item;

    /// <summary>
    /// Fresh text records for an exact byte slice (<c>head -c</c> / <c>tail -c</c>): one record
    /// per line, every line terminated except the last when the slice does not end in
    /// <c>\n</c> — so the rendered bytes are exactly the slice.
    /// </summary>
    public static IEnumerable<object> ByteSliceRecords(string slice)
    {
        if (slice.Length == 0) yield break;
        bool endsNl = slice[^1] == '\n';
        var lines = (endsNl ? slice[..^1] : slice).Split('\n');
        for (int i = 0; i < lines.Length; i++)
            yield return TextRecord(lines[i], unterminated: !endsNl && i == lines.Length - 1);
    }

    /// <summary>
    /// The exact byte-stream text of a record sequence: the concatenated <see cref="RecordBytes"/> of its
    /// records. What a byte-oriented consumer (<c>head -c</c>, <c>tail -c</c>) must slice.
    /// </summary>
    public static string RecordStreamText(IEnumerable<object> items)
    {
        var sb = new StringBuilder();
        foreach (var item in items)
        {
            sb.Append(GetBashText(item));
            if (!IsExactBytes(item)) sb.Append('\n'); // RecordBytes, without the per-record copy
        }
        return sb.ToString();
    }

    public static string GetBashText(object? inputObject)
    {
        if (inputObject is null)
        {
            return string.Empty;
        }
        if (inputObject is string s)
        {
            return s;
        }

        var pso = inputObject as PSObject ?? PSObject.AsPSObject(inputObject);
        var prop = pso.Properties["BashText"];
        if (prop != null)
        {
            return prop.Value?.ToString() ?? string.Empty;
        }

        return StringifyForeign(pso);
    }

    /// <summary>
    /// Stringifies a pipeline object that carries no <c>BashText</c> — i.e. one
    /// a FOREIGN producer fanned out (<c>Get-ChildItem</c>, <c>Invoke-SqlCmd</c>,
    /// any unmapped PowerShell command).
    ///
    /// <see cref="PSObject.ToString()"/> runs PowerShell's extended-type-system
    /// string-conversion machinery, which cost ~385 B per call on a wrapped
    /// <see cref="FileInfo"/> while the wrapped object's OWN
    /// <c>ToString()</c> cost ~1 B for the identical bytes. On a fan-out that is
    /// once per LINE, so it dominated the consumer's per-item allocation (S4 of
    /// the fan-out epic; the BashText probe above is only ~41 B).
    ///
    /// The base object's <c>ToString()</c> is byte-identical to the ETS result
    /// EXCEPT for three shapes, which therefore keep the ETS path:
    /// <list type="bullet">
    /// <item>an EMPTY base (<see cref="PSCustomObject"/>) — ETS renders the
    /// property bag as <c>@{a=1; b=2}</c>, the base renders nothing;</item>
    /// <item>an ENUMERABLE base — ETS unravels it to its space-joined elements
    /// (this is why <c>"$array"</c> prints <c>1 2 3</c>), the base renders
    /// <c>System.Object[]</c>;</item>
    /// <item>an instance- or type-table-defined <c>ToString</c> override
    /// (<c>Add-Member ToString</c>, <c>Set-BashDisplayProperty</c>, a
    /// types.ps1xml <c>ScriptMethod</c>/<c>CodeMethod</c>) — the whole point of
    /// which is to replace the base's rendering.</item>
    /// </list>
    /// The override probe is what stops this from being a semantic change; it
    /// costs ~105 B, so the fast path is a real ~3/4 cut rather than a total
    /// one. Correctness over the last quarter: dropping a typed object's chosen
    /// rendering to save an allocation is the trade this slice must not make.
    /// </summary>
    private static string StringifyForeign(PSObject pso)
    {
        object? baseObject = pso.ImmediateBaseObject;

        if (baseObject is null || baseObject is PSCustomObject)
        {
            return pso.ToString();
        }
        if (baseObject is not string && baseObject is System.Collections.IEnumerable)
        {
            return pso.ToString();
        }
        if (pso.Methods["ToString"] is PSScriptMethod or PSCodeMethod)
        {
            return pso.ToString();
        }

        return baseObject.ToString() ?? string.Empty;
    }
}
