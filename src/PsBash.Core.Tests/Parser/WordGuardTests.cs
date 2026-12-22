using System.Collections.Immutable;
using PsBash.Core.Parser;
using PsBash.Core.Parser.Ast;
using Xunit;

namespace PsBash.Core.Tests.Parser;

/// <summary>
/// The word guard (PsEmitter.WordGuard): a command that deletes or overwrites is refused, status 2, when one of its words
/// is proven not to be one argument. No oracle: bash has nothing to refuse. Everything here only transpiles text.
/// </summary>
public class WordGuardTests
{
    private const string Refusal = "not run: ps-bash cannot pass";

    [Theory]
    [InlineData("'a'b")]
    [InlineData("\"a\"b")]
    [InlineData("\"a\"\"b\"c")]      // a doubled quote stays inside; the c does not
    [InlineData("(x)b")]
    [InlineData("$(x)/b")]
    [InlineData("@('a')/b")]
    [InlineData("a(x)")]
    [InlineData("$env:x(y)")]
    [InlineData("a,b")]
    [InlineData("{}.bak")]
    [InlineData("a{}")]
    [InlineData("a b")]
    [InlineData("-x.y")]
    [InlineData("-x[y")]
    [InlineData("a;b")]
    [InlineData("$HOME/a.b(x)")]
    [InlineData("a\u00a0b")]
    [InlineData("a\u2003b")]
    public void IsSplit_SeveralArguments(string text) => Assert.True(PsArgumentText.IsSplit(text));

    [Theory]
    [InlineData("a")]
    [InlineData("a/b.c")]
    [InlineData("a\"b c\"d")]
    [InlineData("'a b'")]
    [InlineData("'it''s'")]
    [InlineData("\"a`\"b $(f 'x) y') c\"")]
    [InlineData("$env:x/y")]
    [InlineData("${env:x}")]
    [InlineData("(f 'a) b')")]
    [InlineData("(f).Name")]
    [InlineData("$a.Split(' ')")]
    [InlineData("@('a','b')")]
    [InlineData("@__bashsplat0")]
    [InlineData("a` b`,c`{`}")]
    [InlineData("$a['k k']/y")]
    [InlineData("(-join @('a', (@(\n@'\nit's (\n'@\n) -join ' ')))")]   // a here-string with an odd quote and paren
    [InlineData("(Invoke-ProcessSub { Invoke-BashEcho a]]]] | cat })")]
    [InlineData("a`\u00a0b")]
    [InlineData("a>b")]
    [InlineData("-x\"$env:x\".y")]
    [InlineData("--x.y")]
    [InlineData("(never closed 'x")]                                     // not proven
    [InlineData("'never closed")]
    public void IsSplit_OneArgument_OrNotProven(string text) => Assert.False(PsArgumentText.IsSplit(text));

    private static Command.Simple Cut(string splitWord, params string[] words) => new(
        [.. words.Select(w => new CompoundWord([new WordPart.Literal(w)]))], [], [], SplitWord: splitWord);

    [Theory]
    [InlineData("rm", "-rf", "x", "/build")]
    [InlineData("/bin/rm", "x", "/build")]
    [InlineData("xargs", "-I{}", "rm", "x", "/build")]
    [InlineData("find", "d", "-delete")]
    [InlineData("find", "d", "-exec", "mv", "a", "/b", ";")]
    [InlineData("sudo", "cp", "a", "/b")]
    [InlineData("sed", "-i", "s/a/b/", "x", "/b")]
    [InlineData("sed", "-Ei.bak", "s/a/b/", "x", "/b")]
    [InlineData("sed", "--in-place", "s/a/b/", "x", "/b")]
    [InlineData("xargs", "sed", "-ni", "p", "x", "/b")]
    [InlineData("tee", "x", "/b")]
    [InlineData("git", "clean", "-fd", "x", "/b")]
    [InlineData("chmod", "-R", "0", "x", "/b")]
    [InlineData("tar", "-xf", "x", "/b")]
    [InlineData("sudo", "chown", "-R", "u", "x", "/b")]
    public void ACutWord_StopsACommandThatDeletesOrOverwrites(params string[] words)
    {
        var ps = PsEmitter.Emit(Cut("x/build", words));
        Assert.Contains(Refusal, ps);
        Assert.Contains("x/build", ps);
        Assert.Contains("$global:LASTEXITCODE = 2", ps);
        Assert.DoesNotContain("Invoke-Bash", ps);
    }

