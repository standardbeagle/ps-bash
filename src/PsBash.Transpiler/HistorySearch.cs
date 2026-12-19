namespace PsBash.Core;

/// <summary>
/// The two incremental history searches a line editor offers, as pure functions over a command list (oldest first, the
/// last element the most recent command) — the same list <see cref="HistoryExpander"/> expands against and the
/// <c>history</c> builtin lists (<see cref="BashHistoryList"/>). One implementation, so every host that edits a bash line
/// (the interactive host's line editor, an embedding terminal's command bar) finds the same entry for the same keys.
///
/// <list type="bullet">
///   <item><see cref="Prefix"/> — Up/Down with text typed: the nearest entry starting with that text (readline's
///   <c>history-search-backward</c>/<c>-forward</c>, PSReadLine's <c>HistorySearchBackward</c>).</item>
///   <item><see cref="Reverse"/> — Ctrl+R: the nearest older entry containing the query (readline's
///   <c>reverse-search-history</c>); pressing Ctrl+R again asks again from the match's index.</item>
/// </list>
///
/// Both skip an entry equal to the one already shown, so repeated presses move to a different command rather than the
/// same text from an older position. Matching is smart-case: case-sensitive (ordinal) when the query has an upper-case
/// letter, case-insensitive otherwise.
/// </summary>
public static class HistorySearch
{
    /// <summary>
    /// The nearest entry from <paramref name="from"/> (exclusive) in <paramref name="direction"/> that starts with
    /// <paramref name="prefix"/> and differs from <paramref name="shown"/>. <paramref name="from"/> is an index into
    /// <paramref name="history"/>; <c>history.Count</c> is the blank line past the newest entry, the usual start of a
    /// backward search. Null when there is none: the caller keeps what it shows (backward) or goes back to the typed
    /// prefix (forward).
    /// </summary>
    public static HistoryMatch? Prefix(IReadOnlyList<string> history, string prefix, int from,
        HistoryDirection direction, string? shown = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        prefix ??= "";
        var comparison = ComparisonFor(prefix);
        if (direction == HistoryDirection.Backward)
        {
            for (var i = Math.Min(from, history.Count) - 1; i >= 0; i--)
            {
                var entry = history[i];
                if (entry.StartsWith(prefix, comparison) && !string.Equals(entry, shown, StringComparison.Ordinal))
                    return new HistoryMatch(i, entry, 0);
            }
        }
        else
        {
            for (var i = Math.Max(from, -1) + 1; i < history.Count; i++)
            {
                var entry = history[i];
                if (entry.StartsWith(prefix, comparison) && !string.Equals(entry, shown, StringComparison.Ordinal))
                    return new HistoryMatch(i, entry, 0);
            }
        }
        return null;
    }

    /// <summary>
    /// The newest entry older than <paramref name="before"/> (an index; <c>history.Count</c> to search from the newest)
    /// that contains <paramref name="query"/> and differs from <paramref name="shown"/>. An empty query matches nothing:
    /// readline shows the prompt and waits for text. <see cref="HistoryMatch.MatchStart"/> is where the query begins in
    /// the command, for highlighting.
    /// </summary>
    public static HistoryMatch? Reverse(IReadOnlyList<string> history, string query, int before, string? shown = null)
    {
        ArgumentNullException.ThrowIfNull(history);
        if (string.IsNullOrEmpty(query)) return null;
        var comparison = ComparisonFor(query);
        for (var i = Math.Min(before, history.Count) - 1; i >= 0; i--)
        {
            var entry = history[i];
            var at = entry.IndexOf(query, comparison);
            if (at >= 0 && !string.Equals(entry, shown, StringComparison.Ordinal))
                return new HistoryMatch(i, entry, at);
        }
        return null;
    }

    /// <summary>Smart case: an upper-case letter in the query asks for an exact-case match.</summary>
    private static StringComparison ComparisonFor(string query)
    {
        foreach (var c in query)
            if (char.IsUpper(c)) return StringComparison.Ordinal;
        return StringComparison.OrdinalIgnoreCase;
    }
}

/// <summary>Which way a <see cref="HistorySearch.Prefix"/> search moves: toward older entries or newer ones.</summary>
public enum HistoryDirection
{
    /// <summary>Toward older entries (Up).</summary>
    Backward,
    /// <summary>Toward newer entries (Down).</summary>
    Forward,
}

/// <summary>One entry a <see cref="HistorySearch"/> found: its index in the list, the command, and where the query
/// begins in it (0 for a prefix match).</summary>
public sealed record HistoryMatch(int Index, string Command, int MatchStart);

/// <summary>
/// The session history list the <c>history</c> builtin, <c>fc</c> and <c>history -p</c> read and write: a
/// <see cref="List{T}"/> of <see cref="string"/> (oldest first) held in this global PowerShell variable. A host that
/// keeps its own history (an embedding terminal recording what its user typed) puts its list here, so the builtin lists
/// that same history and <see cref="HistoryExpander"/> / <see cref="HistorySearch"/> agree with it. The builtin creates
/// an empty list when none is set.
/// </summary>
public static class BashHistoryList
{
    /// <summary>The global variable's name (no scope prefix).</summary>
    public const string VariableName = "__BashHistoryList";
}
