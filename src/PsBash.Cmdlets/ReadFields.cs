using System.Text;

namespace PsBash.Cmdlets;

/// <summary>
/// How <c>read</c> turns a line into fields: bash's rules (read.def), the ONE splitter of the <c>read</c> builtin and of
/// a <c>while read</c> loop. <c>$IFS</c>'s space, tab and newline fold and are trimmed; any other <c>$IFS</c> character ends
/// a field by itself. The last variable takes the rest of the line with its separators, except that a single separator
/// after one last field is dropped (<c>IFS=: read a b</c> on <c>1:2:</c> is <c>1</c>, <c>2</c>; on <c>1:2:3:</c> it is
/// <c>1</c>, <c>2:3:</c>).
/// <para>
/// Without <c>-r</c> a backslash takes the special meaning from the next character: it is no separator and is not
/// trimmed (<c>a\ b</c> is one field). <see cref="Escape"/> removes the backslashes and writes each such character in a
/// form no <c>$IFS</c> holds, so the splitter needs no second set of rules; the fields are turned back as they are cut.
/// </para>
/// </summary>
public static class ReadFields
{
    // Sixteen Unicode noncharacters, never part of valid text: a protected character is written as its four hex digits.
    private const char Digit0 = '\uFDD0';
    private const char DigitF = '\uFDDF';

    /// <summary>bash's <c>read</c> skips NUL bytes (<c>printf 'a\0b\n' | read x</c> is <c>ab</c>); kept, one ended the value there.</summary>
    internal static string WithoutNul(string text) => text.Contains('\0') ? text.Replace("\0", "") : text;

    /// <summary>A line read without <c>-r</c> (its continuation lines joined): the backslashes gone, what they quoted protected.</summary>
    public static string Escape(string line)
    {
        if (line.IndexOf('\\') < 0 && line.AsSpan().IndexOfAnyInRange(Digit0, DigitF) < 0) return line;
        var sb = new StringBuilder(line.Length + 8);
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '\\')
            {
                if (++i < line.Length) Protect(sb, line[i]);
            }
            else if (c is >= Digit0 and <= DigitF) Protect(sb, c);
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private static void Protect(StringBuilder sb, char c)
    {
        for (int shift = 12; shift >= 0; shift -= 4) sb.Append((char)(Digit0 + ((c >> shift) & 0xF)));
    }

    /// <summary>The text of a field cut from an <see cref="Escape"/>d line.</summary>
    public static string Unescape(string field)
    {
        int at = field.AsSpan().IndexOfAnyInRange(Digit0, DigitF);
        if (at < 0) return field;
        var sb = new StringBuilder(field.Length);
        for (int i = 0; i < field.Length; i++)
        {
            if (field[i] is < Digit0 or > DigitF) { sb.Append(field[i]); continue; }
            int c = 0;
            for (int k = 0; k < 4; k++) c = (c << 4) | (field[i + k] - Digit0);
            sb.Append((char)c);
            i += 3;
        }
        return sb.ToString();
    }

    /// <summary>The value of <c>read VAR</c>, with the shell's own <c>$IFS</c>.</summary>
    public static string One(string line, bool escaped) => One(line, escaped, ShellIfs());

    /// <summary>The value of <c>read VAR</c>: the line as the only, and so last, field.</summary>
    /// <param name="line">The line read (<see cref="Escape"/>d when <paramref name="escaped"/>).</param>
    /// <param name="escaped">Read without <c>-r</c>.</param>
    /// <param name="ifs">The separators.</param>
    public static string One(string line, bool escaped, string ifs) => Split(line, 1, escaped, ifs)[0];

    /// <summary>The values of <c>read a b c</c>, with the shell's own <c>$IFS</c>.</summary>
    public static string[] Split(string line, int count, bool escaped) => Split(line, count, escaped, ShellIfs());

