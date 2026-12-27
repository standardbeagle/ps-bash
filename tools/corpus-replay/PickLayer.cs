using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;

namespace PsBash.CorpusReplay;

/// <summary>
/// Chooses the commands of layer 3 and rewrites them for the container: directories become the repository copy, files become
/// files of the same kind in it, files under a temp folder move to <see cref="CaseFolder"/>, and names searched for become
/// words that occur in the repository. The order is the order live.py runs them: each command that adds a part first, then others.
/// </summary>
internal static class PickLayer
{
    public const string Repository = "/repo";
    public const string CaseFolder = "/tmp/case/";
    private const int Extra = 3000;

    public static bool IsCaseFile(string path) => path.StartsWith(CaseFolder) && !path.Contains("..");

    public static void Run(string events, string output, string repository)
    {
        var rewriter = new Rewriter(repository);
        var refused = new Dictionary<(string Model, string Why), int>();
        var totals = new Dictionary<string, int>();
        var candidates = new List<(string Id, string Model, string Command, HashSet<string> Parts)>();
        foreach (var e in Event.Read(events).Where(e => e.Kind == "call"))
        {
            totals[e.Model] = totals.GetValueOrDefault(e.Model) + 1;
            string? why;
            try
            {
                if (BashParser.Parse(e.Text) is not { } parsed) continue;
                var command = rewriter.Rewrite(e.Text, parsed);
                var tree = BashParser.Parse(command)!;
                why = command.Length > 20000 ? "too long" : AllowList.Refusal(tree, command);
                if (why is null) candidates.Add((e.Id, e.Model, command, Syntax.Parts(tree)));
            }
            catch (ParseException) { why = "ps-bash does not read it"; }
            if (why is not null) refused[(e.Model, why)] = refused.GetValueOrDefault((e.Model, why)) + 1;
        }

        // Newest model first; within a model the commands that add a part, then a spread of the rest.
        var order = new[] { "opus-5-6", "sonnet-5-6", "fable-5-2" };
        int Rank(string model) => Array.FindIndex(order, model.Contains) is >= 0 and var i ? i : order.Length;
        var have = new HashSet<string>(StringComparer.Ordinal);
        List<(string Id, string Model, string Command, HashSet<string> Parts)> chosen = [], rest = [];
        foreach (var c in candidates.OrderBy(c => Rank(c.Model)))
        {
            var added = c.Parts.Count(have.Add);
            (added > 0 ? chosen : rest).Add(c);
        }
        var adding = chosen.Count;
        // not the older model's repeats: it is there for parts the others lack
        var newest = candidates.Count == 0 ? 0 : candidates.Min(c => Rank(c.Model));
        chosen.AddRange(rest.Where(c => Rank(c.Model) == newest).OrderBy(c => Hash(c.Id)).Take(Extra));

        using (var cases = new StreamWriter(Path.Combine(output, "cases.jsonl")))
            foreach (var c in chosen) cases.WriteLine(JsonSerializer.Serialize(new { id = c.Id, model = c.Model, cmd = c.Command }));

        var report = new StringBuilder();
        report.AppendLine($"parts: {have.Count}; cases: {chosen.Count}, of which {adding} add a part");
        foreach (var model in totals.OrderBy(t => Rank(t.Key)))
        {
            var may = candidates.Count(c => c.Model == model.Key);
            report.AppendLine($"## {model.Key}: {model.Value} calls, {may} may run ({100.0 * may / model.Value:F1}%), {chosen.Count(c => c.Model == model.Key)} chosen");
            foreach (var r in refused.Where(r => r.Key.Model == model.Key).OrderByDescending(r => r.Value).Take(40))
                report.AppendLine($"{r.Value,7}  {100.0 * r.Value / model.Value,5:F1}%  {r.Key.Why}");
        }
        File.WriteAllText(Path.Combine(output, "pick.txt"), report.ToString());
    }

    internal static uint Hash(string text)
    {
        var h = 2166136261u; // FNV-1a: string.GetHashCode differs from run to run
        foreach (var c in text) h = (h ^ c) * 16777619;
        return h;
    }

    /// <summary>What a path in a command stands for; <c>Any</c> goes by its extension.</summary>
    private enum Role { Any, Folder, File }