    [Theory]
    [InlineData("echo", "x", "/build")]
    [InlineData("xargs", "echo", "x", "/build")]
    [InlineData("sed", "-n", "p", "x")]
    [InlineData("sed", "-ei", "p", "x")]
    [InlineData("grep", "rm", "x")]
    public void ACutWord_LeavesOtherCommandsAlone(params string[] words) =>
        Assert.DoesNotContain(Refusal, PsEmitter.Emit(Cut("x/build", words)));

    /// <summary>A quoted command name is the same command, and one known only at run time may be any command.</summary>
    [Fact]
    public void ACutWord_StopsAQuotedOrRunTimeCommandName()
    {
        var cut = Cut("x/build", "rm", "x", "/build");
        WordPart[] names = [new WordPart.SingleQuoted("rm"), new WordPart.SimpleVarSub("RM"), new WordPart.DoubleQuoted([new WordPart.SimpleVarSub("cmd")])];
        foreach (var name in names)
            Assert.Contains(Refusal, PsEmitter.Emit(cut with { Words = cut.Words.SetItem(0, new CompoundWord([name])) }));
    }

    /// <summary><c>!rm x</c> is a command named <c>!rm</c> in bash (not found); it must not run rm.</summary>
    [Theory]
    [InlineData("!rm x", "!rm")]
    [InlineData("!\\\nrm x", "!rm")]
    [InlineData("true; !x={}/b rm x", "!x={}/b")]
    [InlineData("time !rm x", "!rm")]
    [InlineData("time -p !rm x", "!rm")]
    [InlineData("case a in a) !rm x;; esac", "!rm")]
    [InlineData("if !rm x; then :; fi", "!rm")]
    public void ANameGluedToABang_IsTheCommandsName(string bash, string name)
    {
        var ps = PsEmitter.Transpile(bash)!;
        Assert.Contains($"& '{name}' ", ps);
        Assert.DoesNotContain("Invoke-BashRm", ps);
    }

    [Theory]
    [InlineData("! rm x")]
    [InlineData("!\\\n rm x")]
    [InlineData("!(rm x)")]
    [InlineData("time ! rm x")]
    [InlineData("case a in a) ! rm x;; esac")]
    public void ABangOfItsOwn_Negates(string bash) => Assert.Contains("Invoke-BashRm x", PsEmitter.Transpile(bash));

    /// <summary>Operands of a command named by <c>"$@"</c> go the same way as any other's: a comma is no array.</summary>
    [Fact]
    public void OperandsOfARunTimeCommand_AreNotRefused()
    {
        var ps = PsEmitter.Transpile("\"$@\" '<%s>' a,b -x[abc -a,b")!;
        Assert.DoesNotContain(Refusal, ps);
        Assert.All(["'<%s>'", "'a,b'", "'-x[abc'", "'-a,b'"], w => Assert.Contains("$__dyn += @(" + w + ")", ps));
    }

    /// <summary>No ordinary word meets the guard: every pair of word pieces, as an operand and as a redirect target.</summary>
    [Fact]
    public void EveryPairOfWordPieces_PassesTheGuard()
    {
        string[] pieces =
        [
            "a", "{}", "{a,b}", "{1..3}", "\"q r\"", "'s t'", "$x", "${x}", "\"$x\"", "\"${x}y\"", "$(echo c)", "\"$(echo c d)\"", "`echo c`",
            "$((1+2))", "''", "\"\"", "\\ ", "\\&", "\\{\\}", "$'\\t'", "/", ".bak", "-", "=", ":", ",", "@", "%", "*", "?", "[z]", "!", "}", "{",
            "+", "$1", "\"$@\"", "${x:-d}", "${x:-{}}", "${#x}", "${x%v}", "é", "~", "~/", "<(:)", "^", "\\\\", "${a[0]}", "\"${a[@]}\"", "it\\'s", "\u00a0", "a]]", "\\*", "\\~", "$", "-\u00e9",
        ];
        var stopped = new List<string>();
        foreach (var a in pieces)
            foreach (var b in pieces)
            {
                string word = a + b;
                if (word.StartsWith('=')) continue;
                foreach (var script in new[] { $"rm -- {word}", $"cp {word} z", $"xargs -I{{}} rm {word}", $"sudo rm {word}", $"echo hi > z{word}" })
                {
                    string? ps;
                    try { ps = PsEmitter.Transpile(script); }
                    catch (ParseException) { continue; } // not one word in bash either (`$(echo c){`…)
                    if (ps is null || ps.Contains(Refusal, StringComparison.Ordinal) || ps.Contains("$__rt = @();", StringComparison.Ordinal)) stopped.Add(script);
                }
            }
        Assert.True(stopped.Count == 0, $"{stopped.Count} refused:\n" + string.Join('\n', stopped.Take(60)));
    }
}