    /// <summary>The values of <c>read</c>'s <paramref name="count"/> variables; "" for each one past the last field.</summary>
    public static string[] Split(string line, int count, bool escaped, string ifs)
    {
        var values = new string[count];
        int pos = SkipBlanks(line, 0, ifs);
        for (int i = 0; i < count; i++)
        {
            int end = FieldEnd(line, pos, ifs);
            int next = SkipSeparator(line, end, ifs);
            // The last variable: the rest of the line, unless that is one field and the separator that ends it.
            if (i == count - 1 && next < line.Length)
            {
                end = line.Length;
                while (end > pos)
                {
                    if (IsBlank(line[end - 1], ifs)) end--;
                    // bash trims this rest of the line without regard to quoting: `read a b` on `x y\ ` gives b = y.
                    else if (escaped && end - pos >= 4 && line[end - 1] is >= Digit0 and <= DigitF
                        && IsBlank(Unescape(line.Substring(end - 4, 4))[0], ifs)) end -= 4;
                    else break;
                }
            }
            string value = line.Substring(pos, end - pos);
            values[i] = escaped ? Unescape(value) : value;
            pos = next;
        }
        return values;
    }

    /// <summary>The elements of <c>read -a</c>: every field of the line.</summary>
    public static string[] All(string line, bool escaped)
    {
        string ifs = ShellIfs();
        var fields = new List<string>();
        for (int pos = SkipBlanks(line, 0, ifs); pos < line.Length;)
        {
            int end = FieldEnd(line, pos, ifs);
            string value = line.Substring(pos, end - pos);
            fields.Add(escaped ? Unescape(value) : value);
            pos = SkipSeparator(line, end, ifs);
        }
        return fields.ToArray();
    }

    private static string ShellIfs() => BashVariableStore.Get("IFS") ?? " \t\n";

    /// <summary>One of <c>$IFS</c>'s folding characters.</summary>
    private static bool IsBlank(char c, string ifs) => c is ' ' or '\t' or '\n' && ifs.Contains(c);

    private static int SkipBlanks(string line, int pos, string ifs)
    {
        while (pos < line.Length && IsBlank(line[pos], ifs)) pos++;
        return pos;
    }

    private static int FieldEnd(string line, int pos, string ifs)
    {
        while (pos < line.Length && !ifs.Contains(line[pos])) pos++;
        return pos;
    }

    /// <summary>Past one separator: blanks, at most one other <c>$IFS</c> character, blanks.</summary>
    private static int SkipSeparator(string line, int pos, string ifs)
    {
        pos = SkipBlanks(line, pos, ifs);
        if (pos < line.Length && ifs.Contains(line[pos])) pos = SkipBlanks(line, pos + 1, ifs);
        return pos;
    }

    /// <summary>A line whose newline is quoted by the backslash before it goes on in the next line (an even run is quoted backslashes).</summary>
    internal static bool Continues(ReadOnlySpan<char> line)
    {
        int n = 0;
        while (n < line.Length && line[line.Length - 1 - n] == '\\') n++;
        return (n & 1) == 1;
    }
}

/// <summary>
/// The lines of a <c>while read</c> loop that iterates its input's records (<see cref="BashRuntime.ReadLoopLines"/>). An
/// unterminated record is joined with the next one, and without <c>-r</c> so is a line that ends in a backslash (each line
/// is then <see cref="ReadFields.Escape"/>d). What no newline ends stays in <see cref="Rest"/>: <c>read</c> fails on it,
/// so the loop body never sees it, but the variables hold it after the loop.
/// </summary>
/// <param name="raw"><c>read -r</c>: a backslash is an ordinary character.</param>
public sealed class ReadLoopJoiner(bool raw)
{
    private string _held = "";

    /// <summary>What the <c>read</c> that ends the loop assigns once the input is used up: the unterminated last line, or "".</summary>
    public string Rest => raw ? _held : ReadFields.Escape(_held);

    /// <summary>The whole lines <paramref name="record"/> completes.</summary>
    public IReadOnlyList<string> Lines(System.Management.Automation.PSObject? record)
    {
        var parts = BashRuntime.ReadLoopLines(record, out bool unterminated);
        if (raw && !unterminated && _held.Length == 0) return parts;
        var whole = new List<string>(parts.Length);
        for (int i = 0; i < parts.Length; i++)
        {
            string line = _held + parts[i];
            if (unterminated && i == parts.Length - 1) { _held = line; break; }
            if (!raw && ReadFields.Continues(line)) { _held = line[..^1]; continue; }
            _held = "";
            whole.Add(raw ? line : ReadFields.Escape(line));
        }
        return whole;
    }
}
