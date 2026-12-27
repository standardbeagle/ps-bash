using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;

namespace PsBash.Core.Runtime.Compaction;

/// <summary>What is left of a command's output.</summary>
/// <param name="Frames">The text to print, each piece for its own stream.</param>
/// <param name="FailureCut">Lines of a failure were left out, so the whole output is worth keeping in a file.</param>
public readonly record struct CompactedOutput(IReadOnlyList<OutputFrame> Frames, bool FailureCut)
{
    /// <summary>Both streams, in the order they were printed.</summary>
    public string Text => string.Concat(Frames.Select(f => f.Text));
}

/// <summary>
/// Compact output: what a command printed without the text that tells nothing. Three rules hold for every command: a
/// success loses only lines a filter knows as noise, a failure never loses its error text, and the result is never
/// longer than the output itself (then the output is passed on as it was). Pure: filters are passed in, no I/O here.
/// </summary>
public static class FilterEngine
{
    private const int DefaultMaxLines = 120;

    /// <summary>What the line that names the file with the whole output may take (a Windows profile path is long).</summary>
    private const int FullCopyNoteLength = 200;

    /// <summary>The line that names the file with the whole output, on a line of its own after <paramref name="frames"/>.</summary>
    internal static string FullCopyNote(IReadOnlyList<OutputFrame> frames, string path) =>
        (frames.Count > 0 && !frames[^1].Text.EndsWith('\n') ? "\n" : "") + $"[full output: {path}]\n";

    private static readonly IReadOnlyList<FilterSpec> RouteFilters =
    [
        new()
        {
            Name = "git/stage-commit-push",
            Match = new FilterMatch { Command = "git", RouteKey = CompactCommandChain.GitStageCommitPushRoute },
            // The commit's name and the server's answer (a link to open a pull request) stay.
            Skip =
            [
                "^ (create|delete) mode ", "^(Enumerating|Counting|Compressing|Writing) objects", "^Delta compression",
                "^Total \\d", "^remote: Resolving", "^(remote: )?\\s*$",
            ],
        }
    ];

    /// <param name="command">The command as typed; a filter is chosen by it.</param>
    /// <param name="exitCode">Its exit status.</param>
    /// <param name="timedOut">It was stopped for giving no output: a failure.</param>
    /// <param name="frames">What it printed.</param>
    /// <param name="filters">The filters to choose from (<see cref="FilterLibrary"/>).</param>
    /// <param name="maxLines">The lines a failure of a program with a filter may have before it is cut.</param>
    /// <param name="routeKey">A command shape the launcher recognized (<see cref="CompactCommandChain"/>).</param>
    public static CompactedOutput Apply(
        string command,
        int exitCode,
        bool timedOut,
        IReadOnlyList<OutputFrame> frames,
        IReadOnlyList<FilterSpec>? filters = null,
        int maxLines = DefaultMaxLines,
        string? routeKey = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(frames);
        // The command has run and this is all that is left of its output: a fault in a filter (a user's file may hold a
        // null where a text belongs) must not lose it.
        try { return Reduce(command, exitCode, timedOut, frames, filters ?? [], maxLines, routeKey); }
        catch (Exception) { return new CompactedOutput(frames, false); }
    }

    private static CompactedOutput Reduce(
        string command, int exitCode, bool timedOut, IReadOnlyList<OutputFrame> frames, IReadOnlyList<FilterSpec> filters,
        int maxLines, string? routeKey)
    {
        bool failed = exitCode != 0 || timedOut;
        var all = CompactionText.SplitFrames(frames);
        var lines = all;
        var spec = SelectRouteFilter(routeKey) ?? SelectFilter(command, filters);
        if (spec is not null) lines = FilterStage.Run(spec, lines, failed);
        bool cut = failed && all.Select(Bare).Except(lines.Select(Bare)).Any();
        lines = CompactionText.CollapseRuns(lines);
        // Only a program with a filter: `cat a b; grep x c` fails when x is not found, and its text is what was asked for.
        if (failed && spec is not null && lines.Count > maxLines)
        {
            lines = OutputCompactor.CutFailure(lines, maxLines);
            cut = true;
        }

        var result = lines.Select(l => new OutputFrame(l.Stream, l.Text + l.End)).ToList();
        return result.Sum(f => f.Text.Length) + (cut ? FullCopyNoteLength : 0) < frames.Sum(f => f.Text.Length)
            ? new CompactedOutput(result, cut)
            : new CompactedOutput(frames, false);
    }

