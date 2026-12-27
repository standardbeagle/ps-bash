using System.Text;
using System.Text.RegularExpressions;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using PsBash.Core.Runtime.Compaction;
using PsBash.Core.Runtime.Ipc;

namespace PsBash.CorpusReplay;

/// <summary>
/// Layer 2: what compact output would have made of the recorded output. A loss is a path, line number, identifier or
/// error text that compacting removed, that the agent had from nowhere else, and that a later call of the session uses.
/// </summary>
internal static class CompactLayer
{
    // A failure's text is written to a file and named in the digest; the line it adds is about this long.
    private const string TeeLine = "[full output: /home/user/.cache/ps-bash/tee/20260101-000000-000-00000000.log]\n";

    private static readonly Regex Tokens = new(
        @"(?<path>[\w.~@+-]*(?:/[\w.@+-]+)+(?::\d+)?|\b[\w-]+\.[a-z]{1,5}(?::\d+)?\b)|(?<name>\b[A-Za-z_][A-Za-z0-9_]{5,}\b)|(?<hash>\b[0-9a-f]{7,40}\b)|(?<line>(?<=^\s*|:)\d{3,6}(?=[:\t-]))",
        RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex Numbers = new(@"\b\d{3,6}\b", RegexOptions.Compiled);
    private static readonly Regex ErrorText = new(
        @"(?i)\b(error|errors|failed|failure|exception|panic|traceback|fatal|denied|not found|no such file|cannot|unable to|refused)\b",
        RegexOptions.Compiled);

    private sealed class Tally
    {
        public int Calls, Bigger, WithLoss, ErrorDropped;
        public long Before, After, WeightedBefore, WeightedAfter;
        public readonly Dictionary<string, int> Losses = [];
    }

    private sealed record Shown(string Id, string Model, string Kind, string Route, int Turn, long Before, long After);

    public static void Run(string events, string output)
    {
        var filters = FilterLibrary.Load(null, null);
        var tallies = new Dictionary<(string Model, string Group), Tally>();
        var losses = new List<string>();
        var skipped = new Dictionary<string, int>();
        foreach (var session in Sessions(Event.Read(events))) Session(session, filters, tallies, losses, skipped);

        var report = new StringBuilder();
        foreach (var model in tallies.GroupBy(t => t.Key.Model).OrderByDescending(g => g.Key))
        {
            report.AppendLine($"## {model.Key}  (not judged, output unknown or cut: {skipped.GetValueOrDefault(model.Key)})");
            report.AppendLine("   calls  chars before  saved%  saved% x stay  longer  lost-used  error-dropped  group; kinds of loss");
            foreach (var (key, t) in model.OrderByDescending(t => t.Value.Before).Take(90))
                report.AppendLine($"{t.Calls,8}  {t.Before,12}  {Share(t.Before, t.After),5:F1}%  {Share(t.WeightedBefore, t.WeightedAfter),12:F1}%  {t.Bigger,6}  {t.WithLoss,9}  {t.ErrorDropped,13}  {key.Group}; {string.Join(", ", t.Losses.Select(l => $"{l.Key} {l.Value}"))}");
        }
        File.WriteAllText(Path.Combine(output, "compact.txt"), report.ToString());
        File.WriteAllLines(Path.Combine(output, "compact-losses.tsv"), losses);
    }

    private static double Share(long before, long after) => before == 0 ? 0 : 100.0 * (before - after) / before;

    private static IEnumerable<List<Event>> Sessions(IEnumerable<Event> events)
    {
        List<Event> current = [];
        foreach (var e in events)
        {
            if (current.Count > 0 && current[0].Session != e.Session) { yield return current; current = []; }
            current.Add(e);
        }
        if (current.Count > 0) yield return current;
    }

    private static void Session(List<Event> session, IReadOnlyList<FilterSpec> filters,
        Dictionary<(string, string), Tally> tallies, List<string> losses, Dictionary<string, int> skipped)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);           // what the agent has under compact output
        var gone = new Dictionary<string, (Shown Call, string Kind)>(StringComparer.Ordinal);
        var calls = new Dictionary<string, Event>();
        var shown = new List<Shown>();
        var lossy = new HashSet<string>();

