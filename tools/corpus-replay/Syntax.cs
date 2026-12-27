using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;

namespace PsBash.CorpusReplay;

/// <summary>Walks the syntax tree and names the parts a command is made of.</summary>
internal static class Syntax
{
    private static readonly ConcurrentDictionary<Type, PropertyInfo[]> Properties = new();

    /// <summary>Every node below <paramref name="root"/>, itself included, in source order.</summary>
    public static IEnumerable<BashNode> Nodes(object? root)
    {
        if (root is BashNode node)
        {
            yield return node;
            var properties = Properties.GetOrAdd(node.GetType(), t => t
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.GetIndexParameters().Length == 0 && p.Name != "EqualityContract"
                    && (typeof(BashNode).IsAssignableFrom(p.PropertyType)
                        || (p.PropertyType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(p.PropertyType))
                        || Nullable.GetUnderlyingType(p.PropertyType) is not null)).ToArray());
            foreach (var p in properties)
                foreach (var child in Nodes(p.GetValue(node))) yield return child;
        }
        else if (root is IEnumerable list and not string && !IsDefaultArray(root))
        {
            foreach (var item in list)
                foreach (var child in Nodes(item)) yield return child;
        }
    }

    // Enumerating a default ImmutableArray throws.
    private static bool IsDefaultArray(object value) =>
        value.GetType() is { IsGenericType: true } t && t.GetGenericTypeDefinition() == typeof(ImmutableArray<>)
        && (bool)t.GetProperty("IsDefault")!.GetValue(value)!;

    /// <summary>The word's text when nothing in it is expanded, else null.</summary>
    public static string? StaticText(CompoundWord word)
    {
        var sb = new StringBuilder();
        return Append(word.Parts, sb) ? sb.ToString() : null;
    }

    private static bool Append(ImmutableArray<WordPart> parts, StringBuilder sb)
    {
        foreach (var part in parts)
            switch (part)
            {
                case WordPart.Literal l: sb.Append(l.Value); break;
                case WordPart.EscapedLiteral l: sb.Append(l.Value); break;
                case WordPart.SingleQuoted l: sb.Append(l.Value); break;
                case WordPart.DoubleQuoted d: if (!Append(d.Parts, sb)) return false; break;
                default: return false;
            }
        return true;
    }

    public static string? NameOf(Command.Simple simple) =>
        simple.Words.IsDefaultOrEmpty ? null : StaticText(simple.Words[0]) is { } n ? n[(n.LastIndexOf('/') + 1)..] : null;

    /// <summary>The first program that does the work: what a person would call the command.</summary>
    public static string KindOf(Command? command)
    {
        foreach (var simple in Nodes(command).OfType<Command.Simple>())
        {
            var name = NameOf(simple);
            if (name is null or "cd" or "set" or "echo" or "export" or "sleep" or "true" or "timeout") continue;
            return name is "git" or "dotnet" or "npm" or "pnpm" or "cargo" or "gh" or "docker" or "go" && simple.Words.Length > 1
                && StaticText(simple.Words[1]) is { Length: > 0 } sub && sub[0] != '-' && Regex.IsMatch(sub, @"^[\w-]+$")
                ? $"{name} {sub}" : name;
        }
        return "(shell only)";
    }

    /// <summary>The parts of a command: programs with their flags, neighbours in a pipe, expansions, redirections, compounds.</summary>
    public static HashSet<string> Parts(Command command)
    {
        var parts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in Nodes(command))
        {
            switch (node)
            {
                case Command.Simple s:
                    var name = NameOf(s) ?? "$name";
                    parts.Add("run " + name);
                    foreach (var word in s.Words.Skip(1))
                    {
                        if (StaticText(word) is not { } text) { parts.Add($"{name} with {Shape(word)}"); continue; }
                        if (text.StartsWith("--")) parts.Add($"{name} {text.Split('=')[0]}");
                        else if (text.Length > 1 && text[0] == '-' && !char.IsDigit(text[1]))
                            if (name is "find" or "test" or "[") parts.Add($"{name} {text}");
                            else foreach (var c in text[1..].TakeWhile(char.IsLetter).Take(6)) parts.Add($"{name} -{c}");
                        else foreach (var p in Script(name, text)) parts.Add($"{name}: {p}");
                    }
                    if (!s.EnvPairs.IsDefaultOrEmpty) parts.Add("assignment before " + (s.Words.IsDefaultOrEmpty ? "nothing" : "command"));
                    if (!s.HereDocs.IsDefaultOrEmpty) parts.Add($"{name} << {(s.HereDocs[0].Expand ? "expanding" : "quoted")}");
                    break;
                case Command.Pipeline p:
                    for (var i = 1; i < p.Commands.Length; i++) parts.Add($"{Head(p.Commands[i - 1])} {p.Ops[i - 1]} {Head(p.Commands[i])}");
                    if (p.Negated) parts.Add("! pipeline");
                    break;
                case Command.AndOrList a:
                    for (var i = 1; i < a.Commands.Length; i++) parts.Add($"{a.Ops[i - 1]} {a.Commands[i].GetType().Name}");
                    break;
                case Command.BoolExpr b:
                    foreach (var w in b.Inner) if (StaticText(w) is { Length: < 4 } op) parts.Add($"{(b.Extended ? "[[" : "[")} {op}");
                    break;
                case Redirect r: parts.Add($"redirect {r.Fd}{r.OpenOperator}{(StaticText(r.Target) == "/dev/null" ? "null" : "")}"); break;
                case WordPart.BracedVarSub v:
                    parts.Add("${" + (v.Name.Length == 1 && !char.IsLetterOrDigit(v.Name[0]) ? v.Name : "x") + Operator(v.Suffix) + "}"); break;
                case WordPart.DoubleQuoted d when d.Parts.Any(x => x is WordPart.CommandSub): parts.Add("\"$(…)\""); break;
                case WordPart or Command: parts.Add(node.GetType().Name); break;
            }
        }
        return parts;
    }

    private static string Head(Command c) => c is Command.Simple s ? NameOf(s) ?? "$name" : c.GetType().Name;
    private static string Shape(CompoundWord w) => string.Join('+', w.Parts.Select(p => p.GetType().Name).Distinct());
    private static string Operator(string? suffix) => suffix is null ? "" : Regex.Match(suffix, @"^[^\w$""'\s]{1,2}").Value;

    /// <summary>The features of an operand that is itself a small program or a pattern.</summary>
    private static IEnumerable<string> Script(string name, string text)
    {
        string? pattern = name switch
        {
            "sed" => @"\d*,?[\d$]*[a-zA-Z=]\b|/[gIpe]*$|\\[()+?|dswb1-9]|[\[\]^$*]",
            "awk" or "gawk" or "mawk" => @"\b(?:BEGIN|END|NR|NF|FNR|FS|OFS|RS|printf?|substr|split|gsub|sub|match|length|index|tolower|toupper|sprintf|getline|next|exit|if|for|while|in|delete)\b|[~!]=?|\$\d|\$NF",
            "grep" or "egrep" or "rg" or "expr" => @"\\[a-zA-Z|(){}<>+?.]|\[\[?:?[\^]?|[|()+?{}^$*]",
            "jq" => @"\b[a-z_]+\b(?=\(|\s*\||$)|\.\[|\[\]|//|\?|\\\(|@\w+|\.\.",
            "printf" => @"%[-+0# ]*\d*(?:\.\d+)?[a-zA-Z%]|\\[a-z0-7]",
            "date" => @"%[a-zA-Z]",
            "git" => @"^[a-z-]+$",
            _ => null,
        };
        return pattern is null ? [] : Regex.Matches(text, pattern).Select(m => Regex.Replace(m.Value, @"\d+", "9")).Distinct();
    }
}
