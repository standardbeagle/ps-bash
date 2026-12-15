namespace PsBash.Core;

/// <summary>
/// THE CRLF rule of the LINE readers (spec <c>intentional-differences.md</c> §CRLF line endings): a CR right before a
/// line's LF is part of the line ending, not of the line. Windows text (an editor's file, a native program's output, a
/// <c>&lt; file</c> redirect) then reads as its LF copy does in bash, so <c>grep 'x$' &lt; f</c>, <c>while read -r l</c>,
/// <c>mapfile -t</c>, <c>sed 's/$/!/'</c> and <c>cut -f2</c> agree with what the user sees. Byte tools (<c>cat</c>,
/// <c>tr</c>, <c>od</c>, <c>wc -c</c>, checksums) and a native program's stdin keep the CR. A lone CR, and a CR that ends
/// an unterminated last line (<c>printf 'x\r'</c>), are data. The same on every platform, as for a file operand.
/// </summary>
public static class CrLf
{
    /// <summary><paramref name="text"/> (a byte stream's text) with the CR of every CRLF removed.</summary>
    public static string ToLf(string text) => text.Contains('\r') ? text.Replace("\r\n", "\n") : text;

    /// <summary>A TERMINATED line's text (its LF already removed) without the CR of a CRLF ending.</summary>
    public static string TrimLineEnd(string line) => line.Length > 0 && line[^1] == '\r' ? line[..^1] : line;

    /// <summary>
    /// <paramref name="lines"/> (a split stream; the last one unterminated when <paramref name="lastUnterminated"/>) with
    /// <see cref="TrimLineEnd"/> applied to every terminated line, in place.
    /// </summary>
    public static string[] TrimLineEnds(string[] lines, bool lastUnterminated)
    {
        int n = lastUnterminated ? lines.Length - 1 : lines.Length;
        for (int i = 0; i < n; i++)
            if (lines[i].Length > 0 && lines[i][^1] == '\r') lines[i] = lines[i][..^1];
        return lines;
    }
}