    private sealed class Rewriter
    {
        private static readonly HashSet<string> Readers =
            ["cat", "head", "tail", "sed", "awk", "gawk", "wc", "jq", "cut", "sort", "uniq", "nl", "tac", "od", "xxd", "strings", "cmp", "grep", "egrep", "fgrep"];
        private static readonly Regex PathLike = new(@"^(?:~|\.{1,2})?/?[\w.@+-]+(?:/[\w.@+-]+)*/?$", RegexOptions.Compiled);
        private static readonly Regex HasExtension = new(@"\.[a-z][a-z0-9]{0,6}$", RegexOptions.Compiled);
        private static readonly Regex Word = new(@"[A-Za-z_][A-Za-z0-9_]{3,}", RegexOptions.Compiled);
        private readonly HashSet<string> _files = [], _folders = ["."];
        private readonly Dictionary<string, List<string>> _byExtension = [];
        private readonly HashSet<string> _vocabulary = [];
        private readonly string[] _common;
        private readonly string[] _folderList;

        public Rewriter(string root)
        {
            var counts = new Dictionary<string, int>();
            foreach (var full in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                var path = Path.GetRelativePath(root, full);
                if (path.StartsWith(".git/")) continue;
                _files.Add(path);
                for (var dir = Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir)) _folders.Add(dir);
                var text = new FileInfo(full).Length < 400_000 ? File.ReadAllText(full) : "";
                if (text.Contains('\0')) continue;
                var extension = Path.GetExtension(path);
                if (text.Count(c => c == '\n') > (extension is ".json" or ".yml" ? 10 : 100))
                    (_byExtension.TryGetValue(extension, out var list) ? list : _byExtension[extension] = []).Add(path);
                foreach (var w in Word.Matches(text).Select(m => m.Value).Distinct()) counts[w] = counts.GetValueOrDefault(w) + 1;
            }
            _vocabulary = [.. counts.Keys];
            _common = [.. counts.Where(c => c.Key.Length > 4).OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Take(400).Select(c => c.Key)];
            _folderList = [.. _folders.Where(f => f.StartsWith("src/") && f.Count(c => c == '/') < 3).Order(StringComparer.Ordinal)];
            foreach (var list in _byExtension.Values) list.Sort(StringComparer.Ordinal);
        }

