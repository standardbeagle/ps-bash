using System.Management.Automation.Language;
using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Host.Tests.Transpiler;

/// <summary>
/// One bash word is one PowerShell argument. PowerShell's own parser counts the arguments of the emitted command (nothing
/// is run), for every pair and a set of triples of word pieces: <c>xargs -I{} rm -rf {}/build</c> became
/// <c>rm -rf x /build</c> because one shape was cut in two.
/// </summary>
public class WordArgumentCountTests
{
    private static readonly string[] Pieces =
    [
        "a", "{}", "{a,b}", "\"q r\"", "'s t'", "$x", "${x}", "\"$x\"", "$(echo c)", "\"$(echo c d)\"", "`echo c`", "$((1+2))", "''",
        "\\ ", "\\{\\}", "$'\\t'", "/", ".bak", "-", ":", ",", "@", "*", "}", "{", "+", "$1", "${x:-d}", "${x:-{}}", "${#x}", "é", "~/", "<(:)",
        "${a[0]}", "it\\'s", "\u00a0", "\u2003", "a]]", "!", "\\*", "\\~", "$", "$\u00e9", "-\u00e9", "-a", "--b", "[b", "x={}", "\"\"", "[<(:)]",
    ];

    [Theory]
    [InlineData("rm")]            // a mapped command
    [InlineData("someprogram")]   // a program
    public void EveryJoinedWord_IsOneArgument(string command)
    {
        var bad = new List<string>();
        foreach (var a in Pieces)
            foreach (var b in Pieces)
            {
                Check(command, a + b, bad);
                Check(command, a + "/" + b, bad);
            }
        Assert.True(bad.Count == 0, $"{bad.Count} words are not one argument:\n" + string.Join('\n', bad.Take(60)));
    }

    /// <summary>The word stands between two marker operands, so a word that vanishes or splits moves the second one.</summary>
    private static void Check(string command, string word, List<string> bad)
    {
        string ps;
        try { ps = PsEmitter.Transpile($"{command} zfirst {word} zlast")!; }
        catch (ParseException) { return; }
        if (word == "${") return; // an expansion that never closes
        var ast = Parser.ParseInput(ps, out _, out var errors);
        if (errors.Length > 0) { bad.Add($"{word}\t{errors[0].Message}\t{ps}"); return; }
        var call = ast.FindAll(n => n is CommandAst c && c.CommandElements.Any(e => e.Extent.Text.Trim('\'', '"') == "zfirst"), true).Cast<CommandAst>().LastOrDefault();
        int first = call is null ? -1 : IndexOf(call, "zfirst"), last = call is null ? -1 : IndexOf(call, "zlast");
        if (first < 0 || last != first + 2) bad.Add($"{word}\t{last - first - 1} arguments\t{ps}");
    }

    private static int IndexOf(CommandAst call, string text)
    {
        for (int i = 0; i < call.CommandElements.Count; i++)
            if (call.CommandElements[i].Extent.Text.Trim('\'', '"') == text) return i;
        return -1;
    }
}
