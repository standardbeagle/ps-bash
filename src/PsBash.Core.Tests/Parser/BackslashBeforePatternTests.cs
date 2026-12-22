using System.Text.RegularExpressions;
using PsBash.Core.Parser;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>
/// The commands that delete, write or list get the same words as <c>printf</c>, from the same expansion: nothing here is run.
/// So what <c>Differential.Tests/BackslashBeforePatternTests</c> shows for printf holds for <c>rm</c> without ever handing it
/// such a word.
/// </summary>
public class BackslashBeforePatternTests
{
    [Theory]
    [InlineData(@"\\*")]
    [InlineData(@"$e\\*")]
    [InlineData(@"""$e""\\*/x")]
    [InlineData(@"\\\\srv\\share\\*")]
    public void EveryCommand_GetsItsWordsFromTheSameExpansion(string word)
    {
        string printf = Expansion("printf", word);
        Assert.Contains("ConvertTo-Bash", printf);
        foreach (var command in new[] { "rm", "mv", "cp", "ls", "chmod", "tee", "touch", "ln", "cat", "someprogram" })
            Assert.Equal(printf, Expansion(command, word));
    }

    private static string Expansion(string command, string word)
    {
        var ps = PsEmitter.Transpile($"{command} first {word}")!;
        var m = Regex.Match(ps, @"\$__bashsplat0 = (?<expansion>.*?); (if|Invoke-|someprogram)");
        Assert.True(m.Success, ps);
        return m.Groups["expansion"].Value;
    }
}