        IEnumerable<Tally> TalliesOf(Shown s)
        {
            foreach (var group in new[] { "all", "by " + s.Route, s.Kind })
            {
                if (!tallies.TryGetValue((s.Model, group), out var t)) tallies[(s.Model, group)] = t = new Tally();
                yield return t;
            }
        }
        void Know(string text)
        {
            foreach (Match m in Tokens.Matches(text)) { known.Add(m.Value); gone.Remove(m.Value); }
        }
        void Use(string text)
        {
            foreach (var token in Tokens.Matches(text).Concat(Numbers.Matches(text)).Select(m => m.Value).Distinct())
            {
                if (gone.Remove(token, out var lost))
                {
                    var first = lossy.Add(lost.Call.Id);
                    foreach (var t in TalliesOf(lost.Call))
                    {
                        if (first) t.WithLoss++;
                        t.Losses[lost.Kind] = t.Losses.GetValueOrDefault(lost.Kind) + 1;
                    }
                    losses.Add($"{lost.Call.Id}\t{lost.Call.Model}\t{lost.Call.Route}\t{lost.Call.Kind}\t{lost.Kind}\t{token}");
                }
                known.Add(token);
            }
        }
        void Settle(int turn)
        {
            foreach (var s in shown)
                foreach (var t in TalliesOf(s))
                {
                    t.WeightedBefore += s.Before * Math.Max(1, turn - s.Turn);
                    t.WeightedAfter += s.After * Math.Max(1, turn - s.Turn);
                }
            shown.Clear();
        }

        foreach (var e in session)
        {
            switch (e.Kind)
            {
                case "call": Use(e.Text); calls[e.Id] = e; break;
                case "use": Use(e.Text); break;
                case "see": Know(e.Text); break;
                case "compact" or "end": Settle(e.Turn); break;
                case "out" when calls.Remove(e.Id, out var call):
                    if (e.Cut) { skipped[call.Model] = skipped.GetValueOrDefault(call.Model) + 1; Know(e.Text); break; }
                    var (compacted, route, kind) = Compact(call.Text, e, filters);
                    var record = new Shown(e.Id, call.Model, kind, route, e.Turn, e.Text.Length, compacted.Length);
                    shown.Add(record);
                    var dropsError = e.Code != 0 && DropsErrorText(e.Text, compacted);
                    foreach (var t in TalliesOf(record))
                    {
                        t.Calls++; t.Before += record.Before; t.After += record.After;
                        if (record.After > record.Before) t.Bigger++;
                        if (dropsError) t.ErrorDropped++;
                    }
                    if (dropsError) losses.Add($"{e.Id}\t{call.Model}\t{route}\t{kind}\terror text of a failure\t");
                    Know(compacted);
                    foreach (Match m in Tokens.Matches(e.Text))
                        if (!known.Contains(m.Value))
                            gone.TryAdd(m.Value, (record, m.Groups["path"].Success ? "path" : m.Groups["name"].Success ? "name" : m.Groups["hash"].Success ? "hash" : "line number"));
                    break;
            }
        }
        foreach (var call in calls.Values) skipped[call.Model] = skipped.GetValueOrDefault(call.Model) + 1;
    }

    private static bool DropsErrorText(string text, string compacted) =>
        text.Split('\n').Any(l => l.Trim().Length > 0 && ErrorText.IsMatch(l) && !compacted.Contains(l.TrimEnd('\r').Trim()));

    /// <summary>The digest exactly as the launcher makes it: same route, filters and fallback.</summary>
    private static (string Text, string Route, string Kind) Compact(string command, Event result, IReadOnlyList<FilterSpec> filters)
    {
        string? route = null;
        var kind = "(not read)";
        try
        {
            var parsed = BashParser.Parse(command);
            kind = Syntax.KindOf(parsed);
            if (parsed is Command.AndOrList chain && CompactCommandChain.TryClassify(chain, out var c)) route = c!.RouteKey;
        }
        catch (ParseException) { }
        var text = FilterEngine.Apply(command, result.Code, false, [new OutputFrame(StreamTag.Stdout, result.Text)],
            filters, fallback: GenericFallback.ErrorExtract, routeKey: route);
        if (result.Code != 0) text += TeeLine;
        var by = route ?? (FilterEngine.Apply(command, result.Code, false, [new OutputFrame(StreamTag.Stdout, result.Text)],
            fallback: GenericFallback.ErrorExtract) + (result.Code != 0 ? TeeLine : "") == text ? "plain digest" : "filter");
        return (text, by + (result.Code != 0 ? ", failed" : ""), kind);
    }
}
