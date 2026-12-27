using System.Text.RegularExpressions;
using PsBash.Core.Runtime.Ipc;
using static PsBash.Core.Runtime.Compaction.CompactionText;

namespace PsBash.Core.Runtime.Compaction;

/// <summary>
/// Runs a <see cref="FilterSpec"/>'s stages on the output's lines. Pure (no I/O). The order is fixed: strip/trim →
/// matchOutput (success only; ends the run) → replace → keep/skip → dedup → success/failure template. Whatever the
/// spec says, a failure keeps its error text and, past <c>keep</c>, its stderr.
/// </summary>
internal static class FilterStage
{
    // Per-rule regex evaluation is bounded so a pathological pattern in a (user-authored)
    // spec cannot hang the pipeline (qa-rubric Directive 12, ReDoS).
    private static readonly TimeSpan RegexBudget = TimeSpan.FromMilliseconds(100);

    public static List<Line> Run(FilterSpec spec, List<Line> lines, bool failed)
    {
        // strip/trim — cleanup before any pattern matching.
        if (spec.StripAnsi)
            lines = lines.Select(l => l with { Text = StripAnsi(l.Text) }).ToList();
        if (spec.TrimLines)
            lines = lines.Select(l => l with { Text = l.Text.Trim() }).ToList();

        if (!failed && spec.MatchOutput.Count > 0)
        {
            var whole = string.Join("\n", lines.Select(l => l.Text));
            foreach (var rule in spec.MatchOutput)
                if (whole.Contains(rule.Contains, StringComparison.OrdinalIgnoreCase))
                    return TextLines(rule.Emit);
        }

        bool Wanted(Line l) => failed && OutputCompactor.IsErrorText(l.Text);

        // replace — per-line regex, in order. A timed-out/invalid pattern leaves the line untouched.
        if (spec.Replace.Count > 0)
        {
            lines = lines.Select(l =>
            {
                if (Wanted(l)) return l;
                var text = l.Text;
                foreach (var rule in spec.Replace)
                {
                    try { text = Regex.Replace(text, rule.Pattern, rule.With, RegexOptions.None, RegexBudget); }
                    catch (RegexMatchTimeoutException) { /* keep current text */ }
                    catch (ArgumentException) { /* invalid pattern — skip rule */ }
                }
                return l with { Text = text };
            }).ToList();
        }

        if (spec.Keep.Count > 0)
            lines = lines.Where(l => Wanted(l) || failed && l.Stream == StreamTag.Stderr || AnyMatch(spec.Keep, l.Text, unknown: true)).ToList();
        if (spec.Skip.Count > 0)
            lines = lines.Where(l => Wanted(l) || !AnyMatch(spec.Skip, l.Text, unknown: false)).ToList();
        if (spec.Dedup)
            lines = CollapseRuns(lines);

        const string body = "{{body}}";
        var template = failed ? spec.OnFailure : spec.OnSuccess;
        if (template is null || template == body) return lines;
        // {{body}} is replaced once, by lines: text in the output that looks like a placeholder is never expanded.
        int at = template.IndexOf(body, StringComparison.Ordinal);
        if (at < 0) return failed ? [.. TextLines(template), .. lines] : TextLines(template);
        return [.. TextLines(template[..at]), .. lines, .. TextLines(template[(at + body.Length)..])];
    }

    private static List<Line> TextLines(string text)
    {
        text = text.Trim('\r', '\n');
        return text.Length == 0 ? [] : text.Split('\n').Select(t => new Line(StreamTag.Stdout, t.TrimEnd('\r'))).ToList();
    }

    /// <param name="patterns">The filter's patterns.</param>
    /// <param name="text">The line.</param>
    /// <param name="unknown">The answer where no pattern matches and one is invalid or ran out of time: the one that keeps the line.</param>
    private static bool AnyMatch(IReadOnlyList<string> patterns, string text, bool unknown)
    {
        bool failed = false;
        foreach (var pattern in patterns)
        {
            try { if (Regex.IsMatch(text, pattern, RegexOptions.None, RegexBudget)) return true; }
            catch (RegexMatchTimeoutException) { failed = true; }
            catch (ArgumentException) { failed = true; }
        }
        return failed && unknown;
    }
}
