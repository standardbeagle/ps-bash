namespace PsBash.Cmdlets;

/// <summary>
/// Whether a sed script works on a line's exact bytes, its CR included, or on the line as <see cref="PsBash.Core.CrLf"/>
/// reads it. Decided ONCE, from the whole script, never line by line.
/// <para>
/// Most scripts say nothing about line ends: they match the line without the CR of a CRLF (<c>s/x$/y/</c> works on a
/// Windows file), and every line is written back with the end it had. A script that names a CR, or a class that holds one
/// (<c>s/\r$//</c>, <c>s/[[:space:]]*$//</c>), or that joins, keeps, splits or shows lines, gets the exact bytes, as GNU sed.
/// Spec: intentional-differences.md, "CRLF line endings"; table: SedLineEndsTests.
/// </para>
/// </summary>
internal static class SedLineEnds
{
    /// <summary>Commands that see or move the line as bytes: joined lines, the hold space, <c>l</c>, a written file, a run program.</summary>
    private const string ByteCommands = "NDPGHghxlwWe";

    public static bool WorksOnExactBytes(IEnumerable<string> scripts, IEnumerable<InvokeBashSedCommand.SedCommand> commands, bool nullData)
        => nullData
           || commands.Any(c => ByteCommands.Contains(c.Type) || (c.Type == 's' && (c.FileName is not null || c.Eval)))
           || scripts.Any(NamesACr);

    /// <summary>The text holds a CR itself, an escape for one (<c>\r</c>, <c>\x0d</c>, <c>\o15</c>, <c>\d13</c>,
    /// <c>\cM</c>), or a class that contains it (<c>\s</c>, <c>[:space:]</c>, <c>[:cntrl:]</c>). An escaped backslash
    /// (<c>C:\\repo</c>) begins no escape.</summary>
    internal static bool NamesACr(string script)
    {
        if (script.Contains('\r') || script.Contains("[:space:]", StringComparison.Ordinal) || script.Contains("[:cntrl:]", StringComparison.Ordinal))
            return true;
        for (int i = 0; i + 1 < script.Length; i++)
        {
            if (script[i] != '\\') continue;
            i++;
            var rest = script.AsSpan(i + 1);
            switch (script[i])
            {
                case 'r' or 's': return true;
                case 'x' when rest.StartsWith("0d", StringComparison.OrdinalIgnoreCase) || IsNumber(rest, "d", hex: true): return true;
                case 'o' when rest.StartsWith("015", StringComparison.Ordinal) || IsNumber(rest, "15"): return true;
                case 'd' when rest.StartsWith("013", StringComparison.Ordinal) || IsNumber(rest, "13"): return true;
                case 'c' when rest.Length > 0 && rest[0] is 'M' or 'm': return true;
            }
        }
        return false;
    }

    /// <summary><paramref name="text"/> begins with exactly this number: no digit of the same base follows.</summary>
    private static bool IsNumber(ReadOnlySpan<char> text, string number, bool hex = false)
        => text.StartsWith(number, StringComparison.OrdinalIgnoreCase)
           && (text.Length == number.Length || !(hex ? char.IsAsciiHexDigit(text[number.Length]) : char.IsAsciiDigit(text[number.Length])));
}
