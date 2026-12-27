using System.Text.RegularExpressions;
using static PsBash.Core.Runtime.Compaction.CompactionText;

namespace PsBash.Core.Runtime.Compaction;

/// <summary>
/// The reductions that need no knowledge of the command. A command that succeeded keeps every line, because the text
/// is what was asked for; a long failure is cut to its beginning, its end and its error text.
/// </summary>
internal static class OutputCompactor
{
    /// <summary>Lines around an error line that are kept with it: what it points at, a diff, the stack.</summary>
    private const int LinesBefore = 2, LinesAfter = 6;

    // What tells why a command failed, across common tools. A false hit costs a line; a miss can cost the reason.
    private static readonly Regex ErrorPattern = new(
        @"(?i:\b(errors?|fail(ed|ure|ures|ing)?|exception|panic(ked)?|traceback|fatal|denied|refused|rejected|warnings?|timed? ?out|assert\w*|expected|received|actual|undefined|unresolved|missing|invalid|cannot|can't|could not|unable|not found|no such|not (allowed|permitted|supported)|aborted|killed)\b)"
        + @"|npm ERR!|\w(Error|Exception)\b|^\s*at\s|^E\s|:\d+(:\d+)?\b|\bline \d+|\b[A-Z]{2,4}\d{3,5}\b|[✕✗✖×]"
        + @"|\d+ (passed|skipped)",
        RegexOptions.Compiled);

    /// <summary>True for a line that may say why a command failed: never left out of a failure's output.</summary>
    internal static bool IsErrorText(string line) => ErrorPattern.IsMatch(line);

    /// <summary>
    /// A failure's lines, at most about <paramref name="maxLines"/> beside its error text: the first quarter, the last
    /// half, and each error line with its surroundings, in their order. Each gap says how many lines it left out.
    /// </summary>
    internal static List<Line> CutFailure(List<Line> lines, int maxLines)
    {
        if (lines.Count <= maxLines) return lines;

        var keep = new bool[lines.Count];
        void Keep(int from, int to)
        {
            for (int i = Math.Max(0, from); i < Math.Min(lines.Count, to); i++) keep[i] = true;
        }
        Keep(0, maxLines / 4);
        Keep(lines.Count - maxLines / 2, lines.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < lines.Count; i++)
            if (IsErrorText(lines[i].Text) && seen.Add(lines[i].Text)) Keep(i - LinesBefore, i + LinesAfter + 1);

        var result = new List<Line>();
        for (int i = 0; i < lines.Count;)
        {
            int start = i;
            while (i < lines.Count && !keep[i]) i++;
            if (i - start == 1) result.Add(lines[start]);
            else if (i > start) result.Add(new Line(lines[start].Stream, $"[{i - start} lines left out]"));
            if (i < lines.Count) result.Add(lines[i++]);
        }
        return result;
    }
}