    /// <summary>A line's text without colours and outer spaces: what taking those away does not change.</summary>
    private static string Bare(CompactionText.Line line) => CompactionText.StripAnsi(line.Text).Trim();

    private static FilterSpec? SelectRouteFilter(string? routeKey)
    {
        if (string.IsNullOrEmpty(routeKey)) return null;
        foreach (var filter in RouteFilters)
        {
            if (string.Equals(filter.Match.RouteKey, routeKey, StringComparison.Ordinal))
                return filter;
        }
        return null;
    }

    /// <summary>First filter whose <see cref="FilterMatch"/> matches the command, else null.</summary>
    internal static FilterSpec? SelectFilter(string command, IReadOnlyList<FilterSpec> filters)
    {
        if (filters.Count == 0 || CommandOf(command) is not [var name, .. var args]) return null;
        foreach (var filter in filters)
        {
            if (IsMatch(filter.Match, SplitCommand(name).Command, args)) return filter;
        }
        return null;
    }

    /// <summary>
    /// The words of the one program whose output this is, or null. A filter knows one program's noise, so
    /// <c>dotnet build &amp;&amp; cat log</c> or <c>git log | grep x</c> has none; a <c>cd DIR &amp;&amp;</c> before the program and
    /// <c>2&gt;&amp;1</c> after it change nothing. A word that is not plain text matches nothing.
    /// </summary>
    private static string[]? CommandOf(string command)
    {
        Command? parsed;
        try { parsed = BashParser.Parse(command); }
        catch (ParseException) { return null; }

        while (parsed is Command.AndOrList { Ops: ["&&", ..] } list && WordsOf(list.Commands[0]) is ["cd", ..])
            parsed = list.Commands.Length == 2 ? list.Commands[1]
                : list with { Commands = list.Commands.RemoveAt(0), Ops = list.Ops.RemoveAt(0) };
        if (WordsOf(parsed) is not { Count: > 0 } words) return null;
        // git's own options before the subcommand.
        while (words is ["git", "-C" or "-c", _, ..] or ["git", "--no-pager" or "-P", ..])
            words.RemoveRange(1, words[1] is "-C" or "-c" ? 2 : 1);
        return [.. words];
    }

    private static List<string>? WordsOf(Command? command) =>
        command is Command.Simple simple
            && simple.Redirects.All(r => r is { Op: ">&", Fd: 2, Target.Parts: [WordPart.Literal { Value: "1" }] })
            && simple.HereDocs.IsDefaultOrEmpty
            ? simple.Words.Select(w => w.Parts is [WordPart.Literal word] ? word.Value : "\0").ToList()
            : null;

    /// <summary>Return the launch-time argv override for the first matching filter.</summary>
    public static IReadOnlyList<string>? SelectOverride(
        string command, IReadOnlyList<FilterSpec>? filters)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (filters is null || filters.Count == 0) return null;
        return SelectFilter(command, filters)?.Override;
    }

    /// <summary>
    /// Return an override only when the user's argv is exactly the filter's match prefix.
    /// Extra options, revisions, and pathspecs carry user semantics and must never be discarded.
    /// </summary>
    public static IReadOnlyList<string>? SelectLaunchOverride(
        string command, IReadOnlyList<FilterSpec>? filters)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (filters is null || filters.Count == 0) return null;

        var spec = SelectFilter(command, filters);
        if (spec?.Override is not { Count: > 0 } argv) return null;
        var (_, commandArgv) = SplitCommand(command);
        return commandArgv.Count == spec.Match.Args.Count ? argv : null;
    }

    /// <summary>
    /// Split a command label into name + argv on whitespace. The command name is matched
    /// on its leaf (last path segment) so <c>/usr/bin/git</c> matches a <c>git</c> filter.
    /// </summary>
    internal static (string Command, IReadOnlyList<string> Argv) SplitCommand(string command)
    {
        var tokens = command.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return (string.Empty, []);

        var name = tokens[0];
        var slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0 && slash < name.Length - 1) name = name[(slash + 1)..];

        return (name, tokens[1..]);
    }

    internal static bool IsMatch(FilterMatch match, string command, IReadOnlyList<string> argv)
    {
        if (!string.Equals(match.Command, command, StringComparison.OrdinalIgnoreCase)) return false;
        for (var i = 0; i < match.Args.Count; i++)
        {
            if (i >= argv.Count || !string.Equals(match.Args[i], argv[i], StringComparison.Ordinal))
                return false;
        }
        return true;
    }
}