        public string Rewrite(string source, Command command)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var written = Syntax.Nodes(command).OfType<Redirect>().Where(r => r.Op.StartsWith('>')).Select(r => Syntax.StaticText(r.Target))
                .Concat(Syntax.Nodes(command).OfType<Command.Simple>().Where(s => Syntax.NameOf(s) == "tee").SelectMany(s => s.Words.Skip(1)).Select(Syntax.StaticText))
                .OfType<string>().Where(IsTemp).ToHashSet();
            foreach (var w in written) map[w] = CaseFolder + "f" + Hash(w) % 100000 + Path.GetExtension(w);
            foreach (var node in Syntax.Nodes(command))
            {
                switch (node)
                {
                    case Command.Simple s when !s.Words.IsDefaultOrEmpty: Operands(s, map); break;
                    case Command.ForIn f: foreach (var w in f.List) Operand(w, Role.Any, map); break;
                    case Assignment { Value: { } v } a: Operand(v, RoleOf(a.Name, source), map); break;
                    case EnvPair { Value: { } v }: Operand(v, Role.Folder, map); break;
                    case Redirect { Op: "<" } r: Operand(r.Target, Role.File, map); break;
                }
            }
            if (map.Count == 0) return source;
            // One pass over the text, longest first, so that a replacement is never replaced again.
            var pattern = string.Join('|', map.Keys.OrderByDescending(k => k.Length).Select(k => $@"(?<![\w./~-]){Regex.Escape(k)}(?![\w-]|\.\w)"));
            return Regex.Replace(source, pattern, m => map[m.Value]);
        }

        private void Operands(Command.Simple s, Dictionary<string, string> map)
        {
            var name = Syntax.NameOf(s);
            var words = s.Words.Skip(1).ToList();
            if (name is "cd" or "pushd") { foreach (var w in words) Operand(w, Role.Folder, map); return; }
            if (name is "echo" or "printf" or "read" or "set" or "test" or "tr" or "seq") { if (name != "test") return; }
            if (name is "git")
            {
                for (var i = 0; i < words.Count; i++)
                    Operand(words[i], i > 0 && Syntax.StaticText(words[i - 1]) == "-C" ? Role.Folder : Role.Any, map);
                return;
            }
            // the first operand of a searching program is its pattern, not a file
            var script = name is "grep" or "egrep" or "fgrep" or "rg" or "sed" or "awk" or "gawk" or "jq";
            var tree = words.Any(w => Syntax.StaticText(w) is { } o && (o is "--recursive" || Regex.IsMatch(o, "^-[a-zA-Z]*[rR]")));
            var role = name is not null && Readers.Contains(name) && !(tree && name.EndsWith("grep")) ? Role.File : Role.Any;
            foreach (var w in words)
            {
                var text = Syntax.StaticText(w);
                if (text is ['-', _, ..]) continue;
                if (script)
                {
                    script = false;
                    if (text is not null && name is not "jq") Pattern(text, map);
                    continue;
                }
                Operand(w, role, map);
            }
        }

        /// <summary>A variable's path is a folder when the command goes into it or names something under it, else a file.</summary>
        private static Role RoleOf(string name, string source) =>
            Regex.IsMatch(source, $@"\$\{{?{Regex.Escape(name)}\}}?""?/|(?<!\S)(?:cd|ls|find|pushd|-C|-[a-zA-Z]*r[a-zA-Z]*)\b[^|;&\n]*\$\{{?{Regex.Escape(name)}\b") ? Role.Folder : Role.File;

        private void Pattern(string text, Dictionary<string, string> map)
        {
            foreach (var word in Word.Matches(text).Select(m => m.Value))
                if (!_vocabulary.Contains(word) && !map.ContainsKey(word) && !Regex.IsMatch(text, @"\\" + Regex.Escape(word)))
                    map[word] = _common[Hash(word) % _common.Length];
        }

        private void Operand(CompoundWord word, Role role, Dictionary<string, string> map)
        {
            if (Syntax.StaticText(word) is { } text) { One(text, role, map); return; }
            // "$dir/src/a.ts": the text after the variable; `src/**/*.ts`: the folder before the pattern
            var parts = word.Parts is [WordPart.DoubleQuoted d] ? d.Parts : word.Parts;
            if (parts is [WordPart.SimpleVarSub or WordPart.BracedVarSub { Suffix: null }, WordPart.Literal { Value: ['/', ..] tail }])
            {
                var relative = tail[1..];
                if (Known(relative) || !PathLike.IsMatch(relative)) return;
                // With the variable, because the text is only replaced where a path begins.
                foreach (var variable in parts[0] is WordPart.SimpleVarSub s ? new[] { "$" + s.Name } : [ "${" + ((WordPart.BracedVarSub)parts[0]).Name + "}" ])
                    foreach (var quote in new[] { "", "\"" }) // $dir/x, "$dir/x" and "$dir"/x
                        map.TryAdd(variable + quote + tail, variable + quote + "/" + Replacement(relative, Role.Any));
            }
            else if (parts is [WordPart.Literal { Value: { } lead }, WordPart.GlobPart, ..] && lead.LastIndexOf('/') is > 0 and var cut)
                One(lead[..cut], Role.Any, map);
        }

        private void One(string text, Role role, Dictionary<string, string> map)
        {
            if (map.ContainsKey(text) || text.Length < 2 || Known(text) || !PathLike.IsMatch(text) || text.StartsWith("/dev/")) return;
            if (!text.Contains('/') && !HasExtension.IsMatch(text)) return;
            if (Regex.IsMatch(text, @"^[\d.]+$")) return;
            map[text] = role is Role.Folder && !HasExtension.IsMatch(text) ? Repository : Replacement(text, role);
        }

        private bool Known(string path) => _files.Contains(path) || _folders.Contains(path.TrimEnd('/')) || path is "." or "..";
        private static bool IsTemp(string path) => path.StartsWith("/tmp/") || path.StartsWith("/var/tmp/");

        private string Replacement(string text, Role role)
        {
            var extension = Path.GetExtension(text);
            var prefix = text.StartsWith('/') || text.StartsWith('~') ? Repository + "/" : "";
            if (role is Role.File && !HasExtension.IsMatch(text)) extension = ".md";
            else if (role is Role.Folder || !HasExtension.IsMatch(text))
                return text.StartsWith('/') && text.Count(c => c == '/') < 7 && IsHomeLike(text) ? Repository : prefix + _folderList[Hash(text) % _folderList.Length];
            var list = _byExtension.TryGetValue(extension, out var same) ? same : _byExtension[".cs"];
            return prefix + list[(int)(Hash(text) % list.Count)];
        }
        private static bool IsHomeLike(string text) => text.StartsWith("/home/") || text.StartsWith("/mnt/");
    }
}
