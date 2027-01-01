using System.Text.RegularExpressions;

namespace PsBash.Cmdlets;

/// <summary>A finished run of adjacent equal lines: the first of them, and how many there were.</summary>
internal readonly record struct UniqRun(string FirstLine, int Count);

/// <summary>
/// What <c>uniq</c> does with its lines, for the cmdlet and for the fused lane (<see cref="UniqStage"/>)
/// alike: which lines are equal (<c>-f -s -w -i</c>), where a run ends, which runs are printed (<c>-d -u</c>) and as
/// what (<c>-c</c>). It holds the current run only, never the input.
/// </summary>
internal sealed class UniqRuns
{
    private readonly bool _count, _repeated, _unique;
    private readonly int _skipFields, _skipChars, _checkChars;
    private readonly StringComparison _comparison;

    private string? _firstLine;   // null = no line seen yet
    private string _key = "";
    private int _lineCount;

    public UniqRuns(InvokeBashUniqCommand.UniqArgs plan)
    {
        _count = plan.Count;
        _repeated = plan.Repeated;
        _unique = plan.Unique;
        _skipFields = plan.SkipFields;
        _skipChars = plan.SkipChars;
        _checkChars = plan.CheckChars;
        _comparison = plan.IgnoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    }

    /// <summary>
    /// Takes the next line. True when it starts a new run; <paramref name="ended"/> is then the run it ended (null at
    /// the first line). False when it belongs to the current run.
    /// </summary>
    public bool StartsRun(string line, out UniqRun? ended)
    {
        string key = Key(line);
        if (_firstLine is not null && string.Equals(key, _key, _comparison))
        {
            _lineCount++;
            ended = null;
            return false;
        }

        ended = Current;
        _firstLine = line;
        _key = key;
        _lineCount = 1;
        return true;
    }

    /// <summary>The run being collected: the last one, at the end of the input. Null when there was no line.</summary>
    public UniqRun? Current => _firstLine is null ? null : new UniqRun(_firstLine, _lineCount);

    /// <summary>Is this run printed (<c>-d</c>: only repeated lines, <c>-u</c>: only lines that are not repeated)?</summary>
    public bool IsPrinted(UniqRun run) => !(_repeated && run.Count < 2) && !(_unique && run.Count > 1);

    /// <summary>The text printed for a run: its first line, after the count in GNU's width under <c>-c</c>.</summary>
    public string Text(UniqRun run) => _count ? string.Format("{0,7} {1}", run.Count, run.FirstLine) : run.FirstLine;

    /// <summary>The part of a line that is compared.</summary>
    private string Key(string line)
    {
        string key = line;

        if (_skipFields > 0)
            key = CountWhitespaceFields(line) > _skipFields ? SkipFields(line) : "";

        if (_skipChars > 0)
            key = key.Length > _skipChars ? key.Substring(_skipChars) : "";

        // -w N compares at most N chars; N = 0 compares NOTHING (GNU), -1 = unlimited.
        if (_checkChars >= 0 && key.Length > _checkChars)
            key = key.Substring(0, _checkChars);

        return key;
    }

    private static readonly Regex s_wsRun = new(@"\s+", RegexOptions.Compiled);

    private static int CountWhitespaceFields(string s)
    {
        // Same shape as PowerShell's `$s -split '\s+'` (unbounded). `Regex.Split`
        // yields (whitespace-run count + 1) pieces because `\s+` never matches
        // empty; count the runs allocation-free with the same `\s+` semantics
        // instead of materializing — and discarding — the split array per line.
        int runs = 0;
        foreach (var _ in s_wsRun.EnumerateMatches(s)) runs++;
        return runs + 1;
    }

    private string SkipFields(string line)
    {
        // Reproduce `$line -split '\s+', (N+1)` then `parts[N]` selection
        // by walking N fields. A leading whitespace run counts as an empty
        // first field.
        int idx = 0;
        int len = line.Length;
        for (int n = 0; n < _skipFields; n++)
        {
            while (idx < len && !char.IsWhiteSpace(line[idx])) idx++;
            while (idx < len && char.IsWhiteSpace(line[idx])) idx++;
        }
        if (idx >= len) return "";
        return line.Substring(idx);
    }
}
