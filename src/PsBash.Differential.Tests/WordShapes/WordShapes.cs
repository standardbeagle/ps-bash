using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PsBash.Differential.Tests;

/// <summary>
/// The word shapes <see cref="WordShapeTests"/> compares with bash: every piece below alone and glued to every other one.
/// A piece is one construct a word can hold; a new construct gets a piece here and the answers are recorded again.
/// </summary>
internal static class WordShapes
{
    /// <summary>v, a value with a blank, an empty value, and two positional parameters of which one holds a blank.</summary>
    internal const string Setup = "x=v; p='p q'; e=; set -- 'm n' o; ";

    internal static readonly string[] Pieces =
    [
        "a", "1", "2", "é", "\u00a0", "\u2003", "_", ".bak", "/", "-", "--", "+", "=", ":", ",", "@", "%", "#", "^", "!", "a]]", "a[1]",
        "{}", "{", "}", "{a,b}", "\\{\\}", "'{}'", "\"{}\"", "*", "?", "[z]", "~",
        "\"q r\"", "'s t'", "''", "$'\\t'", "\\ ", "\\&", "\\\\", "\\$", "\\*", "\\~", "$",
        "$x", "${x}", "\"$x\"", "$p", "\"$p\"", "$e", "\"$e\"", "$1", "\"$@\"", "${x:-d}", "${#x}", "${x%v}", "${e:-{}}",
        "$(echo c)", "\"$(echo c d)\"", "`echo c`", "$((1+2))",
    ];

    /// <summary>
    /// A literal backslash before a pattern, alone and where a variable in front is empty: in bash it begins a file name. On
    /// Windows <c>\\*</c> and <c>$dir\\*</c> listed the root of the current drive.
    /// </summary>
    private static readonly string[] Backslashes =
    [
        @"$e\\*", @"""$e""\\*", @"$e\\*/x", @"""$e""\\*/x", @"\\\\*", @"$e\\\\*", @"$e\\?", @"$e\\[a-z]*", @"\\**", @"$e$e\\*", @"$(echo)\\*",
        @"\\\\srv\\share\\*", @"$e\\\\srv\\share\\*", @"""\\\\srv\\share\\""*", @"'\\srv\share\'*", @"""$e\\""*", @"'\'*", @"$e'\'*",
        @"/\\*", @"$e/\\*", @"./\\*", @"a/\\*", @"$x\\*", @"a\\b\\*", @"~\\*", @"$e\*", @"{\\*,$e\\*}", @"{}\\*", "{}/x", @"$e\\*{}/x",
    ];

    /// <summary>Words that are no word, or whose value is not the same twice.</summary>
    private static readonly (string Pattern, string Why)[] Left =
    [
        (@"^#", "a comment"),
        (@"^/([*?]|\[z\])", "lists the root directory"),
        (@"(?<!\\)\$\{\}?$", "an expansion with no name: bash ends the script"),
        (@"(?<!\\)\$(\$|_)", "a process id; the last argument of the command before"),
    ];

    internal static IReadOnlyList<string> All { get; } =
        Pieces.Concat(Pieces.SelectMany(a => Pieces, (a, b) => a + b)).Concat(Backslashes)
            .Where(w => !Left.Any(l => Regex.IsMatch(w, l.Pattern))).Distinct().ToList();

    // -- the script and its answers -------------------------------------------------------------

    /// <summary>
    /// Prints one line per word: its number, then each argument in <c>« »</c> after a leading marker argument, so that no
    /// argument and an empty one look different. It runs in the empty directory <paramref name="dir"/> and ONLY PRINTS: a
    /// joined word is never handed to a command that writes or deletes, which on a build with a fault would act on the wrong
    /// name.
    /// </summary>
    internal static string Script(string dir, string printf, IReadOnlyList<(int Id, string Word)> words)
    {
        var sb = new StringBuilder("cd '" + dir.Replace('\\', '/') + "' || exit 1; unset OLDPWD; ").Append(Setup).Append("echo ~; echo \"$PWD\"\n");
        foreach (var (id, word) in words)
            sb.Append("printf '%d:' ").Append(id).Append("; ").Append(printf).Append(" '«%s»' S ").Append(word).Append("; echo\n");
        return sb.ToString();
    }

    /// <summary>The answers in <paramref name="stdout"/> by word number, with the home and working directory by name.</summary>
    internal static Dictionary<int, string> Answers(string stdout)
    {
        var answers = new Dictionary<int, string>();
        var lines = stdout.Replace("\r\n", "\n").Split('\n');
        if (lines.Length < 2) return answers;
        foreach (var line in lines.Skip(2))
            if (Regex.Match(line, @"^(\d+):(«S».*)$") is { Success: true } m)
                answers[int.Parse(m.Groups[1].Value)] = m.Groups[2].Value.Replace(lines[1], "<PWD>").Replace(lines[0], "<HOME>");
        return answers;
    }

    internal static int ArgumentCount(string answer) => answer.Count(c => c == '«') - 1;

    // -- files ----------------------------------------------------------------------------------

    internal static string Quote(string text) => JsonSerializer.Serialize(text);

    internal static string Unquote(string json) => JsonSerializer.Deserialize<string>(json)!;
}
